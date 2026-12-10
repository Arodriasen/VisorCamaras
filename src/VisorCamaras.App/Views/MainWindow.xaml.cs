using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using VisorCamaras.Domain;
using VisorCamaras.App.ViewModels;
using VisorCamaras.Application;

namespace VisorCamaras.App.Views;

public partial class MainWindow : Window, IDialogos
{
    private readonly IComprobadorRed _red;
    /// <summary>Para el botón «Buscar» del formulario de cámara (lo pone App).</summary>
    public IBuscadorCamaras? Buscador { get; set; }
    /// <summary>Las IP de las cámaras ya añadidas (para marcarlas al buscar).</summary>
    public Func<IReadOnlyCollection<string>>? HostsAnadidos { get; set; }
    private bool _pantallaCompleta;
    private WindowState _estadoPrevio;

    public MainWindow(IComprobadorRed red)
    {
        _red = red;
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged viejo) viejo.PropertyChanged -= AlCambiarVm;
            if (e.NewValue is INotifyPropertyChanged nuevo) nuevo.PropertyChanged += AlCambiarVm;
            PonerPanel();
        };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void AlCambiarVm(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.PanelVisible)) PonerPanel();
    }

    private void PonerPanel()
    {
        var ver = Vm?.PanelVisible != false && !_pantallaCompleta;
        Panel.Visibility = ver ? Visibility.Visible : Visibility.Collapsed;
        ColumnaPanel.Width = ver ? new GridLength(250) : new GridLength(0);
    }

    // ——— Pantalla completa ———

    private void AlternarPantallaCompleta(object sender, RoutedEventArgs e) => PantallaCompleta(!_pantallaCompleta);

    private void PantallaCompleta(bool si)
    {
        if (si == _pantallaCompleta) return;
        _pantallaCompleta = si;
        if (si)
        {
            _estadoPrevio = WindowState;
            // Hay que salir de «maximizada» antes de quitar el borde para que tape también la barra de tareas.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _estadoPrevio;
        }
        BarraVideo.Visibility = si ? Visibility.Collapsed : Visibility.Visible;
        SalirPantallaCompleta.Visibility = si ? Visibility.Visible : Visibility.Collapsed;
        PonerPanel();
    }

    /// <summary>
    /// Una casilla del mosaico ya está en pantalla: se le da su reproductor y empieza el vídeo. Se hace después de
    /// que el VideoView tenga su ventana nativa; si VLC empieza antes, recibe el vídeo pero no lo pinta.
    /// </summary>
    private void AlCargarTesela(object sender, RoutedEventArgs e)
    {
        if (sender is not LibVLCSharp.WPF.VideoView vista || vista.DataContext is not TeselaMosaico tesela) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (!vista.IsLoaded || vista.DataContext != tesela) return;
            vista.MediaPlayer = tesela.Reproductor.Player;
            tesela.Ver();
        });
    }

    private void AlPulsarVideo(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) PantallaCompleta(!_pantallaCompleta);
    }

    // ——— Mover la cámara (flechas en pantalla o del teclado) ———

    private void AlPulsarFlecha(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string lado } && Enum.TryParse<Direccion>(lado, out var direccion))
            Vm?.EmpezarMover(direccion);
    }

    private void AlSoltarFlecha(object sender, MouseButtonEventArgs e) => Vm?.PararMover();

    // Si se suelta fuera del botón o la ventana pierde el ratón, también se para.
    private void AlPerderFlecha(object sender, MouseEventArgs e) => Vm?.PararMover();

    private void AlDesactivar(object? sender, EventArgs e) => Vm?.PararMover();

    /// <summary>Las flechas del teclado mueven la cámara, salvo si se está en la lista de cámaras.</summary>
    private static Direccion? DireccionDe(KeyEventArgs e)
    {
        if (e.OriginalSource is DependencyObject o && (o is TextBoxBase || FindAncestor<ListBox>(o) is not null)) return null;
        return e.Key switch
        {
            Key.Up => Direccion.Arriba,
            Key.Down => Direccion.Abajo,
            Key.Left => Direccion.Izquierda,
            Key.Right => Direccion.Derecha,
            _ => null,
        };
    }

    private static T? FindAncestor<T>(DependencyObject? o) where T : DependencyObject
    {
        while (o is not null and not T) o = o is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o);
        return o as T;
    }

    private void AlSoltarTecla(object sender, KeyEventArgs e)
    {
        if (DireccionDe(e) is null) return;
        Vm?.PararMover();
        e.Handled = true;
    }

    private void AlPulsarTecla(object sender, KeyEventArgs e)
    {
        if (DireccionDe(e) is { } direccion)
        {
            if (!e.IsRepeat && Vm?.VerMando == true) Vm.EmpezarMover(direccion);
            e.Handled = Vm?.VerMando == true;
            return;
        }
        if (e.Key == Key.F11) PantallaCompleta(!_pantallaCompleta);
        else if (e.Key == Key.Escape && _pantallaCompleta) PantallaCompleta(false);
        else return;
        e.Handled = true;
    }

    // ——— Diálogos ———

    public CamaraFormulario? PedirCamara(CamaraFormulario? inicial)
    {
        var editor = new EditorCamaraWindow(new EditorCamaraViewModel(_red, inicial, Buscador, HostsAnadidos?.Invoke())) { Owner = this, Topmost = Topmost };
        return editor.ShowDialog() == true ? editor.Vm.Resultado : null;
    }

    public string? PedirContrasenaTapo(string? motivo)
    {
        var ventana = new ContrasenaTapoWindow(motivo) { Owner = this, Topmost = Topmost };
        return ventana.ShowDialog() == true ? ventana.Contrasena : null;
    }

    public bool Confirmar(string pregunta) =>
        MessageBox.Show(this, pregunta, "Visor de cámaras", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
}

/// <summary>true ↔ false (para el botón «SD», que es lo contrario de «HD»).</summary>
public sealed class InvertirBool : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

/// <summary>true si hay algo (para disparadores que dependen de si un texto existe).</summary>
public sealed class EsNoNulo : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) => value is not null;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
