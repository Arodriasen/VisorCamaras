using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using VisorCamaras.App.Video;
using VisorCamaras.App.ViewModels;
using VisorCamaras.App.Views;
using VisorCamaras.Application;
using VisorCamaras.Infrastructure;
using VisorCamaras.Infrastructure.Tapo;

namespace VisorCamaras.App;

public partial class App : System.Windows.Application
{
    private MainViewModel? _main;
    private MotorOnvif? _motor;
    private ClienteTapo? _tapo;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var cultura = CultureInfo.GetCultureInfo("es-ES");
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = cultura;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(cultura.IetfLanguageTag)));

        DispatcherUnhandledException += (_, args) =>
        {
            RegistroErrores.Escribir(args.Exception);
            MessageBox.Show("Ha ocurrido un error inesperado:\n\n" + args.Exception.Message + "\n\nDetalle guardado en:\n" + RegistroErrores.Archivo,
                "Visor de cámaras", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            if (MainWindow is not { IsLoaded: true }) Shutdown(1);
        };

        // El motor de VLC que va con la app (carpeta libvlc junto al .exe).
        LibVLCSharp.Shared.Core.Initialize();

        // Para pruebas, VISORCAMARAS_CONFIG lleva la configuración a otro archivo.
        var archivo = Environment.GetEnvironmentVariable("VISORCAMARAS_CONFIG") ?? AlmacenJson.ArchivoPorDefecto;
        var gestor = new GestorCamaras(new AlmacenJson(archivo));
        try
        {
            gestor.Cargar();
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            RegistroErrores.Escribir(ex);
            MessageBox.Show($"No se ha podido leer la configuración ({archivo}). Se empieza sin cámaras; el archivo no se toca hasta que guardes algo.",
                "Visor de cámaras", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        var red = new ComprobadorTcp();
        var explorador = new ExploradorRed();
        var localizador = new LocalizadorCamaras(gestor, explorador);
        _motor = new MotorOnvif();
        MainViewModel.RegistrarError = RegistroErrores.Escribir;
        var reproductor = new Reproductor(red, localizador);
        var ventana = new MainWindow(red)
        {
            Buscador = new BuscadorCamaras(explorador),
            HostsAnadidos = () => gestor.Camaras.Select(c => c.Host).ToList(),
        };
        _tapo = new ClienteTapo();
        // Diagnóstico del modo privacidad: pasos y códigos de la cámara (sin contraseñas ni claves).
        var registroTapo = Path.Combine(Path.GetDirectoryName(RegistroErrores.Archivo)!, "tapo.log");
        _tapo.Registro = texto =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(registroTapo)!);
            File.AppendAllText(registroTapo, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {texto}\n");
        };
        // Las casillas del mosaico comparten el motor de VLC de la vista grande.
        _main = new MainViewModel(gestor, reproductor, ventana, _motor, _tapo, _motor, () => new Reproductor(red, localizador, reproductor.Vlc));
        ventana.DataContext = _main;
        MainWindow = ventana;
        ventana.Show();
        _main.Arrancar();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _main?.Dispose();
        _motor?.Dispose();
        _tapo?.Dispose();
        base.OnExit(e);
    }
}

/// <summary>Errores inesperados, en %LocalAppData%\VisorCamaras\errores.log.</summary>
internal static class RegistroErrores
{
    public static string Archivo { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VisorCamaras", "errores.log");

    public static void Escribir(Exception e)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Archivo)!);
            File.AppendAllText(Archivo, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e}\n\n");
        }
        catch
        {
            // Si ni siquiera se puede escribir el registro, no hay más que hacer.
        }
    }
}
