using System.Windows;

namespace VisorCamaras.App.Views;

/// <summary>Pide la contraseña de la cuenta TP-Link (para el modo privacidad).</summary>
public partial class ContrasenaTapoWindow : Window
{
    public string? Contrasena { get; private set; }

    public ContrasenaTapoWindow(string? motivo)
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(motivo))
        {
            Motivo.Text = motivo;
            Motivo.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) => Campo.Focus();
    }

    private void AlAceptar(object sender, RoutedEventArgs e)
    {
        if (Campo.Password.Length == 0)
        {
            Campo.Focus();
            return;
        }
        Contrasena = Campo.Password;
        DialogResult = true;
    }
}
