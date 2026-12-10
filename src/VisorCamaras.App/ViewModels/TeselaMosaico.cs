using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisorCamaras.App.Video;
using VisorCamaras.Domain;

namespace VisorCamaras.App.ViewModels;

/// <summary>
/// Una casilla del mosaico: una cámara con su propio vídeo, en calidad SD (para no cargar la wifi) y sin sonido.
/// Al pulsarla se pasa a verla en grande.
/// </summary>
public sealed partial class TeselaMosaico : ObservableObject, IDisposable
{
    private readonly Action<TeselaMosaico> _abrir;
    private string _firma = "";

    public TeselaMosaico(Camara camara, Reproductor reproductor, Action<TeselaMosaico> abrir, Action<TeselaMosaico, string> ipCambiada)
    {
        Camara = camara;
        Reproductor = reproductor;
        _abrir = abrir;
        Reproductor.Cambio += (_, _) =>
        {
            Estado = Reproductor.Estado;
            Mensaje = Reproductor.Mensaje;
        };
        Reproductor.IpCambiada += (_, ip) =>
        {
            // Ya se ha reconectado sola a la IP nueva: que la lista refrescada no la haga reconectar otra vez.
            _firma = Firma(Camara);
            ipCambiada(this, ip);
        };
    }

    public Camara Camara { get; }
    public Reproductor Reproductor { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnDirecto), nameof(HayMensaje), nameof(EstadoTono))]
    private EstadoVideo _estado;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HayMensaje))]
    private string _mensaje = "";

    /// <summary>¿Tiene puesto el modo privacidad? null = no se sabe (sin contraseña de la cuenta TP-Link).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HayPrivacidad), nameof(HayMensaje), nameof(EstadoTono))]
    private bool? _privada;

    public bool EnDirecto => Estado == EstadoVideo.EnDirecto;
    public bool HayPrivacidad => Privada == true;
    public bool HayMensaje => !EnDirecto && Privada != true && Mensaje.Length > 0;
    /// <summary>Color del punto de estado, como en la vista grande.</summary>
    public string EstadoTono => Privada == true ? "privado" : EnDirecto ? "vivo" : "espera";

    /// <summary>Empieza (o vuelve a empezar, si han cambiado los datos de la cámara) a ver la cámara.</summary>
    public void Ver()
    {
        _firma = Firma(Camara);
        Reproductor.Ver(Camara, Calidad.Baja);
    }

    /// <summary>¿Han cambiado la IP, el puerto, el usuario o la contraseña desde que se conectó?</summary>
    public bool HaCambiado => _firma != Firma(Camara);

    private static string Firma(Camara c) => $"{c.Host}|{c.Puerto}|{c.Usuario}|{c.Contrasena.GetHashCode()}";

    [RelayCommand]
    private void Abrir() => _abrir(this);

    public void Dispose() => Reproductor.Dispose();
}
