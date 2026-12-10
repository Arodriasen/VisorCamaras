using System.Net;
using System.Net.Http;
using System.Text;
using System.Xml.Linq;
using VisorCamaras.Application;
using VisorCamaras.Domain;
using VisorCamaras.Infrastructure;

namespace VisorCamaras.Tests;

public sealed class LocalizarYMoverTests : IDisposable
{
    private const string MacCamara = "02:1A:2B:3C:4D:5E";
    private readonly string _carpeta = Path.Combine(Path.GetTempPath(), "VisorCamarasTests-" + Guid.NewGuid().ToString("N"));
    private string Archivo => Path.Combine(_carpeta, "config.json");

    public void Dispose()
    {
        if (Directory.Exists(_carpeta)) Directory.Delete(_carpeta, recursive: true);
    }

    // ——— MAC ———

    [Theory]
    [InlineData("02-1a-2b-3c-4d-5e", MacCamara)]
    [InlineData("02:1A:2B:3C:4D:5E", MacCamara)]
    [InlineData("021a2b3c4d5e", MacCamara)]
    [InlineData("00-00-00-00-00-00", null)]
    [InlineData("02-1a-2b", null)]
    [InlineData("zz-1a-2b-3c-4d-5e", null)]
    [InlineData("", null)]
    public void Normaliza_la_MAC(string mac, string? esperada) => Assert.Equal(esperada, Camara.NormalizarMac(mac));

    [Fact]
    public void La_MAC_y_la_IP_nueva_se_guardan()
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        var c = gestor.Anadir("Salón", "192.168.1.45", 554, "u", "p", Calidad.Alta);
        gestor.RecordarMac(c.Id, "02-1a-2b-3c-4d-5e");
        gestor.CambiarHost(c.Id, "192.168.1.77");

        var otro = new GestorCamaras(new AlmacenJson(Archivo));
        otro.Cargar();
        Assert.Equal(("192.168.1.77", MacCamara), (otro.Camaras[0].Host, otro.Camaras[0].Mac));
    }

    // ——— Buscar la cámara por la red ———

    private sealed class RedFalsa(params EquipoRed[] equipos) : IExploradorRed
    {
        public int Busquedas { get; private set; }

        public Task<IReadOnlyList<EquipoRed>> BuscarAsync(int puerto, CancellationToken cancelar = default)
        {
            Busquedas++;
            return Task.FromResult<IReadOnlyList<EquipoRed>>(equipos);
        }

        public Task<string?> MacDeAsync(string ip, CancellationToken cancelar = default) =>
            Task.FromResult(equipos.FirstOrDefault(e => e.Ip == ip)?.Mac);
    }

    private (GestorCamaras, Camara) Gestor(string? mac)
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        var c = gestor.Anadir("Salón", "192.168.1.45", 554, "u", "p", Calidad.Alta);
        if (mac is not null) gestor.RecordarMac(c.Id, mac);
        return (gestor, c);
    }

    [Fact]
    public async Task Encuentra_la_camara_por_su_MAC_aunque_haya_otras()
    {
        var (gestor, c) = Gestor(MacCamara);
        var red = new RedFalsa(new EquipoRed("192.168.1.20", "AA:BB:CC:00:11:22"), new EquipoRed("192.168.1.61", "02-1a-2b-3c-4d-5e"));
        Assert.Equal("192.168.1.61", await new LocalizadorCamaras(gestor, red).LocalizarAsync(c));
        Assert.Equal("192.168.1.61", c.Host);
    }

    [Fact]
    public async Task Sin_su_MAC_en_la_red_no_toca_nada()
    {
        var (gestor, c) = Gestor(MacCamara);
        var red = new RedFalsa(new EquipoRed("192.168.1.20", "AA:BB:CC:00:11:22"));
        Assert.Null(await new LocalizadorCamaras(gestor, red).LocalizarAsync(c));
        Assert.Equal("192.168.1.45", c.Host);
    }

    [Fact]
    public async Task Sin_MAC_conocida_solo_se_fia_si_hay_una_sola()
    {
        var (gestor, c) = Gestor(null);
        var dos = new RedFalsa(new EquipoRed("192.168.1.20", "AA:BB:CC:00:11:22"), new EquipoRed("192.168.1.61", MacCamara));
        Assert.Null(await new LocalizadorCamaras(gestor, dos).LocalizarAsync(c));

        var una = new RedFalsa(new EquipoRed("192.168.1.61", MacCamara));
        Assert.Equal("192.168.1.61", await new LocalizadorCamaras(gestor, una).LocalizarAsync(c));
        Assert.Equal(MacCamara, c.Mac);
    }

    [Fact]
    public async Task Aprende_la_MAC_de_la_IP_que_se_esta_viendo()
    {
        var (gestor, c) = Gestor(null);
        await new LocalizadorCamaras(gestor, new RedFalsa(new EquipoRed("192.168.1.45", "021a2b3c4d5e"))).AprenderMacAsync(c);
        Assert.Equal(MacCamara, c.Mac);
    }

    [Fact]
    public async Task Con_un_nombre_de_equipo_no_se_busca()
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        var c = gestor.Anadir("Salón", "camara.local", 554, "u", "p", Calidad.Alta);
        var red = new RedFalsa(new EquipoRed("192.168.1.61", MacCamara));
        Assert.Null(await new LocalizadorCamaras(gestor, red).LocalizarAsync(c));
        Assert.Equal(0, red.Busquedas);
    }

    [Fact]
    public void Recorre_la_red_entera_sin_la_de_red_ni_la_de_difusion()
    {
        var ips = ExploradorRed.Rango(IPAddress.Parse("192.168.1.20"), 24).Select(i => i.ToString()).ToList();
        Assert.Equal(254, ips.Count);
        Assert.Equal(("192.168.1.1", "192.168.1.254"), (ips[0], ips[^1]));
        // Una red enorme no se recorre entera: solo los 254 vecinos.
        Assert.Equal(254, ExploradorRed.Rango(IPAddress.Parse("10.4.3.2"), 8).Count());
    }

    // ——— Mover por ONVIF ———

    /// <summary>Una Tapo de mentira: apunta lo que le piden y contesta lo que se le diga.</summary>
    private sealed class CamaraFalsa(Func<string, (HttpStatusCode, string)> responder) : HttpMessageHandler
    {
        public List<string> Pedidos { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var cuerpo = await request.Content!.ReadAsStringAsync(cancellationToken);
            var accion = XDocument.Parse(cuerpo).Descendants().First(e => e.Name.LocalName == "Body").Elements().First().Name.LocalName;
            Pedidos.Add(accion);
            if (accion != "GetSystemDateAndTime")
                Assert.Contains("PasswordDigest", cuerpo);
            Assert.DoesNotContain("secreta", cuerpo);
            var (codigo, texto) = responder(accion);
            return new HttpResponseMessage(codigo) { Content = new StringContent(texto, Encoding.UTF8, "application/soap+xml") };
        }
    }

    private static string Sobre(string cuerpo) =>
        $"""<?xml version="1.0"?><s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:tt="http://www.onvif.org/ver10/schema" xmlns:trt="http://www.onvif.org/ver10/media/wsdl"><s:Body>{cuerpo}</s:Body></s:Envelope>""";

    private static readonly string Perfiles = Sobre("""<trt:GetProfilesResponse><trt:Profiles token="profile_1"><tt:Name>mainStream</tt:Name></trt:Profiles></trt:GetProfilesResponse>""");
    private static readonly string Fallo = Sobre("""<s:Fault><s:Code><s:Value>s:Receiver</s:Value></s:Code><s:Reason><s:Text>ActionNotSupported</s:Text></s:Reason></s:Fault>""");
    private static Camara Tapo() => Camara.Crear("Salón", "192.168.1.45", 554, "visor", "secreta");

    [Fact]
    public async Task Gira_continuo_y_para()
    {
        var falsa = new CamaraFalsa(a => a == "GetProfiles" ? (HttpStatusCode.OK, Perfiles) : (HttpStatusCode.OK, Sobre("")));
        using var motor = new MotorOnvif(falsa);
        await motor.MoverAsync(Tapo(), Direccion.Izquierda);
        await motor.PararAsync(Tapo());
        await motor.MoverAsync(Tapo(), Direccion.Arriba);
        // La hora y los perfiles se piden una sola vez.
        Assert.Equal(["GetSystemDateAndTime", "GetProfiles", "ContinuousMove", "Stop", "ContinuousMove"], falsa.Pedidos);
    }

    [Fact]
    public async Task Si_no_sabe_girar_continuo_se_mueve_a_pasos()
    {
        var falsa = new CamaraFalsa(a => a switch
        {
            "GetProfiles" => (HttpStatusCode.OK, Perfiles),
            "ContinuousMove" => (HttpStatusCode.InternalServerError, Fallo),
            _ => (HttpStatusCode.OK, Sobre("")),
        });
        using var motor = new MotorOnvif(falsa);
        await motor.MoverAsync(Tapo(), Direccion.Derecha);
        await motor.PararAsync(Tapo());
        await motor.MoverAsync(Tapo(), Direccion.Derecha);
        Assert.Equal(["GetSystemDateAndTime", "GetProfiles", "ContinuousMove", "RelativeMove", "RelativeMove"], falsa.Pedidos);
    }

    [Fact]
    public async Task Explica_si_la_contrasena_no_vale_o_si_esta_en_modo_privacidad()
    {
        using var sinPermiso = new MotorOnvif(new CamaraFalsa(a => a == "GetSystemDateAndTime" ? (HttpStatusCode.OK, Sobre("")) : (HttpStatusCode.Unauthorized, "")));
        var e = await Assert.ThrowsAsync<ErrorMovimiento>(() => sinPermiso.MoverAsync(Tapo(), Direccion.Abajo));
        Assert.Contains("contraseña", e.Message);

        using var privada = new MotorOnvif(new CamaraFalsa(a => a == "GetProfiles" ? (HttpStatusCode.OK, Perfiles) : a == "GetSystemDateAndTime" ? (HttpStatusCode.OK, Sobre("")) : (HttpStatusCode.InternalServerError, "")));
        e = await Assert.ThrowsAsync<ErrorMovimiento>(() => privada.MoverAsync(Tapo(), Direccion.Abajo));
        Assert.Contains("privacidad", e.Message);
    }

    [Fact]
    public void Lee_la_hora_de_la_camara()
    {
        var doc = XDocument.Parse(Sobre("""<tt:UTCDateTime><tt:Time><tt:Hour>7</tt:Hour><tt:Minute>29</tt:Minute><tt:Second>52</tt:Second></tt:Time><tt:Date><tt:Year>2026</tt:Year><tt:Month>12</tt:Month><tt:Day>10</tt:Day></tt:Date></tt:UTCDateTime>"""));
        Assert.Equal(new DateTime(2026, 12, 10, 7, 29, 52, DateTimeKind.Utc), MotorOnvif.LeerHoraUtc(doc));
    }
}
