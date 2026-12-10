using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using VisorCamaras.Application;
using VisorCamaras.Domain;
using VisorCamaras.Infrastructure;
using VisorCamaras.Infrastructure.Tapo;

namespace VisorCamaras.Tests;

/// <summary>Lo que hace falta para otras Tapo: los accesos anterior y antiguo, extra_crypt, modelo y búsqueda.</summary>
public class TodasLasTapoTests
{
    private static Camara Tapo() => Camara.Crear("Salón", "192.168.1.45", 554, "visor", "secreta");

    // ——— SHA-256-crypt (vectores de Drepper, comprobados con OpenSSL) ———

    [Theory]
    [InlineData("Hello world!", "$5$saltstring", "$5$saltstring$5B8vYYiY.CVt1RlTTf8KbXBH3hsxY/GNooZaBBGWEc5")]
    // Con un prefijo como el que manda una Tapo (comprobado con «openssl passwd -5»).
    [InlineData("21232f297a57a5a743894a0e4a801fc3", "$5$x1hYMevsEYq2APg+$", "$5$x1hYMevsEYq2APg+$QqQ.uXguthzp3m.QIoi35OexSlvkO9ook2cNdOJmpO0")]
    [InlineData("Hello world!", "$5$rounds=10000$saltstringsaltstring", "$5$rounds=10000$saltstringsaltst$3xv.VbSHBb41AL9AvLeujZkZRBAwqFMz2.opqey6IcA")]
    [InlineData("This is just a test", "$5$rounds=5000$toolongsaltstring", "$5$rounds=5000$toolongsaltstrin$Un/5jzAHMgOGZ5.mWJpuVolil07guHPvOW8mGRcvxa5")]
    public void Sha256_crypt_da_lo_mismo_que_Unix(string clave, string prefijo, string esperado) =>
        Assert.Equal(esperado, Sha256Crypt.Calcular(clave, prefijo));

    [Fact]
    public void Extra_crypt_con_passwd_id_2_es_SHA1()
    {
        var extra = new JsonObject { ["type"] = "password_shadow", ["params"] = new JsonObject { ["passwd_id"] = 2 } };
        Assert.Equal("a94a8fe5ccb19ba61c4c0873d391e987982fbbd3", ClienteTapo.ExtraCrypt("test", extra));
        Assert.Equal("igual", ClienteTapo.ExtraCrypt("igual", null));
    }

    // ——— Acceso nuevo con extra_crypt (como algunas C200 de hardware 5) ———

    [Fact]
    public async Task Con_extra_crypt_prueba_MD5_y_luego_SHA256_y_lo_recuerda()
    {
        var extra = new JsonObject { ["type"] = "password_shadow", ["params"] = new JsonObject { ["passwd_id"] = 5, ["passwd_prefix"] = "$5$x1hYMevsEYq2APg+$" } };
        var falsa = new PrivacidadTapoTests.TapoFalsa("MiCuenta.123", extra, usaSha256: true);
        using var cliente = new ClienteTapo(falsa);

        Assert.True(await cliente.EstaPrivadaAsync(Tapo(), "MiCuenta.123"));
        Assert.Equal(2, falsa.Registros); // MD5 (no vale) y SHA-256
        await cliente.PonerPrivacidadAsync(Tapo(), "MiCuenta.123", privada: false);
        Assert.False(falsa.Privada);
    }

    // ——— Acceso anterior (encrypt_type 3) ———

    [Fact]
    public async Task Acceso_anterior_entra_cifra_con_CBC_y_firma_cada_orden()
    {
        var falsa = new TapoAnterior("MiCuenta.123");
        using var cliente = new ClienteTapo(falsa);

        Assert.True(await cliente.EstaPrivadaAsync(Tapo(), "MiCuenta.123"));
        await cliente.PonerPrivacidadAsync(Tapo(), "MiCuenta.123", privada: false);
        Assert.False(falsa.Privada);
        Assert.Equal([50L, 51L], falsa.Seqs);
        Assert.DoesNotContain(falsa.Recibido, t => t.Contains("MiCuenta.123"));
    }

    [Fact]
    public async Task Acceso_anterior_con_otra_contrasena_no_gasta_intentos()
    {
        var falsa = new TapoAnterior("MiCuenta.123");
        using var cliente = new ClienteTapo(falsa);
        var e = await Assert.ThrowsAsync<ErrorPrivacidad>(() => cliente.EstaPrivadaAsync(Tapo(), "otra"));
        Assert.True(e.ContrasenaIncorrecta);
        // Se ha dado cuenta con la confirmación de la cámara: nunca ha mandado el digest.
        Assert.DoesNotContain(falsa.Recibido, t => t.Contains("digest_passwd"));
    }

    [Fact]
    public async Task Acceso_antiguo_entra_con_MD5_y_manda_las_ordenes_sin_cifrar()
    {
        var falsa = new TapoAnterior("MiCuenta.123", antigua: true);
        using var cliente = new ClienteTapo(falsa);
        Assert.True(await cliente.EstaPrivadaAsync(Tapo(), "MiCuenta.123"));
        await cliente.PonerPrivacidadAsync(Tapo(), "MiCuenta.123", privada: false);
        Assert.False(falsa.Privada);
    }

    /// <summary>Una Tapo de firmware anterior (encrypt_type 3, AES-CBC) o antiguo (MD5 y JSON sin cifrar).</summary>
    private sealed class TapoAnterior(string contrasena, bool antigua = false) : HttpMessageHandler
    {
        private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        private string _cnonce = "", _resumen = "", _stok = "";
        private byte[] _lsk = [], _ivb = [];
        private long _seq = 50;

        public bool Privada { get; private set; } = true;
        public List<long> Seqs { get; } = [];
        public List<string> Recibido { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var texto = await request.Content!.ReadAsStringAsync(cancellationToken);
            Recibido.Add(texto);
            var p = JsonNode.Parse(texto)!["params"]!;
            if (request.RequestUri!.AbsolutePath == "/") return Entrar(p);

            Assert.Equal($"/stok={_stok}/ds", request.RequestUri.AbsolutePath);
            if (antigua) return Json(Responder(JsonNode.Parse(texto)!));

            var seq = long.Parse(request.Headers.GetValues("Seq").Single());
            Assert.Equal(_seq, seq);
            var etiqueta = Sha(Sha(_resumen + _cnonce) + texto + seq);
            Assert.Equal(etiqueta, request.Headers.GetValues("Tapo_tag").Single());
            Seqs.Add(seq);
            _seq++;

            using var aes = Aes.Create();
            aes.Key = _lsk;
            var orden = JsonNode.Parse(aes.DecryptCbc(Convert.FromBase64String(p["request"]!.GetValue<string>()), _ivb, PaddingMode.PKCS7))!;
            var respuesta = Encoding.UTF8.GetBytes(Responder(orden));
            return Json(new JsonObject { ["error_code"] = 0, ["result"] = new JsonObject { ["response"] = Convert.ToBase64String(aes.EncryptCbc(respuesta, _ivb, PaddingMode.PKCS7)) } }.ToJsonString());
        }

        private HttpResponseMessage Entrar(JsonNode p)
        {
            if (p["sub_method"]?.ToString() == "discover")
                return antigua ? Json("""{"error_code":-40106}""") : Json("""{"error_code":-40413,"result":{"data":{"code":-40413,"encrypt_type":["3"]}}}""");
            if (antigua)
            {
                if (p["encrypt_type"] is not null) return Json("""{"error_code":-40106}""");
                Assert.True(p["hashed"]!.GetValue<bool>());
                if (p["password"]!.ToString() != Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(contrasena))))
                    return Json("""{"error_code":-40401,"result":{"data":{"code":-40411,"sec_left":0}}}""");
                _stok = "viejo";
                return Json($$$"""{"error_code":0,"result":{"stok":"{{{_stok}}}","user_group":"root"}}""");
            }

            _cnonce = p["cnonce"]!.ToString();
            _resumen = Sha(contrasena);
            if (p["digest_passwd"] is null)
            {
                var confirma = Sha(_cnonce + _resumen + _nonce) + _nonce + _cnonce;
                return Json($$$$"""{"error_code":-40413,"result":{"data":{"code":-40413,"encrypt_type":["3"],"key":"x","nonce":"{{{{_nonce}}}}","device_confirm":"{{{{confirma}}}}"}}}""");
            }
            Assert.Equal(Sha(_resumen + _cnonce + _nonce) + _cnonce + _nonce, p["digest_passwd"]!.ToString());
            var hk = Sha(_cnonce + _resumen + _nonce);
            _lsk = SHA256.HashData(Encoding.UTF8.GetBytes("lsk" + _cnonce + _nonce + hk))[..16];
            _ivb = SHA256.HashData(Encoding.UTF8.GetBytes("ivb" + _cnonce + _nonce + hk))[..16];
            _stok = "anterior" + _nonce;
            return Json($$$"""{"error_code":0,"result":{"stok":"{{{_stok}}}","user_group":"root","start_seq":{{{_seq}}}}}""");
        }

        private string Responder(JsonNode orden)
        {
            var una = orden["params"]!["requests"]![0]!;
            var metodo = una["method"]!.ToString();
            JsonObject resultado = new();
            if (metodo == "getLensMaskConfig")
                resultado["lens_mask"] = new JsonObject { ["lens_mask_info"] = new JsonObject { ["enabled"] = Privada ? "on" : "off" } };
            else
                Privada = una["params"]!["lens_mask"]!["lens_mask_info"]!["enabled"]!.ToString() == "on";
            return new JsonObject
            {
                ["error_code"] = 0,
                ["result"] = new JsonObject { ["responses"] = new JsonArray(new JsonObject { ["method"] = metodo, ["result"] = resultado, ["error_code"] = 0 }) },
            }.ToJsonString();
        }

        private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

        private static HttpResponseMessage Json(string texto) =>
            new(HttpStatusCode.OK) { Content = new StringContent(texto, Encoding.UTF8, "application/json") };
    }

    // ——— Modelo y si gira ———

    [Fact]
    public void La_camara_recuerda_modelo_y_si_gira_y_se_guarda()
    {
        var ruta = Path.Combine(Path.GetTempPath(), $"visor-{Guid.NewGuid():N}.json");
        try
        {
            var gestor = new GestorCamaras(new Infrastructure.AlmacenJson(ruta));
            gestor.Cargar();
            var c = gestor.Anadir("Salón", "192.168.1.45", 554, "visor", "secreta", Calidad.Alta);
            gestor.RecordarDescripcion(c.Id, "C110", false);
            // Lo que no se sabe no borra lo que ya se sabía.
            gestor.RecordarDescripcion(c.Id, null, null);

            var otro = new GestorCamaras(new Infrastructure.AlmacenJson(ruta));
            otro.Cargar();
            var otra = otro.Camaras.Single();
            Assert.Equal("C110", otra.Modelo);
            Assert.False(otra.PuedeMover);
        }
        finally
        {
            File.Delete(ruta);
        }
    }

    // ——— Buscar cámaras (WS-Discovery) ———

    [Fact]
    public void Lee_la_respuesta_de_una_Tapo_a_la_busqueda()
    {
        const string respuesta = """
            <?xml version="1.0" encoding="UTF-8"?>
            <SOAP-ENV:Envelope xmlns:SOAP-ENV="http://www.w3.org/2003/05/soap-envelope" xmlns:wsdd="http://schemas.xmlsoap.org/ws/2005/04/discovery">
              <SOAP-ENV:Body><wsdd:ProbeMatches><wsdd:ProbeMatch>
                <wsdd:Scopes>onvif://www.onvif.org/name/C200 onvif://www.onvif.org/hardware/C200 onvif://www.onvif.org/Profile/Streaming onvif://www.onvif.org/location/Hong%20Kong</wsdd:Scopes>
                <wsdd:XAddrs>http://192.168.1.45:2020/onvif/device_service</wsdd:XAddrs>
              </wsdd:ProbeMatch></wsdd:ProbeMatches></SOAP-ENV:Body>
            </SOAP-ENV:Envelope>
            """;
        var r = BuscadorCamaras.LeerRespuesta(respuesta, IPAddress.Parse("192.168.1.99"));
        Assert.Equal(("192.168.1.45", "C200"), r!.Value);
        Assert.Null(BuscadorCamaras.LeerRespuesta("<a/>", IPAddress.Loopback));
        Assert.Null(BuscadorCamaras.LeerRespuesta("no es xml", IPAddress.Loopback));
    }

    [Fact]
    public async Task Busca_tambien_por_puertos_las_que_no_contestan()
    {
        var red = new RedFalsa(new()
        {
            [554] = [new("192.168.1.61", null), new("192.168.1.20", null)],
            [2020] = [new("192.168.1.61", null)], // la .20 tiene vídeo pero no ONVIF: no es una Tapo
        });
        var buscador = new BuscadorCamaras(red, espera: TimeSpan.Zero);
        var halladas = await buscador.BuscarAsync();
        var tapo = Assert.Single(halladas, h => h.Ip == "192.168.1.61");
        Assert.Equal("02:1A:2B:3C:4D:5E", tapo.Mac);
        Assert.DoesNotContain(halladas, h => h.Ip == "192.168.1.20");
    }

    private sealed class RedFalsa(Dictionary<int, List<EquipoRed>> abiertos) : IExploradorRed
    {
        public Task<IReadOnlyList<EquipoRed>> BuscarAsync(int puerto, CancellationToken cancelar = default) =>
            Task.FromResult<IReadOnlyList<EquipoRed>>(abiertos.GetValueOrDefault(puerto) ?? []);

        public Task<string?> MacDeAsync(string ip, CancellationToken cancelar = default) =>
            Task.FromResult<string?>(ip == "192.168.1.61" ? "02-1a-2b-3c-4d-5e" : null);
    }
}
