using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using VisorCamaras.Application;
using VisorCamaras.Domain;
using VisorCamaras.Infrastructure.Tapo;

namespace VisorCamaras.Tests;

public class PrivacidadTapoTests
{
    [Fact]
    public void Las_cuentas_de_la_curva_coinciden_con_las_de_Windows()
    {
        for (var i = 0; i < 3; i++)
        {
            using var ec = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var p = ec.ExportParameters(includePrivateParameters: true);
            var q = P256.Multiplicar(P256.Entero(p.D), P256.G);
            Assert.Equal(P256.Entero(p.Q.X), q.X);
            Assert.Equal(P256.Entero(p.Q.Y), q.Y);
        }
    }

    [Fact]
    public void Los_puntos_M_y_N_estan_en_la_curva_y_se_codifican_bien()
    {
        Assert.True(P256.EnLaCurva(Spake2Plus.M));
        Assert.True(P256.EnLaCurva(Spake2Plus.N));
        Assert.Equal(Spake2Plus.M, P256.Decodificar(P256.Codificar(Spake2Plus.M)));
        Assert.Equal("02886E2F97ACE46E55BA9DD7242579F2993B64E16EF3DCAB95AFD497333D8FA12F", "02" + Convert.ToHexString(P256.Bytes32(Spake2Plus.M.X)));
    }

    [Fact]
    public void Cada_trozo_lleva_delante_su_largo_en_8_bytes_little_endian() =>
        Assert.Equal("0000000000000000" + "0200000000000000" + "ABCD", Convert.ToHexString(Spake2Plus.Prefijados([], [0xAB, 0xCD])));

    [Fact]
    public void La_credencial_es_el_MD5_en_minusculas() =>
        Assert.Equal("5f4dcc3b5aa765d61d8327deb882cf99", Spake2Plus.Credencial("password"));

    private static Camara Tapo() => Camara.Crear("Salón", "192.168.1.45", 554, "visor", "secreta");

    [Fact]
    public async Task Entra_con_SPAKE2_y_pone_y_quita_la_privacidad()
    {
        var falsa = new TapoFalsa("MiCuenta.123");
        using var cliente = new ClienteTapo(falsa);

        Assert.True(await cliente.EstaPrivadaAsync(Tapo(), "MiCuenta.123"));
        await cliente.PonerPrivacidadAsync(Tapo(), "MiCuenta.123", privada: false);
        Assert.False(falsa.Privada);
        Assert.False(await cliente.EstaPrivadaAsync(Tapo(), "MiCuenta.123"));
        // Una sola entrada para las tres órdenes, con el seq subiendo de uno en uno.
        Assert.Equal(1, falsa.Entradas);
        Assert.Equal([1000L, 1001L, 1002L], falsa.Seqs);
        Assert.DoesNotContain(falsa.Recibido, t => t.Contains("MiCuenta.123"));
    }

    [Fact]
    public async Task Con_otra_contrasena_dice_que_no_vale_y_cuantos_intentos_quedan()
    {
        using var cliente = new ClienteTapo(new TapoFalsa("MiCuenta.123"));
        var e = await Assert.ThrowsAsync<ErrorPrivacidad>(() => cliente.EstaPrivadaAsync(Tapo(), "otra"));
        Assert.True(e.ContrasenaIncorrecta);
        Assert.Contains("Quedan 4 intentos", e.Message);
    }

    [Fact]
    public async Task Si_la_camara_olvida_la_sesion_entra_otra_vez_una_sola()
    {
        var falsa = new TapoFalsa("MiCuenta.123");
        using var cliente = new ClienteTapo(falsa);
        await cliente.EstaPrivadaAsync(Tapo(), "MiCuenta.123");
        falsa.OlvidarSesion();
        Assert.True(await cliente.EstaPrivadaAsync(Tapo(), "MiCuenta.123"));
        Assert.Equal(2, falsa.Entradas);
    }

    /// <summary>
    /// Una Tapo de mentira con el lado de la cámara de SPAKE2+ (Y = y·G + w0·N, Z = y·(X − w0·M), V = y·w1·G)
    /// y el canal /ds con AES-CCM: si cliente y cámara no hacen exactamente las mismas cuentas, no se entienden.
    /// </summary>
    internal sealed class TapoFalsa(string contrasenaCuenta, JsonObject? extraCrypt = null, bool usaSha256 = false) : HttpMessageHandler
    {
        private const int Iteraciones = 1000;
        private readonly byte[] _sal = RandomNumberGenerator.GetBytes(16);
        private byte[] _azarCliente = [], _azarCamara = [];
        private BigInteger _y, _w0, _w1;
        private Punto _Y;
        private byte[]? _clave, _nonce;
        private string _stok = "";

        public bool Privada { get; private set; } = true;
        public int Entradas { get; private set; }
        public int Registros { get; private set; }
        public List<long> Seqs { get; } = [];
        public List<string> Recibido { get; } = [];

        public void OlvidarSesion() => _stok = "olvidada";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("true", request.Headers.GetValues("requestByApp").Single());
            var cuerpo = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var ruta = request.RequestUri!.AbsolutePath;
            if (ruta == "/")
            {
                var texto = Encoding.UTF8.GetString(cuerpo);
                Recibido.Add(texto);
                // La cámara de verdad no entiende los caracteres escapados (\u002B en vez de «+»): -40210.
                Assert.DoesNotContain("\\u", texto);
                var p = JsonNode.Parse(texto)!["params"]!;
                return p["sub_method"]!.GetValue<string>() switch
                {
                    "discover" => Json("""{"error_code":0,"result":{"mac":"021A2B3C4D5E","sub_method":"discover","tpap":{"pake":[2],"tls":1,"noc":1,"port":443}}}"""),
                    "pake_register" => Registro(p),
                    _ => Compartir(p),
                };
            }
            Assert.StartsWith("/stok=", ruta);
            if (ruta != $"/stok={_stok}/ds") return Json("""{"error_code":-40401}""");
            return Canal(cuerpo);
        }

        private HttpResponseMessage Registro(JsonNode p)
        {
            Assert.Equal("admin", p["username"]!.GetValue<string>());
            Registros++;
            _azarCliente = Convert.FromBase64String(p["user_random"]!.GetValue<string>());
            _azarCamara = RandomNumberGenerator.GetBytes(32);
            var resumen = usaSha256 ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contrasenaCuenta))) : Spake2Plus.Credencial(contrasenaCuenta);
            (_w0, _w1) = Spake2Plus.Derivar(ClienteTapo.ExtraCrypt(resumen, extraCrypt), _sal, Iteraciones);
            _y = Spake2Plus.Azar();
            _Y = P256.Sumar(P256.Multiplicar(_y, P256.G), P256.Multiplicar(_w0, Spake2Plus.N));
            return Json(new JsonObject
            {
                ["result"] = new JsonObject
                {
                    ["sub_method"] = "pake_register", ["cipher_suites"] = 1, ["iterations"] = Iteraciones, ["encryption"] = "aes_128_ccm",
                    ["dev_salt"] = Convert.ToBase64String(_sal), ["dev_random"] = Convert.ToBase64String(_azarCamara),
                    ["dev_share"] = Convert.ToBase64String(P256.Codificar(_Y)),
                    ["extra_crypt"] = extraCrypt?.DeepClone(),
                },
                ["error_code"] = 0,
            }.ToJsonString());
        }

        private HttpResponseMessage Compartir(JsonNode p)
        {
            var xb = Convert.FromBase64String(p["user_share"]!.GetValue<string>());
            var X = P256.Decodificar(xb);
            var z = P256.Multiplicar(_y, P256.Sumar(X, P256.Negar(P256.Multiplicar(_w0, Spake2Plus.M))));
            var v = P256.Multiplicar(_y, P256.Multiplicar(_w1, P256.G));
            var yb = P256.Codificar(_Y);
            var contexto = SHA256.HashData([.. "PAKE V1"u8, .. _azarCliente, .. _azarCamara]);
            var tt = Spake2Plus.Prefijados(contexto, [], [], P256.Codificar(Spake2Plus.M), P256.Codificar(Spake2Plus.N), xb, yb,
                P256.Codificar(z), P256.Codificar(v), P256.Bytes32(_w0));
            var k = Spake2Plus.Claves(tt, xb, yb);
            // Con otra contraseña, el cliente calcula otra confirmación.
            if (!k.ConfirmacionCliente.SequenceEqual(Convert.FromBase64String(p["user_confirm"]!.GetValue<string>())))
                return Json("""{"error_code":-40401,"error_info":{"failedAttempts":1,"remainAttempts":4,"lockedMinute":0}}""");

            Entradas++;
            (_clave, _nonce) = Spake2Plus.ClavesSesion(k.ClaveCompartida);
            _stok = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            return Json(new JsonObject
            {
                ["result"] = new JsonObject
                {
                    ["stok"] = _stok, ["start_seq"] = 1000, ["expired"] = 3600,
                    ["dev_confirm"] = Convert.ToBase64String(k.ConfirmacionEsperada),
                },
                ["error_code"] = 0,
            }.ToJsonString());
        }

        private HttpResponseMessage Canal(byte[] cuerpo)
        {
            var seq = BinaryPrimitives.ReadUInt32BigEndian(cuerpo);
            Seqs.Add(seq);
            var claro = new byte[cuerpo.Length - 20];
            using (var aes = new AesCcm(_clave!))
                aes.Decrypt(Nonce(seq), cuerpo.AsSpan(4, claro.Length), cuerpo.AsSpan(cuerpo.Length - 16), claro);
            var orden = JsonNode.Parse(claro)!;
            Assert.Equal("multipleRequest", orden["method"]!.GetValue<string>());
            var una = orden["params"]!["requests"]![0]!;
            JsonObject resultado = new();
            switch (una["method"]!.GetValue<string>())
            {
                case "getLensMaskConfig":
                    resultado = new JsonObject { ["lens_mask"] = new JsonObject { ["lens_mask_info"] = new JsonObject { ["enabled"] = Privada ? "on" : "off" } } };
                    break;
                case "setLensMaskConfig":
                    Privada = una["params"]!["lens_mask"]!["lens_mask_info"]!["enabled"]!.GetValue<string>() == "on";
                    break;
                default:
                    throw new InvalidOperationException();
            }
            var respuesta = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["result"] = new JsonObject { ["responses"] = new JsonArray(new JsonObject { ["method"] = una["method"]!.GetValue<string>(), ["result"] = resultado, ["error_code"] = 0 }) },
                ["error_code"] = 0,
            }.ToJsonString());

            var miSeq = seq + 7u;
            var salida = new byte[4 + respuesta.Length + 16];
            BinaryPrimitives.WriteUInt32BigEndian(salida, miSeq);
            using (var aes = new AesCcm(_clave!))
                aes.Encrypt(Nonce(miSeq), respuesta, salida.AsSpan(4, respuesta.Length), salida.AsSpan(4 + respuesta.Length, 16));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(salida) };
        }

        private byte[] Nonce(uint seq)
        {
            var n = new byte[12];
            _nonce!.AsSpan(0, 8).CopyTo(n);
            BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(8), seq);
            return n;
        }

        private static HttpResponseMessage Json(string texto) =>
            new(HttpStatusCode.OK) { Content = new StringContent(texto, Encoding.UTF8, "application/json") };
    }
}
