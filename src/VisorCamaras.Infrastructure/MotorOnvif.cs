using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.Infrastructure;

/// <summary>
/// Gira la cámara por ONVIF (puerto 2020 en las Tapo), con la misma «cuenta de la cámara» que el vídeo.
/// Mensajes SOAP a mano, sin librerías: ContinuousMove para empezar a girar y Stop para parar.
/// Si la cámara no acepta el giro continuo, se mueve a pasos (RelativeMove).
/// </summary>
public sealed class MotorOnvif : IMotorCamara, IDescriptorCamara, IDisposable
{
    /// <summary>
    /// Modelo (GetDeviceInformation) y si gira (GetNodes del servicio PTZ: una cámara fija no tiene nodos con
    /// espacios de giro, o contesta con error). Lo que no se pueda saber queda en null.
    /// </summary>
    public async Task<DescripcionCamara> DescribirAsync(Camara camara, CancellationToken cancelar = default)
    {
        Sesion s;
        try
        {
            s = await SesionAsync(camara, cancelar);
        }
        catch (Exception e) when (e is ErrorMovimiento or FalloSoap)
        {
            return new DescripcionCamara(null, null);
        }

        string? modelo = null;
        try
        {
            var info = await EnviarAsync(camara, s, NsDevice, $"""<GetDeviceInformation xmlns="{NsDevice}"/>""", cancelar);
            modelo = info.Descendants().FirstOrDefault(e => e.Name.LocalName == "Model")?.Value.Trim();
        }
        catch (Exception e) when (e is ErrorMovimiento or FalloSoap)
        {
            // Sin modelo: no pasa nada.
        }

        bool? puedeMover;
        try
        {
            var nodos = await EnviarAsync(camara, s, NsPtz, $"""<GetNodes xmlns="{NsPtz}"/>""", cancelar);
            puedeMover = nodos.Descendants().Any(e => e.Name.LocalName is "ContinuousPanTiltVelocitySpace" or "RelativePanTiltTranslationSpace" or "AbsolutePanTiltPositionSpace");
        }
        catch (FalloSoap)
        {
            puedeMover = false;
        }
        catch (ErrorMovimiento)
        {
            // Fallo de red o un «500» vacío (modo privacidad): no se sabe; se vuelve a preguntar otra vez.
            puedeMover = null;
        }
        return new DescripcionCamara(string.IsNullOrWhiteSpace(modelo) ? null : modelo, puedeMover);
    }

    private const string NsPtz = "http://www.onvif.org/ver20/ptz/wsdl";
    private const string NsMedia = "http://www.onvif.org/ver10/media/wsdl";
    private const string NsDevice = "http://www.onvif.org/ver10/device/wsdl";
    private const string NsSchema = "http://www.onvif.org/ver10/schema";
    /// <summary>Velocidad de giro (de 0 a 1): la mitad va bien para apuntar sin pasarse.</summary>
    private const double Velocidad = 0.5;
    /// <summary>Lo que gira cada paso si la cámara solo se mueve a pasos.</summary>
    private const double Paso = 0.1;

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Sesion> _sesiones = new();

    /// <summary>Lo que se sabe de cada cámara: su perfil, el desfase de su reloj y si gira continuo.</summary>
    private sealed record Sesion(string Perfil, TimeSpan Desfase, bool SoloPasos);

    public MotorOnvif(HttpMessageHandler? manejador = null)
    {
        _http = manejador is null ? new HttpClient() : new HttpClient(manejador);
        _http.Timeout = TimeSpan.FromSeconds(5);
    }

    public Task MoverAsync(Camara camara, Direccion direccion, CancellationToken cancelar = default) =>
        Traducir(() => MoverInternoAsync(camara, direccion, cancelar));

    public Task PararAsync(Camara camara, CancellationToken cancelar = default) =>
        Traducir(() => PararInternoAsync(camara, cancelar));

    private static async Task Traducir(Func<Task> accion)
    {
        try
        {
            await accion();
        }
        catch (FalloSoap e)
        {
            throw new ErrorMovimiento($"La cámara no se deja mover desde el PC ({e.Message}).", e);
        }
    }

    private async Task MoverInternoAsync(Camara camara, Direccion direccion, CancellationToken cancelar)
    {
        var (x, y) = direccion switch
        {
            Direccion.Izquierda => (-1, 0),
            Direccion.Derecha => (1, 0),
            Direccion.Arriba => (0, 1),
            _ => (0, -1),
        };
        var s = await SesionAsync(camara, cancelar);
        if (!s.SoloPasos)
        {
            try
            {
                await EnviarAsync(camara, s, NsPtz,
                    $"""<ContinuousMove xmlns="{NsPtz}"><ProfileToken>{Xml(s.Perfil)}</ProfileToken><Velocity><PanTilt xmlns="{NsSchema}" x="{Num(x * Velocidad)}" y="{Num(y * Velocidad)}"/></Velocity></ContinuousMove>""",
                    cancelar);
                return;
            }
            catch (FalloSoap)
            {
                // No sabe girar continuo: desde ahora, a pasos.
                s = s with { SoloPasos = true };
                _sesiones[Clave(camara)] = s;
            }
        }
        await EnviarAsync(camara, s, NsPtz,
            $"""<RelativeMove xmlns="{NsPtz}"><ProfileToken>{Xml(s.Perfil)}</ProfileToken><Translation><PanTilt xmlns="{NsSchema}" x="{Num(x * Paso)}" y="{Num(y * Paso)}"/></Translation></RelativeMove>""",
            cancelar);
    }

    private async Task PararInternoAsync(Camara camara, CancellationToken cancelar)
    {
        var s = await SesionAsync(camara, cancelar);
        if (s.SoloPasos) return;
        await EnviarAsync(camara, s, NsPtz,
            $"""<Stop xmlns="{NsPtz}"><ProfileToken>{Xml(s.Perfil)}</ProfileToken><PanTilt>true</PanTilt><Zoom>false</Zoom></Stop>""",
            cancelar);
    }

    private static string Clave(Camara c) => $"{c.Host}|{c.Usuario}|{c.Contrasena.GetHashCode()}";

    private async Task<Sesion> SesionAsync(Camara camara, CancellationToken cancelar)
    {
        if (_sesiones.TryGetValue(Clave(camara), out var s)) return s;

        // Primero la hora de la cámara (sin contraseña): la clave que se manda lleva la hora y, si los relojes
        // no coinciden, la cámara la rechaza.
        var desfase = TimeSpan.Zero;
        try
        {
            var hora = await EnviarAsync(camara, null, NsDevice, $"""<GetSystemDateAndTime xmlns="{NsDevice}"/>""", cancelar);
            if (LeerHoraUtc(hora) is { } utc) desfase = utc - DateTime.UtcNow;
        }
        catch (FalloSoap)
        {
            // Sin la hora se prueba con la del PC.
        }

        var provisional = new Sesion("", desfase, false);
        var perfiles = await EnviarAsync(camara, provisional, NsMedia, $"""<GetProfiles xmlns="{NsMedia}"/>""", cancelar);
        var perfil = perfiles.Descendants().FirstOrDefault(e => e.Name.LocalName == "Profiles")?.Attribute("token")?.Value
            ?? throw new ErrorMovimiento("La cámara no ha dicho qué perfil usar para moverla.");
        s = provisional with { Perfil = perfil };
        _sesiones[Clave(camara)] = s;
        return s;
    }

    internal static DateTime? LeerHoraUtc(XDocument respuesta)
    {
        var utc = respuesta.Descendants().FirstOrDefault(e => e.Name.LocalName == "UTCDateTime");
        int? V(string padre, string hijo) =>
            int.TryParse(utc?.Elements().FirstOrDefault(e => e.Name.LocalName == padre)?.Elements().FirstOrDefault(e => e.Name.LocalName == hijo)?.Value,
                out var n) ? n : null;
        if (V("Date", "Year") is not { } a || V("Date", "Month") is not { } m || V("Date", "Day") is not { } d) return null;
        try
        {
            return new DateTime(a, m, d, V("Time", "Hour") ?? 0, V("Time", "Minute") ?? 0, V("Time", "Second") ?? 0, DateTimeKind.Utc);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>La cámara ha contestado con un error SOAP (no un fallo de red ni de contraseña).</summary>
    private sealed class FalloSoap(string motivo) : Exception(motivo);

    private async Task<XDocument> EnviarAsync(Camara camara, Sesion? sesion, string accionNs, string cuerpo, CancellationToken cancelar)
    {
        var host = IPAddress.TryParse(camara.Host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{camara.Host}]" : camara.Host;
        var url = $"http://{host}:{Camara.PuertoOnvif}/onvif/service";
        var cabecera = sesion is null ? "" : Seguridad(camara.Usuario, camara.Contrasena, DateTime.UtcNow + sesion.Desfase);
        var sobre = $"""<?xml version="1.0" encoding="utf-8"?><s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Header>{cabecera}</s:Header><s:Body>{cuerpo}</s:Body></s:Envelope>""";

        using var peticion = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(sobre, Encoding.UTF8) };
        peticion.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/soap+xml; charset=utf-8");

        HttpResponseMessage respuesta;
        try
        {
            respuesta = await _http.SendAsync(peticion, cancelar);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancelar.IsCancellationRequested)
        {
            throw new ErrorMovimiento("La cámara no contesta para moverla (puerto 2020). ¿Está encendida y en la misma red?", e);
        }

        using (respuesta)
        {
            var texto = await respuesta.Content.ReadAsStringAsync(cancelar);
            XDocument? doc = null;
            try
            {
                doc = XDocument.Parse(texto);
            }
            catch (System.Xml.XmlException)
            {
                // Contestación que no es XML: se trata abajo según el código.
            }

            var fallo = doc?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Fault");
            if (respuesta.IsSuccessStatusCode && doc is not null && fallo is null) return doc;

            var motivo = string.Join(" ", fallo?.Descendants().Where(e => !e.HasElements).Select(e => e.Value.Trim()) ?? []).Trim();
            if (respuesta.StatusCode == HttpStatusCode.Unauthorized || motivo.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase)
                || motivo.Contains("authority", StringComparison.OrdinalIgnoreCase) || motivo.Contains("Sender not Authorized", StringComparison.OrdinalIgnoreCase))
            {
                _sesiones.TryRemove(Clave(camara), out _);
                throw new ErrorMovimiento("La cámara no acepta el usuario o la contraseña para moverla (son los de la «cuenta de la cámara»).");
            }
            if (fallo is not null) throw new FalloSoap(motivo.Length > 0 ? motivo : "Error de la cámara");
            // Las Tapo contestan «500» vacío a las órdenes de movimiento cuando tienen puesto el modo
            // privacidad (la lente escondida hacia abajo).
            throw new ErrorMovimiento(respuesta.StatusCode == HttpStatusCode.InternalServerError && texto.Length == 0
                ? "La cámara no se deja mover ahora. Si tiene puesto el modo privacidad, quítalo (botón del ojo)."
                : $"La cámara ha contestado algo raro al moverla ({(int)respuesta.StatusCode}).");
        }
    }

    /// <summary>La cabecera WS-Security con la contraseña resumida (nunca va tal cual por la red).</summary>
    internal static string Seguridad(string usuario, string contrasena, DateTime ahoraUtc)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var creado = ahoraUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var digest = Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(creado), .. Encoding.UTF8.GetBytes(contrasena)]));
        return $"""<Security s:mustUnderstand="1" xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd"><UsernameToken><Username>{Xml(usuario)}</Username><Password Type="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest">{digest}</Password><Nonce EncodingType="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary">{Convert.ToBase64String(nonce)}</Nonce><Created xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">{creado}</Created></UsernameToken></Security>""";
    }

    private static string Xml(string texto) => SecurityElement.Escape(texto);

    private static string Num(double n) => n.ToString("0.0##", CultureInfo.InvariantCulture);

    public void Dispose() => _http.Dispose();
}
