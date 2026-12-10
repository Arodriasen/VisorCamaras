using System.Windows;
using VisorCamaras.App.ViewModels;

namespace VisorCamaras.App.Views;

public partial class EditorCamaraWindow : Window
{
    public EditorCamaraViewModel Vm { get; }

    public EditorCamaraWindow(EditorCamaraViewModel vm)
    {
        Vm = vm;
        DataContext = vm;
        InitializeComponent();
        // Un PasswordBox no se enlaza: se rellena y se lee a mano.
        CampoContrasena.Password = vm.Contrasena;
        Loaded += (_, _) =>
        {
            CampoNombre.Focus();
            CampoNombre.SelectAll();
        };
    }

    private void AlCambiarContrasena(object sender, RoutedEventArgs e) => Vm.Contrasena = CampoContrasena.Password;

    private void AlGuardar(object sender, RoutedEventArgs e)
    {
        if (Vm.Guardar()) DialogResult = true;
    }
}
