using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.Infrastructure;

/// <summary>
/// Guarda la configuración en un JSON (por defecto %AppData%\VisorCamaras\config.json). La contraseña
/// de cada cámara va cifrada con DPAPI: solo tu usuario de Windows, en este PC, puede leerla.
/// </summary>
public sealed class AlmacenJson(string archivo) : IAlmacenConfiguracion
{
    private static readonly byte[] Entropia = "VisorCamaras.v1"u8.ToArray();
    private static readonly JsonSerializerOptions Opciones = new() { WriteIndented = true };

    public static string ArchivoPorDefecto =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisorCamaras", "config.json");

    public string Archivo => archivo;

    public Configuracion Cargar()
    {
        if (!File.Exists(archivo)) return Configuracion.Vacia;
        var dto = JsonSerializer.Deserialize<ConfiguracionDto>(File.ReadAllText(archivo), Opciones);
        if (dto is null) return Configuracion.Vacia;

        var camaras = new List<Camara>();
        foreach (var c in dto.Camaras ?? [])
        {
            try
            {
                camaras.Add(Camara.Cargar(c.Id, c.Nombre, c.Host, c.Puerto, c.Usuario, Descifrar(c.Contrasena), c.Calidad, c.Mac, c.Modelo, c.PuedeMover));
            }
            catch (Exception e) when (e is DatoNoValido or CryptographicException or FormatException)
            {
                // Una cámara dañada (o copiada de otro PC, donde la contraseña no se puede descifrar)
                // no impide abrir las demás.
            }
        }
        var a = dto.Ajustes ?? new AjustesDto();
        return new Configuracion(camaras, new Ajustes
        {
            UltimaCamara = a.UltimaCamara,
            SiempreEncima = a.SiempreEncima,
            Silencio = a.Silencio,
            PanelVisible = a.PanelVisible,
            MandoVisible = a.MandoVisible,
            ContrasenaTapo = DescifrarOpcional(a.ContrasenaTapo),
            Mosaico = a.Mosaico,
        });
    }

    public void Guardar(Configuracion configuracion)
    {
        var dto = new ConfiguracionDto
        {
            Camaras = configuracion.Camaras
                .Select(c => new CamaraDto
                {
                    Id = c.Id,
                    Nombre = c.Nombre,
                    Host = c.Host,
                    Puerto = c.Puerto,
                    Usuario = c.Usuario,
                    Contrasena = Cifrar(c.Contrasena),
                    Calidad = c.Calidad,
                    Mac = c.Mac,
                    Modelo = c.Modelo,
                    PuedeMover = c.PuedeMover,
                })
                .ToList(),
            Ajustes = new AjustesDto
            {
                UltimaCamara = configuracion.Ajustes.UltimaCamara,
                SiempreEncima = configuracion.Ajustes.SiempreEncima,
                Silencio = configuracion.Ajustes.Silencio,
                PanelVisible = configuracion.Ajustes.PanelVisible,
                MandoVisible = configuracion.Ajustes.MandoVisible,
                ContrasenaTapo = configuracion.Ajustes.ContrasenaTapo is { } t ? Cifrar(t) : null,
                Mosaico = configuracion.Ajustes.Mosaico,
            },
        };
        Directory.CreateDirectory(Path.GetDirectoryName(archivo)!);
        // Primero a un temporal y luego se cambia: si se corta a medias, no se pierde lo que había.
        var temporal = archivo + ".tmp";
        File.WriteAllText(temporal, JsonSerializer.Serialize(dto, Opciones));
        File.Move(temporal, archivo, overwrite: true);
    }

    private static string Cifrar(string texto) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(texto), Entropia, DataProtectionScope.CurrentUser));

    /// <summary>Si falta o no se puede descifrar (otro PC), es como si no estuviera: se volverá a pedir.</summary>
    private static string? DescifrarOpcional(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        try
        {
            return Descifrar(base64);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static string Descifrar(string base64) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(base64), Entropia, DataProtectionScope.CurrentUser));

    private sealed class ConfiguracionDto
    {
        public List<CamaraDto>? Camaras { get; set; }
        public AjustesDto? Ajustes { get; set; }
    }

    private sealed class CamaraDto
    {
        public Guid Id { get; set; }
        public string Nombre { get; set; } = "";
        public string Host { get; set; } = "";
        public int Puerto { get; set; } = Camara.PuertoRtsp;
        public string Usuario { get; set; } = "";
        /// <summary>Cifrada con DPAPI, en base64.</summary>
        public string Contrasena { get; set; } = "";
        public Calidad Calidad { get; set; }
        public string? Mac { get; set; }
        public string? Modelo { get; set; }
        public bool? PuedeMover { get; set; }
    }

    private sealed class AjustesDto
    {
        public Guid? UltimaCamara { get; set; }
        public bool SiempreEncima { get; set; }
        public bool Silencio { get; set; } = true;
        public bool PanelVisible { get; set; } = true;
        public bool MandoVisible { get; set; } = true;
        public bool Mosaico { get; set; }
        /// <summary>Contraseña de la cuenta TP-Link, cifrada con DPAPI.</summary>
        public string? ContrasenaTapo { get; set; }
    }
}
