using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.App.ViewModels;

/// <summary>Formulario para añadir o cambiar una cámara, con botón para comprobar que responde.</summary>
public sealed partial class EditorCamaraViewModel(IComprobadorRed red, CamaraFormulario? inicial, IBuscadorCamaras? buscador = null,
    IReadOnlyCollection<string>? hostsYaAnadidos = null) : ObservableObject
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

    // ——— Buscar cámaras en la red ———

    /// <summary>Una cámara encontrada, como se enseña en la lista del formulario.</summary>
    public sealed record Opcion(CamaraEncontrada Camara, bool YaAnadida)
    {
        public string Titulo => Camara.Modelo is { } m ? $"Tapo {m}".Replace("Tapo Tapo", "Tapo") : "Cámara";
        public string Detalle => YaAnadida ? $"{Camara.Ip} · ya está en la lista" : Camara.Ip;
    }

    public bool PuedeBuscar => buscador is not null;
    public ObservableCollection<Opcion> Encontradas { get; } = [];
    public bool HayEncontradas => Encontradas.Count > 0;
    [ObservableProperty] private bool _buscando;
    [ObservableProperty] private string? _resultadoBusqueda;
    [ObservableProperty] private Opcion? _elegida;

    [RelayCommand]
    private async Task Buscar()
    {
        if (buscador is null || Buscando) return;
        Buscando = true;
        Encontradas.Clear();
        OnPropertyChanged(nameof(HayEncontradas));
        ResultadoBusqueda = "Buscando cámaras en tu red…";
        try
        {
            var halladas = await buscador.BuscarAsync();
            foreach (var c in halladas) Encontradas.Add(new Opcion(c, hostsYaAnadidos?.Contains(c.Ip) == true));
            OnPropertyChanged(nameof(HayEncontradas));
            ResultadoBusqueda = halladas.Count switch
            {
                0 => "No se ha encontrado ninguna. Comprueba que la cámara esté encendida y el PC en la misma wifi, o escribe la IP a mano.",
                1 => "Se ha encontrado una cámara: elígela para rellenar la IP.",
                _ => $"Se han encontrado {halladas.Count} cámaras: elige una para rellenar la IP.",
            };
            if (halladas.Count == 1 && !Encontradas[0].YaAnadida) Elegida = Encontradas[0];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ResultadoBusqueda = "No se ha podido buscar en la red. Escribe la IP a mano.";
        }
        finally
        {
            Buscando = false;
        }
    }

    /// <summary>Al elegir una cámara encontrada se rellena la IP (y el nombre, si aún es el de por defecto).</summary>
    partial void OnElegidaChanged(Opcion? value)
    {
        if (value is null) return;
        Host = value.Camara.Ip;
        Puerto = Camara.PuertoRtsp.ToString();
        if (EsNueva && Nombre is "Cámara" or "" && value.Camara.Modelo is not null) Nombre = value.Titulo;
        ResultadoPrueba = null;
    }
}
