using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisorCamaras.App.Video;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.App.ViewModels;

/// <summary>Lo que se pide al usuario desde la ventana (formularios y confirmaciones).</summary>
public interface IDialogos
{
    /// <summary>El formulario de una cámara; null si se cancela.</summary>
    CamaraFormulario? PedirCamara(CamaraFormulario? inicial);
    bool Confirmar(string pregunta);
    /// <summary>La contraseña de la cuenta TP-Link (modo privacidad); null si se cancela.</summary>
    string? PedirContrasenaTapo(string? motivo);
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly GestorCamaras _gestor;
    private readonly IDialogos _dialogos;
    private readonly DispatcherTimerSencillo _ocultarAviso;
    private readonly IMotorCamara _motor;
    private readonly IPrivacidadCamara _privacidad;
    private readonly IDescriptorCamara? _descriptor;
    /// <summary>Cámaras a las que ya se ha preguntado modelo y si gira en esta sesión.</summary>
    private readonly HashSet<Guid> _descritas = [];
    /// <summary>Las órdenes al motor van de una en una: «parar» nunca adelanta a «mover».</summary>
    private readonly SemaphoreSlim _motorLibre = new(1, 1);
    private bool _moviendo;
    /// <summary>Al refrescar la cámara en la lista no se reconecta el vídeo.</summary>
    private bool _refrescando;

    public Reproductor Reproductor { get; }
    public ObservableCollection<Camara> Camaras { get; } = [];

    /// <summary>Carpeta de las fotos: Imágenes\VisorCamaras.</summary>
    public static string CarpetaCapturas =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "VisorCamaras");

    public MainViewModel(GestorCamaras gestor, Reproductor reproductor, IDialogos dialogos, IMotorCamara motor, IPrivacidadCamara privacidad,
        IDescriptorCamara? descriptor = null, Func<Reproductor>? crearReproductor = null)
    {
        _crearReproductor = crearReproductor;
        _gestor = gestor;
        _dialogos = dialogos;
        _motor = motor;
        _privacidad = privacidad;
        _descriptor = descriptor;
        Reproductor = reproductor;
        Reproductor.Cambio += (_, _) => AlCambiarVideo();
        Reproductor.IpCambiada += (_, ip) => AlCambiarIp(ip);
        _ocultarAviso = new DispatcherTimerSencillo(TimeSpan.FromSeconds(4), () => Aviso = null);

        foreach (var c in gestor.Camaras) Camaras.Add(c);
        var a = gestor.Ajustes;
        _silencio = a.Silencio;
        _siempreEncima = a.SiempreEncima;
        _panelVisible = a.PanelVisible;
        _mandoVisible = a.MandoVisible;
        _mosaico = a.Mosaico;
        Reproductor.Silencio = a.Silencio;
        Camaras.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(PuedeMosaico));
            OnPropertyChanged(nameof(EnMosaico));
            AplicarVista();
        };
    }

    /// <summary>Empieza a ver la última cámara que se miró (o el mosaico, si se dejó así).</summary>
    public void Arrancar()
    {
        _refrescando = true;
        try
        {
            Seleccionada = _gestor.Inicial();
        }
        finally
        {
            _refrescando = false;
        }
        AplicarVista();
    }

    // ——— Mosaico ———

    private readonly Func<Reproductor>? _crearReproductor;
    /// <summary>Lo que se está enseñando de verdad ahora (el mosaico o una cámara).</summary>
    private bool _mosaicoAplicado;

    /// <summary>Las casillas del mosaico, en el orden de la lista.</summary>
    public ObservableCollection<TeselaMosaico> Teselas { get; } = [];

    /// <summary>Lo que ha elegido el usuario (se guarda). Solo se ve con dos o más cámaras: <see cref="EnMosaico"/>.</summary>
    [ObservableProperty]
    private bool _mosaico;

    partial void OnMosaicoChanged(bool value)
    {
        _gestor.CambiarAjustes(a => a with { Mosaico = value });
        OnPropertyChanged(nameof(EnMosaico));
        AplicarVista();
    }

    public bool PuedeMosaico => _crearReproductor is not null && Camaras.Count >= 2;
    public bool EnMosaico => Mosaico && PuedeMosaico;
    /// <summary>Los botones de la cámara (ojo, calidad, sonido, foto, flechas): solo viendo una.</summary>
    public bool VerUna => HayCamara && !EnMosaico;
    /// <summary>Lo que pone en la barra de arriba.</summary>
    public string? NombreBarra => EnMosaico ? $"Todas las cámaras ({Camaras.Count})" : Seleccionada?.Nombre;
    /// <summary>Casillas por fila: 2 cámaras → 2, 3-4 → 2, 5-9 → 3…</summary>
    public int ColumnasMosaico => Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Teselas.Count)));

    /// <summary>Pasa al mosaico o a ver una cámara según lo elegido y las cámaras que hay.</summary>
    private void AplicarVista()
    {
        OnPropertyChanged(nameof(Titulo));
        OnPropertyChanged(nameof(VerUna));
        OnPropertyChanged(nameof(NombreBarra));
        OnPropertyChanged(nameof(EstadoCorto));
        if (EnMosaico)
        {
            if (!_mosaicoAplicado)
            {
                _mosaicoAplicado = true;
                Reproductor.Parar();
                Privada = null;
            }
            SincronizarMosaico();
            return;
        }

        var estaba = _mosaicoAplicado;
        _mosaicoAplicado = false;
        QuitarTeselas();
        if (Seleccionada is { } s && Camaras.Contains(s) && (estaba || Reproductor.Camara is null)) VerSeleccionada(s);
    }

    /// <summary>Deja una casilla por cámara, en su orden, sin reconectar las que no han cambiado.</summary>
    private void SincronizarMosaico()
    {
        foreach (var t in Teselas.Where(t => !Camaras.Contains(t.Camara)).ToList())
        {
            Teselas.Remove(t);
            t.Dispose();
        }
        for (var i = 0; i < Camaras.Count; i++)
        {
            var c = Camaras[i];
            var j = Teselas.ToList().FindIndex(t => t.Camara == c);
            if (j < 0)
            {
                var nueva = new TeselaMosaico(c, _crearReproductor!(), AbrirTesela, (t, _) => RefrescarEnLista(t.Camara));
                // Empieza a verse cuando su casilla está en pantalla (MainWindow.AlCargarTesela).
                Teselas.Insert(i, nueva);
                LeerPrivacidad(nueva);
            }
            else
            {
                if (j != i) Teselas.Move(j, i);
                if (Teselas[i].HaCambiado) Teselas[i].Ver();
            }
        }
        OnPropertyChanged(nameof(ColumnasMosaico));
        OnPropertyChanged(nameof(NombreBarra));
    }

    private void QuitarTeselas()
    {
        if (Teselas.Count == 0) return;
        var viejas = Teselas.ToList();
        Teselas.Clear();
        foreach (var t in viejas) t.Dispose();
        OnPropertyChanged(nameof(ColumnasMosaico));
    }

    /// <summary>Al pulsar una casilla se ve esa cámara en grande.</summary>
    private void AbrirTesela(TeselaMosaico t)
    {
        _refrescando = true;
        try
        {
            Seleccionada = t.Camara;
        }
        finally
        {
            _refrescando = false;
        }
        Mosaico = false;
    }

    private async void LeerPrivacidad(TeselaMosaico t)
    {
        if (_gestor.Ajustes.ContrasenaTapo is not { } contrasena) return;
        try
        {
            t.Privada = await _privacidad.EstaPrivadaAsync(t.Camara, contrasena);
        }
        catch (Exception e) when (e is not ErrorPrivacidad)
        {
            RegistrarError(e);
        }
        catch (ErrorPrivacidad)
        {
            // Sin saberlo, la casilla enseña lo que llegue por el vídeo.
        }
    }

    /// <summary>Elige una cámara; en el mosaico, sin salir de él.</summary>
    private void Elegir(Camara? c)
    {
        if (!EnMosaico)
        {
            Seleccionada = c;
            return;
        }
        _refrescando = true;
        try
        {
            Seleccionada = c;
        }
        finally
        {
            _refrescando = false;
        }
    }

    // ——— Estado del vídeo ———

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HayCamara), nameof(CalidadAlta), nameof(Titulo), nameof(EstadoCorto), nameof(EstadoTono), nameof(PuedeMover), nameof(VerMando))]
    [NotifyCanExecuteChangedFor(nameof(EditarCommand), nameof(QuitarCommand), nameof(SubirCommand), nameof(BajarCommand), nameof(ReintentarCommand), nameof(AlternarPrivacidadCommand), nameof(CambiarContrasenaTapoCommand))]
    private Camara? _seleccionada;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnDirecto), nameof(EnDirectoVisible), nameof(HayMensaje), nameof(VerMando), nameof(EstadoCorto), nameof(EstadoTono))]
    [NotifyCanExecuteChangedFor(nameof(CapturarCommand))]
    private EstadoVideo _estado;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HayMensaje))]
    private string _mensaje = "";

    /// <summary>Aviso pasajero (foto guardada…).</summary>
    [ObservableProperty]
    private string? _aviso;

    public bool HayCamara => Seleccionada is not null;
    public bool EnDirecto => Estado == EstadoVideo.EnDirecto;
    /// <summary>La etiqueta «EN DIRECTO» solo con la cámara encendida (con el modo privacidad no se ve nada).</summary>
    public bool EnDirectoVisible => EnDirecto && Privada != true;

    /// <summary>Cómo está la cámara elegida, en dos palabras (barra de arriba y lista).</summary>
    public string? EstadoCorto => Seleccionada is null || EnMosaico ? null
        : Privada == true ? "Modo privacidad"
        : Estado switch
        {
            EstadoVideo.EnDirecto => "En directo",
            EstadoVideo.Conectando => "Conectando…",
            EstadoVideo.Reconectando => "Sin conexión",
            _ => null,
        };

    /// <summary>El color del punto de estado: vivo (rojo), privado (ámbar) o espera (gris).</summary>
    public string EstadoTono => Privada == true ? "privado" : EnDirecto ? "vivo" : "espera";
    /// <summary>Hay algo que contar encima del vídeo (conectando, sin conexión…).</summary>
    public bool HayMensaje => !EnDirecto && Mensaje.Length > 0 && Privada != true;
    public bool SinCamaras => Camaras.Count == 0;
    public string Titulo => EnMosaico ? "Todas las cámaras · Visor de cámaras"
        : Seleccionada is null ? "Visor de cámaras" : $"{Seleccionada.Nombre} · Visor de cámaras";

    partial void OnSeleccionadaChanged(Camara? value)
    {
        OnPropertyChanged(nameof(VerUna));
        OnPropertyChanged(nameof(NombreBarra));
        if (_refrescando) return;
        if (EnMosaico)
        {
            // Elegir una cámara en la lista sale del mosaico para verla en grande.
            if (value is not null) Mosaico = false;
            return;
        }
        if (value is null)
        {
            Reproductor.Parar();
            return;
        }
        VerSeleccionada(value);
    }

    private void VerSeleccionada(Camara c)
    {
        _gestor.CambiarAjustes(a => a with { UltimaCamara = c.Id });
        Reproductor.Ver(c, c.Calidad);
        LeerPrivacidad(c);
    }

    private void AlCambiarVideo()
    {
        Estado = Reproductor.Estado;
        Mensaje = Reproductor.Mensaje;
        if (EnDirecto && Reproductor.Camara is { } c) Describir(c);
    }

    /// <summary>
    /// Con el vídeo ya en marcha (la cámara responde), se le pregunta una vez su modelo y si gira, y se guarda.
    /// Así las flechas solo salen en las que se mueven.
    /// </summary>
    private async void Describir(Camara c)
    {
        if (_descriptor is null || !_descritas.Add(c.Id)) return;
        try
        {
            var d = await _descriptor.DescribirAsync(c);
            if (d.PuedeMover is null) _descritas.Remove(c.Id); // no se ha sabido: otra vez la próxima
            var antes = (c.Modelo, c.PuedeMover);
            _gestor.RecordarDescripcion(c.Id, d.Modelo, d.PuedeMover);
            if (antes != (c.Modelo, c.PuedeMover)) RefrescarEnLista(c);
        }
        catch (Exception e)
        {
            _descritas.Remove(c.Id);
            RegistrarError(e);
        }
    }

    /// <summary>Vuelve a pintar la cámara en la lista (IP o modelo nuevos) sin reconectar el vídeo.</summary>
    private void RefrescarEnLista(Camara c)
    {
        var i = Camaras.IndexOf(c);
        if (i < 0) return;
        var elegida = Seleccionada == c;
        _refrescando = true;
        try
        {
            Camaras[i] = c;
            if (elegida) Seleccionada = c;
        }
        finally
        {
            _refrescando = false;
        }
        OnPropertyChanged(nameof(PuedeMover));
        OnPropertyChanged(nameof(VerMando));
    }

    /// <summary>El router le ha dado otra IP: ya está guardada; se enseña en la lista y se avisa.</summary>
    private void AlCambiarIp(string ip)
    {
        if (Reproductor.Camara is not { } c) return;
        RefrescarEnLista(c);
        MostrarAviso($"{c.Nombre} tenía otra IP: ahora es {ip} (ya guardada).", TimeSpan.FromSeconds(10));
    }

    // ——— Mover la cámara ———

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VerMando))]
    private bool _mandoVisible;

    partial void OnMandoVisibleChanged(bool value) => _gestor.CambiarAjustes(a => a with { MandoVisible = value });

    /// <summary>Las flechas solo salen con el vídeo en marcha.</summary>
    public bool VerMando => MandoVisible && PuedeMover && EnDirecto && Privada != true;

    /// <summary>Las cámaras fijas (C100, C110, C310…) no giran: sin flechas. Mientras no se sepa, se enseñan.</summary>
    public bool PuedeMover => Seleccionada?.PuedeMover != false;

    /// <summary>Empieza a girar (al pulsar una flecha); para con <see cref="PararMover"/> al soltarla.</summary>
    public async void EmpezarMover(Direccion direccion)
    {
        if (Seleccionada is not { } c || !EnDirecto || !PuedeMover) return;
        _moviendo = true;
        await _motorLibre.WaitAsync();
        try
        {
            // Si ya se ha soltado mientras esperaba, no se empieza.
            if (_moviendo) await _motor.MoverAsync(c, direccion);
        }
        catch (ErrorMovimiento e)
        {
            _moviendo = false;
            MostrarAviso(e.Message, TimeSpan.FromSeconds(8));
        }
        catch (Exception e)
        {
            _moviendo = false;
            RegistrarError(e);
            MostrarAviso("No se ha podido mover la cámara.");
        }
        finally
        {
            _motorLibre.Release();
        }
    }

    public async void PararMover()
    {
        if (!_moviendo || Seleccionada is not { } c) return;
        _moviendo = false;
        await _motorLibre.WaitAsync();
        try
        {
            await _motor.PararAsync(c);
        }
        catch (Exception e)
        {
            // Parar puede quejarse si ya estaba quieta (o se movía a pasos): no hay nada que contar.
            System.Diagnostics.Debug.WriteLine(e);
        }
        finally
        {
            _motorLibre.Release();
        }
    }

    // ——— Modo privacidad ———

    /// <summary>¿Tiene la lente escondida? null = no se sabe (sin contraseña de la cuenta Tapo o sin respuesta).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HayPrivacidad), nameof(EnDirectoVisible), nameof(HayMensaje), nameof(VerMando), nameof(EstadoCorto), nameof(EstadoTono))]
    private bool? _privada;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AlternarPrivacidadCommand), nameof(CambiarContrasenaTapoCommand))]
    private bool _cambiandoPrivacidad;

    public bool HayPrivacidad => Privada == true;

    private bool PuedeAlternarPrivacidad => HayCamara && !CambiandoPrivacidad;

    /// <summary>Al elegir una cámara se mira si tiene puesta la privacidad (solo si ya se sabe la contraseña).</summary>
    private async void LeerPrivacidad(Camara camara)
    {
        Privada = null;
        if (_gestor.Ajustes.ContrasenaTapo is not { } contrasena) return;
        try
        {
            var privada = await _privacidad.EstaPrivadaAsync(camara, contrasena);
            if (Seleccionada == camara) Privada = privada;
        }
        catch (ErrorPrivacidad e) when (e.ContrasenaIncorrecta)
        {
            // La contraseña de la cuenta ha cambiado: se pedirá otra vez al pulsar el botón.
            _gestor.CambiarAjustes(a => a with { ContrasenaTapo = null });
        }
        catch (ErrorPrivacidad)
        {
            // No es grave: se sabrá al pulsar el botón.
        }
        catch (Exception e)
        {
            RegistrarError(e);
        }
    }

    /// <summary>Pone o cambia la contraseña de la cuenta TP-Link; se comprueba con la cámara antes de guardarla.</summary>
    [RelayCommand(CanExecute = nameof(PuedeAlternarPrivacidad))]
    private async Task CambiarContrasenaTapo()
    {
        if (Seleccionada is not { } c) return;
        var contrasena = _dialogos.PedirContrasenaTapo(null);
        if (contrasena is null) return;
        CambiandoPrivacidad = true;
        try
        {
            var privada = await _privacidad.EstaPrivadaAsync(c, contrasena);
            _gestor.CambiarAjustes(a => a with { ContrasenaTapo = contrasena });
            if (Seleccionada == c) Privada = privada;
            MostrarAviso("Contraseña de la cuenta TP-Link guardada.");
        }
        catch (ErrorPrivacidad e)
        {
            MostrarAviso(e.Message, TimeSpan.FromSeconds(10));
        }
        catch (Exception e)
        {
            RegistrarError(e);
            MostrarAviso("No se ha podido comprobar la contraseña con la cámara.");
        }
        finally
        {
            CambiandoPrivacidad = false;
        }
    }

    /// <summary>Pone o quita el modo privacidad (pide antes la contraseña de la cuenta si no la tiene).</summary>
    [RelayCommand(CanExecute = nameof(PuedeAlternarPrivacidad))]
    private async Task AlternarPrivacidad()
    {
        if (Seleccionada is not { } c) return;
        var guardada = _gestor.Ajustes.ContrasenaTapo;
        var contrasena = guardada ?? _dialogos.PedirContrasenaTapo(null);
        if (contrasena is null) return;

        CambiandoPrivacidad = true;
        try
        {
            // Sin saber cómo está, se pregunta primero: el botón cambia lo que haya.
            var antes = Privada ?? await _privacidad.EstaPrivadaAsync(c, contrasena);
            if (guardada != contrasena) _gestor.CambiarAjustes(a => a with { ContrasenaTapo = contrasena });
            var ahora = !antes;
            await _privacidad.PonerPrivacidadAsync(c, contrasena, ahora);
            if (Seleccionada != c) return;
            Privada = ahora;
            MostrarAviso(ahora ? "Cámara apagada (modo privacidad)." : "Cámara encendida.");
            // Al quitarla se reconecta el vídeo para que llegue la imagen de verdad cuanto antes.
            if (!ahora) Reproductor.Reintentar();
        }
        catch (ErrorPrivacidad e) when (e.ContrasenaIncorrecta)
        {
            _gestor.CambiarAjustes(a => a with { ContrasenaTapo = null });
            MostrarAviso(e.Message, TimeSpan.FromSeconds(10));
        }
        catch (ErrorPrivacidad e)
        {
            MostrarAviso(e.Message, TimeSpan.FromSeconds(10));
        }
        catch (Exception e)
        {
            RegistrarError(e);
            MostrarAviso("No se ha podido cambiar el modo privacidad.");
        }
        finally
        {
            CambiandoPrivacidad = false;
        }
    }

    /// <summary>Para guardar en el registro los errores raros sin cerrar nada.</summary>
    public static Action<Exception> RegistrarError { get; set; } = e => System.Diagnostics.Debug.WriteLine(e);

    // ——— Calidad, sonido y ventana ———

    /// <summary>true = alta (1080p, stream1); false = baja (más ligera, stream2).</summary>
    public bool CalidadAlta
    {
        get => Seleccionada?.Calidad != Calidad.Baja;
        set
        {
            if (Seleccionada is not { } c) return;
            var calidad = value ? Calidad.Alta : Calidad.Baja;
            if (c.Calidad == calidad) return;
            _gestor.ElegirCalidad(c.Id, calidad);
            OnPropertyChanged();
            Reproductor.Ver(c, calidad);
        }
    }

    [ObservableProperty]
    private bool _silencio;

    partial void OnSilencioChanged(bool value)
    {
        Reproductor.Silencio = value;
        _gestor.CambiarAjustes(a => a with { Silencio = value });
    }

    [ObservableProperty]
    private bool _siempreEncima;

    partial void OnSiempreEncimaChanged(bool value) => _gestor.CambiarAjustes(a => a with { SiempreEncima = value });

    [ObservableProperty]
    private bool _panelVisible;

    partial void OnPanelVisibleChanged(bool value) => _gestor.CambiarAjustes(a => a with { PanelVisible = value });

    // ——— Cámaras ———

    [RelayCommand]
    private void Anadir()
    {
        var datos = _dialogos.PedirCamara(null);
        if (datos is null) return;
        var c = _gestor.Anadir(datos.Nombre, datos.Host, datos.Puerto, datos.Usuario, datos.Contrasena, datos.Calidad);
        Camaras.Add(c);
        OnPropertyChanged(nameof(SinCamaras));
        Elegir(c);
    }

    [RelayCommand(CanExecute = nameof(HayCamara))]
    private void Editar()
    {
        if (Seleccionada is not { } c) return;
        var datos = _dialogos.PedirCamara(CamaraFormulario.De(c));
        if (datos is null) return;
        _gestor.Cambiar(c.Id, datos.Nombre, datos.Host, datos.Puerto, datos.Usuario, datos.Contrasena, datos.Calidad);
        // Se refresca en la lista (el nombre puede haber cambiado) y se vuelve a conectar con los datos nuevos.
        var i = Camaras.IndexOf(c);
        Camaras[i] = c;
        if (Seleccionada == c)
        {
            OnPropertyChanged(nameof(Titulo));
            OnPropertyChanged(nameof(CalidadAlta));
            OnPropertyChanged(nameof(NombreBarra));
            // En el mosaico, la casilla se reconecta sola al ver los datos nuevos.
            if (!EnMosaico) Reproductor.Ver(c, c.Calidad);
        }
        else
        {
            // La lista pierde la selección al cambiar el elemento: al volver a elegirla, se reconecta.
            Elegir(c);
        }
    }

    [RelayCommand(CanExecute = nameof(HayCamara))]
    private void Quitar()
    {
        if (Seleccionada is not { } c) return;
        if (!_dialogos.Confirmar($"¿Quitar la cámara «{c.Nombre}» de la lista?\n\nEn la cámara no se cambia nada.")) return;
        var i = Camaras.IndexOf(c);
        _gestor.Quitar(c.Id);
        Camaras.Remove(c);
        OnPropertyChanged(nameof(SinCamaras));
        Elegir(Camaras.Count == 0 ? null : Camaras[Math.Min(i, Camaras.Count - 1)]);
    }

    [RelayCommand(CanExecute = nameof(HayCamara))]
    private void Subir() => Mover(-1);

    [RelayCommand(CanExecute = nameof(HayCamara))]
    private void Bajar() => Mover(1);

    private void Mover(int paso)
    {
        if (Seleccionada is not { } c) return;
        var i = Camaras.IndexOf(c);
        var j = i + paso;
        if (j < 0 || j >= Camaras.Count) return;
        _gestor.Mover(c.Id, paso);
        Camaras.Move(i, j);
    }

    // ——— Vídeo ———

    [RelayCommand(CanExecute = nameof(HayCamara))]
    private void Reintentar() => Reproductor.Reintentar();

    [RelayCommand(CanExecute = nameof(EnDirecto))]
    private void Capturar()
    {
        if (Seleccionada is not { } c) return;
        var limpio = string.Concat(c.Nombre.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var archivo = Path.Combine(CarpetaCapturas, $"{limpio} {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
        MostrarAviso(Reproductor.Capturar(archivo) ? $"Foto guardada en Imágenes\\VisorCamaras" : "No se ha podido hacer la foto.");
    }

    [RelayCommand]
    private void AbrirCapturas()
    {
        Directory.CreateDirectory(CarpetaCapturas);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{CarpetaCapturas}\"") { UseShellExecute = true });
    }

    private void MostrarAviso(string texto, TimeSpan? duracion = null)
    {
        Aviso = texto;
        _ocultarAviso.Reiniciar(duracion ?? TimeSpan.FromSeconds(4));
    }

    public void Dispose()
    {
        // Primero las casillas: usan el motor de VLC de la vista grande.
        QuitarTeselas();
        Reproductor.Dispose();
    }
}

/// <summary>Un temporizador de un solo disparo en el hilo de la ventana.</summary>
internal sealed class DispatcherTimerSencillo
{
    private readonly System.Windows.Threading.DispatcherTimer _t;

    public DispatcherTimerSencillo(TimeSpan espera, Action accion)
    {
        _t = new System.Windows.Threading.DispatcherTimer { Interval = espera };
        _t.Tick += (_, _) =>
        {
            _t.Stop();
            accion();
        };
    }

    public void Reiniciar(TimeSpan? espera = null)
    {
        _t.Stop();
        if (espera is { } e) _t.Interval = e;
        _t.Start();
    }
}
