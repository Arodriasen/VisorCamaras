using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.App.ViewModels;

/// <summary>Formulario para añadir o cambiar una cámara, con botón para comprobar que responde.</summary>
public sealed partial class EditorCamaraViewModel(IComprobadorRed red, CamaraFormulario? inicial) : ObservableObject
{
    public bool EsNueva { get; } = inicial is null;
    public string TituloVentana => EsNueva ? "Añadir cámara" : "Cambiar cámara";

    [ObservableProperty] private string _nombre = inicial?.Nombre ?? "Cámara";
    [ObservableProperty] private string _host = inicial?.Host ?? "";
    [ObservableProperty] private string _puerto = (inicial?.Puerto ?? Camara.PuertoRtsp).ToString();
    [ObservableProperty] private string _usuario = inicial?.Usuario ?? "";
    [ObservableProperty] private bool _calidadAlta = inicial?.Calidad != Calidad.Baja;

    /// <summary>La contraseña la pone la ventana (un PasswordBox no se puede enlazar).</summary>
    public string Contrasena { get; set; } = inicial?.Contrasena ?? "";

    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _resultadoPrueba;
    [ObservableProperty] private bool _pruebaBien;
    [ObservableProperty] private bool _probando;

    /// <summary>El resultado al guardar (null mientras no se guarde).</summary>
    public CamaraFormulario? Resultado { get; private set; }

    /// <summary>Valida con las mismas reglas que la cámara. true si se puede guardar.</summary>
    public bool Guardar()
    {
        if (!int.TryParse(Puerto.Trim(), out var puerto))
        {
            Error = "El puerto tiene que ser un número (el normal es 554).";
            return false;
        }
        var calidad = CalidadAlta ? Calidad.Alta : Calidad.Baja;
        try
        {
            var c = Camara.Crear(Nombre, Host, puerto, Usuario, Contrasena, calidad);
            Resultado = CamaraFormulario.De(c);
            Error = null;
            return true;
        }
        catch (DatoNoValido e)
        {
            Error = e.Message;
            return false;
        }
    }

    [RelayCommand]
    private async Task Probar()
    {
        if (!Camara.EsHostValido(Host.Trim()))
        {
            PruebaBien = false;
            ResultadoPrueba = "Pon primero la IP de la cámara (por ejemplo 192.168.1.45).";
            return;
        }
        if (!int.TryParse(Puerto.Trim(), out var puerto) || puerto is < 1 or > 65535) puerto = Camara.PuertoRtsp;
        Probando = true;
        ResultadoPrueba = "Comprobando…";
        try
        {
            var estado = await red.ComprobarAsync(Host.Trim(), puerto);
            PruebaBien = estado == EstadoRed.Responde;
            ResultadoPrueba = estado switch
            {
                EstadoRed.Responde => "La cámara responde. Si luego no se ve, revisa el usuario y la contraseña.",
                EstadoRed.NoEncontrada => "No se encuentra ese nombre en la red.",
                _ => "No responde. Comprueba la IP (app Tapo → Ajustes → Información del dispositivo) y que el PC esté en la misma wifi.",
            };
        }
        finally
        {
            Probando = false;
        }
    }
}
