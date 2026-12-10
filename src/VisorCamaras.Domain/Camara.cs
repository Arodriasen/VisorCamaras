using System.Net;
using System.Text.RegularExpressions;

namespace VisorCamaras.Domain;

/// <summary>Las dos emisiones que dan las cámaras Tapo: alta (1080p) y baja (más ligera).</summary>
public enum Calidad
{
    Alta,
    Baja,
}

/// <summary>Hacia dónde se gira la cámara.</summary>
public enum Direccion
{
    Arriba,
    Abajo,
    Izquierda,
    Derecha,
}

/// <summary>Un dato de una cámara que no vale (sin nombre, IP mal escrita…).</summary>
public sealed class DatoNoValido(string mensaje) : Exception(mensaje);

/// <summary>
/// Una cámara IP de la red de casa que emite por RTSP (las Tapo enchufadas a la corriente). Usuario y contraseña
/// son los de la «cuenta de la cámara» que se crea en la app Tapo, no los de la cuenta TP-Link.
/// </summary>
public sealed partial class Camara
{
    public const int PuertoRtsp = 554;
    /// <summary>Puerto ONVIF de las Tapo (por donde se mueve la cámara).</summary>
    public const int PuertoOnvif = 2020;

    public Guid Id { get; }
    public string Nombre { get; private set; }
    public string Host { get; private set; }
    public int Puerto { get; private set; }
    public string Usuario { get; private set; }
    public string Contrasena { get; private set; }
    public Calidad Calidad { get; private set; }
    /// <summary>
    /// La dirección física de la cámara (02:1A:2B:3C:4D:5E). No cambia aunque el router le dé otra IP:
    /// así se la reconoce al buscarla por la red. Se aprende sola la primera vez que se ve.
    /// </summary>
    public string? Mac { get; private set; }

    /// <summary>El modelo que dice la propia cámara («Tapo C200», «Tapo C110»…); null si aún no se sabe.</summary>
    public string? Modelo { get; private set; }

    /// <summary>¿Gira? (las Tapo C2xx y C5xx sí; las fijas como la C100 o la C310, no). null = aún no se sabe.</summary>
    public bool? PuedeMover { get; private set; }

    /// <summary>Apunta lo que la cámara dice de sí misma. true si ha cambiado algo.</summary>
    public bool RecordarDescripcion(string? modelo, bool? puedeMover)
    {
        modelo = string.IsNullOrWhiteSpace(modelo) ? Modelo : modelo.Trim();
        puedeMover ??= PuedeMover;
        if (modelo == Modelo && puedeMover == PuedeMover) return false;
        Modelo = modelo;
        PuedeMover = puedeMover;
        return true;
    }

    private Camara(Guid id, string nombre, string host, int puerto, string usuario, string contrasena, Calidad calidad)
    {
        Id = id;
        Nombre = nombre;
        Host = host;
        Puerto = puerto;
        Usuario = usuario;
        Contrasena = contrasena;
        Calidad = calidad;
    }

    public static Camara Crear(string nombre, string host, int puerto, string usuario, string contrasena, Calidad calidad = Calidad.Alta) =>
        Cargar(Guid.NewGuid(), nombre, host, puerto, usuario, contrasena, calidad);

    /// <summary>Reconstruye una cámara guardada (con su id), validando igual que al crearla.</summary>
    public static Camara Cargar(Guid id, string nombre, string host, int puerto, string usuario, string contrasena, Calidad calidad,
        string? mac = null, string? modelo = null, bool? puedeMover = null)
    {
        var c = new Camara(id, "", "", PuertoRtsp, "", "", calidad);
        c.Cambiar(nombre, host, puerto, usuario, contrasena);
        c.Mac = NormalizarMac(mac);
        c.RecordarDescripcion(modelo, puedeMover);
        return c;
    }

    public void Cambiar(string nombre, string host, int puerto, string usuario, string contrasena)
    {
        nombre = nombre.Trim();
        host = host.Trim();
        usuario = usuario.Trim();
        if (nombre.Length == 0) throw new DatoNoValido("Ponle un nombre a la cámara.");
        if (nombre.Length > 60) throw new DatoNoValido("El nombre es demasiado largo (máximo 60 letras).");
        if (!EsHostValido(host)) throw new DatoNoValido("La dirección no es válida. Pon la IP de la cámara, por ejemplo 192.168.1.45.");
        if (puerto is < 1 or > 65535) throw new DatoNoValido("El puerto tiene que estar entre 1 y 65535 (el normal es 554).");
        if (usuario.Length == 0) throw new DatoNoValido("Falta el usuario de la cuenta de la cámara.");
        if (contrasena.Length == 0) throw new DatoNoValido("Falta la contraseña de la cuenta de la cámara.");

        Nombre = nombre;
        Host = host;
        Puerto = puerto;
        Usuario = usuario;
        Contrasena = contrasena;
    }

    public void ElegirCalidad(Calidad calidad) => Calidad = calidad;

    /// <summary>La cámara tiene otra IP (el router se la ha cambiado).</summary>
    public void CambiarHost(string host)
    {
        host = host.Trim();
        if (!EsHostValido(host)) throw new DatoNoValido("La dirección no es válida.");
        Host = host;
    }

    /// <summary>Apunta la MAC de la cámara. false si no vale o ya era esa.</summary>
    public bool RecordarMac(string mac)
    {
        var normal = NormalizarMac(mac);
        if (normal is null || normal == Mac) return false;
        Mac = normal;
        return true;
    }

    /// <summary>«02-1a-2b-3c-4d-5e» → «02:1A:2B:3C:4D:5E»; null si no es una MAC (o es todo ceros).</summary>
    public static string? NormalizarMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var hex = string.Concat(mac.Where(Uri.IsHexDigit)).ToUpperInvariant();
        if (hex.Length != 12 || mac.Count(char.IsLetterOrDigit) != 12 || hex.Trim('0').Length == 0) return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>¿Es una IPv4 normal? (solo así se puede buscar por la red de casa).</summary>
    public bool HostEsIpV4 => IpV4Completa().IsMatch(Host);

    /// <summary>
    /// La dirección del vídeo, sin usuario ni contraseña (van aparte al abrirla, para que no queden
    /// escritas en ningún registro): rtsp://192.168.1.45:554/stream1.
    /// </summary>
    public Uri DireccionRtsp(Calidad calidad)
    {
        var host = IPAddress.TryParse(Host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{Host}]" : Host;
        var ruta = calidad == Calidad.Alta ? "stream1" : "stream2";
        return new Uri($"rtsp://{host}:{Puerto}/{ruta}");
    }

    public Uri DireccionRtsp() => DireccionRtsp(Calidad);

    /// <summary>Una IP (v4 o v6) o un nombre de equipo de la red (camara-salon, camara.local).</summary>
    public static bool EsHostValido(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253) return false;
        if (IPAddress.TryParse(host, out _)) return host.Contains(':') || IpV4Completa().IsMatch(host);
        return NombreEquipo().IsMatch(host);
    }

    // IPAddress.TryParse acepta «192.168» o «1»; aquí se exige la forma normal con cuatro números.
    [GeneratedRegex(@"^(25[0-5]|2[0-4]\d|1?\d?\d)(\.(25[0-5]|2[0-4]\d|1?\d?\d)){3}$")]
    private static partial Regex IpV4Completa();

    [GeneratedRegex(@"^(?=.*[A-Za-z])[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$")]
    private static partial Regex NombreEquipo();
}
