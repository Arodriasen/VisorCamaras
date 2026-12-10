using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.Infrastructure;

/// <summary>
/// Busca cámaras en la red de casa de dos formas a la vez:
/// <list type="bullet">
/// <item>WS-Discovery (lo que usan los grabadores ONVIF): un mensaje a 239.255.255.250:3702 al que cada cámara
/// contesta con su dirección y su modelo (las Tapo dicen «hardware/C200»).</item>
/// <item>Por si alguna no contesta: aparatos con el puerto de vídeo (554) y el de ONVIF (2020) abiertos.</item>
/// </list>
/// </summary>
public sealed partial class BuscadorCamaras(IExploradorRed red, TimeSpan? espera = null) : IBuscadorCamaras
{
    private static readonly IPEndPoint Multidifusion = new(IPAddress.Parse("239.255.255.250"), 3702);
    private readonly TimeSpan _espera = espera ?? TimeSpan.FromSeconds(3);

    public async Task<IReadOnlyList<CamaraEncontrada>> BuscarAsync(CancellationToken cancelar = default)
    {
        // Sin tiempo de espera (en las pruebas) no se pregunta a la red de verdad.
        var onvif = _espera > TimeSpan.Zero ? WsDiscoveryAsync(cancelar) : Task.FromResult(new List<(string Ip, string? Modelo)>());
        var puertos = PorPuertosAsync(cancelar);
        await Task.WhenAll(onvif, puertos);

        var porIp = new Dictionary<string, CamaraEncontrada>();
        foreach (var (ip, modelo) in onvif.Result)
            porIp[ip] = new CamaraEncontrada(ip, null, modelo);
        foreach (var ip in puertos.Result)
            porIp.TryAdd(ip, new CamaraEncontrada(ip, null, null));

        var resultado = new List<CamaraEncontrada>();
        foreach (var c in porIp.Values.OrderBy(c => IPAddress.Parse(c.Ip).GetAddressBytes()[3]))
            resultado.Add(c with { Mac = Camara.NormalizarMac(await red.MacDeAsync(c.Ip, cancelar)) });
        return resultado;
    }

    private async Task<List<string>> PorPuertosAsync(CancellationToken cancelar)
    {
        var conVideo = await red.BuscarAsync(Camara.PuertoRtsp, cancelar);
        var conOnvif = (await red.BuscarAsync(Camara.PuertoOnvif, cancelar)).Select(e => e.Ip).ToHashSet();
        return conVideo.Where(e => conOnvif.Contains(e.Ip)).Select(e => e.Ip).ToList();
    }

    /// <summary>Manda la pregunta por cada red del PC y recoge las respuestas durante unos segundos.</summary>
    private async Task<List<(string Ip, string? Modelo)>> WsDiscoveryAsync(CancellationToken cancelar)
    {
        var encontradas = new Dictionary<string, string?>();
        var tareas = IpsLocales().Select(async local =>
        {
            try
            {
                using var udp = new UdpClient(new IPEndPoint(local, 0));
                var mensaje = Encoding.UTF8.GetBytes(Sondeo());
                await udp.SendAsync(mensaje, Multidifusion, cancelar);
                using var tiempo = CancellationTokenSource.CreateLinkedTokenSource(cancelar);
                tiempo.CancelAfter(_espera);
                while (true)
                {
                    var r = await udp.ReceiveAsync(tiempo.Token);
                    if (LeerRespuesta(Encoding.UTF8.GetString(r.Buffer), r.RemoteEndPoint.Address) is { } c)
                        lock (encontradas) encontradas.TryAdd(c.Ip, c.Modelo);
                }
            }
            catch (OperationCanceledException) when (!cancelar.IsCancellationRequested)
            {
                // Se acabó el tiempo de escuchar.
            }
            catch (SocketException)
            {
                // Esa red no deja mandar a multidifusión: se sigue con las demás.
            }
        });
        await Task.WhenAll(tareas);
        return encontradas.Select(p => (p.Key, p.Value)).ToList();
    }

    private static string Sondeo() =>
        $"""<?xml version="1.0" encoding="UTF-8"?><e:Envelope xmlns:e="http://www.w3.org/2003/05/soap-envelope" xmlns:w="http://schemas.xmlsoap.org/ws/2004/08/addressing" xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery" xmlns:dn="http://www.onvif.org/ver10/network/wsdl"><e:Header><w:MessageID>uuid:{Guid.NewGuid()}</w:MessageID><w:To e:mustUnderstand="true">urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To><w:Action e:mustUnderstand="true">http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action></e:Header><e:Body><d:Probe><d:Types>dn:NetworkVideoTransmitter</d:Types></d:Probe></e:Body></e:Envelope>""";

    /// <summary>De la respuesta saca la IP (de XAddrs, o la de quien contesta) y el modelo (scope «hardware/…»).</summary>
    internal static (string Ip, string? Modelo)? LeerRespuesta(string xml, IPAddress remitente)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
        if (!doc.Descendants().Any(e => e.Name.LocalName == "ProbeMatch")) return null;

        var direcciones = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "XAddrs")?.Value ?? "";
        var ip = direcciones.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Uri.TryCreate(d, UriKind.Absolute, out var u) ? u.Host : null)
            .FirstOrDefault(h => h is not null && IPAddress.TryParse(h, out var a) && a.AddressFamily == AddressFamily.InterNetwork)
            ?? remitente.ToString();

        var ambitos = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Scopes")?.Value ?? "";
        var modelo = Ambito(ambitos, "hardware") ?? Ambito(ambitos, "name");
        return (ip, modelo);
    }

    private static string? Ambito(string ambitos, string clave)
    {
        var m = Regex.Match(ambitos, $@"onvif://www\.onvif\.org/{clave}/(\S+)", RegexOptions.IgnoreCase);
        return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : null;
    }

    private static IEnumerable<IPAddress> IpsLocales() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.SupportsMulticast)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Distinct();
}
