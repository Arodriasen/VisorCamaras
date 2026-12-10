using System.IO;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.App.Video;

public enum EstadoVideo
{
    Parado,
    Conectando,
    EnDirecto,
    Reconectando,
}

/// <summary>
/// El vídeo de una cámara con el motor de VLC (va dentro de la app; no hace falta tener VLC
/// instalado). Si la emisión se corta o se queda congelada, vuelve a conectar sola.
/// Los eventos de VLC llegan en otro hilo: todo se pasa al hilo de la ventana.
/// </summary>
public sealed class Reproductor : IDisposable
{
    /// <summary>Margen de vídeo que se guarda antes de mostrarlo: poco para que vaya casi al instante.</summary>
    private const int CacheMs = 400;
    private static readonly TimeSpan[] Esperas = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)];
    private static readonly TimeSpan Congelado = TimeSpan.FromSeconds(12);

    private readonly LibVLC _vlc;
    private readonly bool _vlcPropio;
    /// <summary>El motor de VLC, para compartirlo con otros reproductores.</summary>
    public LibVLC Vlc => _vlc;
    private readonly IComprobadorRed _red;
    private readonly Dispatcher _hilo;
    private readonly DispatcherTimer _reintento;
    private readonly DispatcherTimer _vigilante;
    private Camara? _camara;
    private Calidad _calidad;
    private int _intentos;
    private long _ultimoTiempo = -1;
    private DateTime _ultimoAvance;
    private int _sesion;
    private int _atendida = -1;
    private readonly LocalizadorCamaras? _localizador;
    /// <summary>Intentos fallidos desde la última búsqueda por la red (se busca al primero y luego cada pocos).</summary>
    private int _sinBuscar;
    private const int BuscarCada = 5;

    public MediaPlayer Player { get; }
    public EstadoVideo Estado { get; private set; } = EstadoVideo.Parado;
    /// <summary>Qué pasa, en palabras (para la barra de estado o encima del vídeo).</summary>
    public string Mensaje { get; private set; } = "";
    public event EventHandler? Cambio;
    /// <summary>La cámara tenía otra IP y se ha encontrado (ya guardada): la IP nueva.</summary>
    public event EventHandler<string>? IpCambiada;

    /// <param name="vlc">Motor de VLC compartido (el mosaico usa el de la vista grande); null = uno propio.</param>
    public Reproductor(IComprobadorRed red, LocalizadorCamaras? localizador = null, LibVLC? vlc = null)
    {
        _red = red;
        _localizador = localizador;
        _hilo = Dispatcher.CurrentDispatcher;
        _vlcPropio = vlc is null;
        _vlc = vlc ?? new LibVLC("--no-video-title-show", "--no-osd", "--no-snapshot-preview");
        Player = new MediaPlayer(_vlc) { EnableHardwareDecoding = true, EnableMouseInput = false, EnableKeyInput = false };
        Player.Playing += (_, _) => _hilo.BeginInvoke(AlEmpezar);
        Player.EncounteredError += (_, _) => _hilo.BeginInvoke(() => AlCortarse(error: true));
        Player.EndReached += (_, _) => _hilo.BeginInvoke(() => AlCortarse(error: false));

        _reintento = new DispatcherTimer();
        _reintento.Tick += (_, _) =>
        {
            _reintento.Stop();
            Abrir();
        };
        _vigilante = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _vigilante.Tick += (_, _) => Vigilar();
    }

    public bool Silencio
    {
        get => _silencio;
        set
        {
            _silencio = value;
            Player.Mute = value;
        }
    }
    private bool _silencio = true;

    public Camara? Camara => _camara;

    public void Ver(Camara camara, Calidad calidad)
    {
        _camara = camara;
        _calidad = calidad;
        _intentos = 0;
        _sinBuscar = 0;
        _reintento.Stop();
        Abrir();
    }

    /// <summary>Vuelve a conectar ya, sin esperar al siguiente intento.</summary>
    public void Reintentar()
    {
        if (_camara is null) return;
        _intentos = 0;
        _reintento.Stop();
        Abrir();
    }

    public void Parar()
    {
        _camara = null;
        Interlocked.Increment(ref _sesion);
        _reintento.Stop();
        _vigilante.Stop();
        _ = Task.Run(() =>
        {
            lock (_cerrojo) Player.Stop();
        });
        Poner(EstadoVideo.Parado, "");
    }

    /// <summary>Guarda la imagen que se está viendo como PNG. false si no hay vídeo.</summary>
    public bool Capturar(string archivo)
    {
        if (Estado != EstadoVideo.EnDirecto) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(archivo)!);
        return Player.TakeSnapshot(0, archivo, 0, 0);
    }

    private void Abrir()
    {
        if (_camara is null) return;
        var sesion = Interlocked.Increment(ref _sesion);
        _vigilante.Stop();
        Poner(_intentos == 0 ? EstadoVideo.Conectando : EstadoVideo.Reconectando, $"Conectando con {_camara.Nombre}…");

        var direccion = _camara.DireccionRtsp(_calidad);
        var usuario = _camara.Usuario;
        var contrasena = _camara.Contrasena;

        // Parar una conexión colgada puede tardar: se hace fuera del hilo de la ventana, de una en una,
        // y si mientras tanto se ha pedido otra cosa (otra cámara, parar), esta se descarta.
        _ = Task.Run(() =>
        {
            lock (_cerrojo)
            {
                if (sesion != Volatile.Read(ref _sesion)) return;
                Player.Stop();
                if (sesion != Volatile.Read(ref _sesion)) return;
                using var media = new Media(_vlc, direccion);
                // Usuario y contraseña aparte, no dentro de la dirección: así no salen en ningún registro.
                media.AddOption($":rtsp-user={usuario}");
                media.AddOption($":rtsp-pwd={contrasena}");
                // Por TCP: con wifi se pierden menos trozos de imagen que por UDP.
                media.AddOption(":rtsp-tcp");
                media.AddOption($":network-caching={CacheMs}");
                media.AddOption(":clock-jitter=0");
                media.AddOption(":clock-synchro=0");
                Player.Play(media);
            }
        });
    }

    private readonly object _cerrojo = new();

    private void AlEmpezar()
    {
        if (_camara is null) return;
        _intentos = 0;
        _sinBuscar = 0;
        Player.Mute = _silencio;
        _ultimoTiempo = -1;
        _ultimoAvance = DateTime.UtcNow;
        _vigilante.Start();
        Poner(EstadoVideo.EnDirecto, "En directo");
        // Con el vídeo ya dentro seguro que es ella: se apunta su MAC para reconocerla si cambia de IP.
        if (_localizador is not null) _ = AprenderMacAsync(_camara);
    }

    private async Task AprenderMacAsync(Camara camara)
    {
        try
        {
            await _localizador!.AprenderMacAsync(camara);
        }
        catch (Exception e)
        {
            // No es grave: se intenta la próxima vez.
            System.Diagnostics.Debug.WriteLine(e);
        }
    }

    /// <summary>
    /// Si la cámara no está en su IP, la busca por la red (al primer fallo y luego cada pocos).
    /// true si se ha encontrado en otra IP (ya guardada).
    /// </summary>
    private async Task<bool> BuscarEnLaRedAsync(Camara camara, int sesion)
    {
        if (_localizador is null || !camara.HostEsIpV4 || _sinBuscar++ % BuscarCada != 0) return false;
        Poner(EstadoVideo.Reconectando, $"{camara.Nombre} no está en {camara.Host}. Buscándola por la red…");
        string? nueva;
        try
        {
            nueva = await _localizador.LocalizarAsync(camara);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine(e);
            return false;
        }
        if (nueva is null || sesion != Volatile.Read(ref _sesion) || _camara != camara) return false;
        IpCambiada?.Invoke(this, nueva);
        return true;
    }

    private async void AlCortarse(bool error)
    {
        var sesion = Volatile.Read(ref _sesion);
        // Un corte se atiende una sola vez por conexión.
        if (_camara is null || _atendida == sesion) return;
        _atendida = sesion;
        _vigilante.Stop();
        var espera = Esperas[Math.Min(_intentos, Esperas.Length - 1)];
        _intentos++;

        var motivo = "Se ha cortado la emisión.";
        if (error)
        {
            // Saber si la cámara está en la red ayuda a decir qué revisar.
            var red = await _red.ComprobarAsync(_camara.Host, _camara.Puerto);
            if (sesion != Volatile.Read(ref _sesion) || _camara is null) return;
            if (red != EstadoRed.Responde && await BuscarEnLaRedAsync(_camara, sesion))
            {
                // Encontrada en otra IP: se conecta ya, sin esperar.
                _intentos = 0;
                _sinBuscar = 0;
                Abrir();
                return;
            }
            if (sesion != Volatile.Read(ref _sesion) || _camara is null) return;
            motivo = red switch
            {
                EstadoRed.NoEncontrada => $"No se encuentra «{_camara.Host}» en la red.",
                EstadoRed.NoResponde => "La cámara no responde: ¿está encendida y en la misma wifi que el PC?",
                _ => "La cámara responde pero no da el vídeo: revisa el usuario y la contraseña de la «cuenta de la cámara» (app Tapo) y que no esté en modo privacidad.",
            };
        }
        Poner(EstadoVideo.Reconectando, $"{motivo} Vuelvo a intentarlo en {espera.TotalSeconds:0} s.");
        _reintento.Interval = espera;
        _reintento.Start();
    }

    /// <summary>Una wifi que se cae a veces deja la imagen congelada sin avisar: si no avanza, se reconecta.</summary>
    private void Vigilar()
    {
        if (Estado != EstadoVideo.EnDirecto) return;
        var t = Player.Time;
        if (t != _ultimoTiempo)
        {
            _ultimoTiempo = t;
            _ultimoAvance = DateTime.UtcNow;
            return;
        }
        if (DateTime.UtcNow - _ultimoAvance > Congelado) AlCortarse(error: false);
    }

    private void Poner(EstadoVideo estado, string mensaje)
    {
        Estado = estado;
        Mensaje = mensaje;
        Cambio?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _reintento.Stop();
        _vigilante.Stop();
        _camara = null;
        Interlocked.Increment(ref _sesion);
        lock (_cerrojo) Player.Stop();
        Player.Dispose();
        if (_vlcPropio) _vlc.Dispose();
    }
}
