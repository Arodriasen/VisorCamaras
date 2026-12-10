using VisorCamaras.Domain;

namespace VisorCamaras.App.ViewModels;

/// <summary>Los datos de una cámara tal como salen del formulario.</summary>
public sealed record CamaraFormulario(string Nombre, string Host, int Puerto, string Usuario, string Contrasena, Calidad Calidad)
{
    public static CamaraFormulario De(Camara c) => new(c.Nombre, c.Host, c.Puerto, c.Usuario, c.Contrasena, c.Calidad);
}
