using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisorCamaras.Application;
using VisorCamaras.Domain;

namespace VisorCamaras.Infrastructure.Tapo;

/// <summary>
/// La conexión propia de las Tapo (HTTPS al puerto 443 de la cámara), usuario «admin» y la contraseña de la cuenta
/// TP-Link. Solo se usa para el modo privacidad (getLensMaskConfig / setLensMaskConfig).
/// Según el firmware, la cámara usa uno de tres accesos, y se le pregunta cuál antes de entrar (como pytapo):
/// <list type="bullet">
/// <item><b>Nuevo</b> (TPAP): SPAKE2+ y órdenes con AES-128-CCM. A veces con «extra_crypt» (SHA-256-crypt o SHA-1).</item>
/// <item><b>Anterior</b> («encrypt_type 3»): resúmenes con nonces y órdenes en «securePassthrough» con AES-128-CBC.</item>
/// <item><b>Antiguo</b>: la contraseña resumida con MD5 y órdenes sin cifrar (dentro de HTTPS).</item>
/// </list>
/// Si la contraseña no vale, no se reintenta: la cámara bloquea el acceso tras varios fallos.
/// </summary>
public sealed class ClienteTapo : IPrivacidadCamara, IDisposable
{
    private const string Usuario = "admin";
    /// <summary>«admin» resumido con MD5, que es lo que manda la app (algunas cámaras solo aceptan esto).</summary>
    private const string UsuarioMd5 = "21232f297a57a5a743894a0e4a801fc3";

    /// <summary>
    /// JSON tal cual, sin escapar caracteres: por defecto .NET escribe el «+» del base64 como + y la cámara no lo
    /// entiende (contesta -40210, error de formato).
    /// </summary>
    private static readonly JsonSerializerOptions ComoLaApp = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Sesion> _sesiones = new();
    private readonly SemaphoreSlim _deUnaEnUna = new(1, 1);
    /// <summary>El acceso que usa cada cámara (por IP), para no preguntarlo cada vez.</summary>
    private readonly ConcurrentDictionary<string, Acceso> _accesos = new();
    /// <summary>En el acceso nuevo con «extra_crypt»: qué resumen de la contraseña ha valido (0 = MD5, 1 = SHA-256).</summary>
    private readonly ConcurrentDictionary<string, int> _resumenBueno = new();

    public enum Acceso { Nuevo, Anterior, Antiguo }

    private sealed class Sesion
    {
        public required Acceso Acceso { get; init; }
        public required string Stok { get; init; }
        public required DateTime Caduca { get; init; }
        public long Seq { get; set; }
        // Acceso nuevo (AES-CCM): clave y base del nonce. Acceso anterior (AES-CBC): clave (lsk) e IV (ivb).
        public byte[] Clave { get; init; } = [];
        public byte[] Nonce { get; init; } = [];
        public byte[] Iv { get; init; } = [];
        /// <summary>Acceso anterior: SHA256(resumen de la contraseña + cnonce), base de la etiqueta de cada orden.</summary>
        public string BaseEtiqueta { get; init; } = "";
    }

    public ClienteTapo(HttpMessageHandler? manejador = null)
    {
        _http = new HttpClient(manejador ?? new SocketsHttpHandler
        {
            // La cámara tiene un certificado hecho por ella misma (CN=TPRI-DEVICE): no hay forma de validarlo.
            // Solo se habla con la IP de la cámara en la red de casa.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    public async Task<bool> EstaPrivadaAsync(Camara camara, string contrasenaCuenta, CancellationToken cancelar = default)
    {
        var r = await LlamarAsync(camara, contrasenaCuenta, "getLensMaskConfig",
            new JsonObject { ["lens_mask"] = new JsonObject { ["name"] = new JsonArray("lens_mask_info") } }, cancelar);
        var activo = r?["lens_mask"]?["lens_mask_info"]?["enabled"]?.GetValue<string>();
        return activo switch
        {
            "on" => true,
            "off" => false,
            _ => throw new ErrorPrivacidad("La cámara no ha dicho si tiene puesto el modo privacidad."),
        };
    }

    public async Task PonerPrivacidadAsync(Camara camara, string contrasenaCuenta, bool privada, CancellationToken cancelar = default) =>
        await LlamarAsync(camara, contrasenaCuenta, "setLensMaskConfig",
            new JsonObject { ["lens_mask"] = new JsonObject { ["lens_mask_info"] = new JsonObject { ["enabled"] = privada ? "on" : "off" } } }, cancelar);

    // ——— Órdenes ———

    /// <summary>Manda una orden (dentro de «multipleRequest», como la app) y devuelve su «result».</summary>
    private async Task<JsonNode?> LlamarAsync(Camara camara, string contrasena, string metodo, JsonObject parametros, CancellationToken cancelar)
    {
        if (!camara.HostEsIpV4) throw new ErrorPrivacidad("Para el modo privacidad la cámara tiene que tener una IP (por ejemplo 192.168.1.45).");
        var orden = new JsonObject
        {
            ["method"] = "multipleRequest",
            ["params"] = new JsonObject { ["requests"] = new JsonArray(new JsonObject { ["method"] = metodo, ["params"] = parametros }) },
        }.ToJsonString(ComoLaApp);

        await _deUnaEnUna.WaitAsync(cancelar);
        try
        {
            var clave = Clave(camara, contrasena);
            var nueva = false;
            if (!_sesiones.TryGetValue(clave, out var sesion) || sesion.Caduca <= DateTime.UtcNow)
            {
                sesion = await EntrarAsync(camara.Host, contrasena, cancelar);
                _sesiones[clave] = sesion;
                nueva = true;
            }

            JsonNode respuesta;
            try
            {
                respuesta = await OrdenAsync(camara.Host, sesion, orden, cancelar);
            }
            catch (SesionCaducada) when (!nueva)
            {
                // La cámara ha olvidado la sesión: se entra otra vez, una sola.
                _sesiones.TryRemove(clave, out _);
                sesion = await EntrarAsync(camara.Host, contrasena, cancelar);
                _sesiones[clave] = sesion;
                respuesta = await OrdenAsync(camara.Host, sesion, orden, cancelar);
            }
            catch (SesionCaducada)
            {
                _sesiones.TryRemove(clave, out _);
                throw new ErrorPrivacidad("La cámara ha cortado la conexión. Prueba otra vez en un momento.");
            }

            var codigo = Codigo(respuesta);
            var una = respuesta["result"]?["responses"]?[0];
            var codigoUna = una is null ? 0 : Codigo(una);
            if (codigo != 0 || una is null || codigoUna != 0)
            {
                // Para el diagnóstico: ¿el canal funciona con una orden inofensiva?
                await ProbarCanalAsync(camara.Host, sesion, cancelar);
                throw new ErrorPrivacidad(
                    $"La contraseña es buena y la cámara deja entrar, pero no acepta «{metodo}» (código {(codigo != 0 ? codigo : codigoUna)}). Puede que este modelo no tenga modo privacidad.");
            }
            return una["result"];
        }
        finally
        {
            _deUnaEnUna.Release();
        }
    }

    private async Task ProbarCanalAsync(string host, Sesion sesion, CancellationToken cancelar)
    {
        try
        {
            var prueba = new JsonObject
            {
                ["method"] = "multipleRequest",
                ["params"] = new JsonObject
                {
                    ["requests"] = new JsonArray(
                        new JsonObject { ["method"] = "getDeviceInfo", ["params"] = new JsonObject { ["device_info"] = new JsonObject { ["name"] = new JsonArray("basic_info") } } },
                        new JsonObject { ["method"] = "getAppComponentList", ["params"] = new JsonObject { ["app_component"] = new JsonObject { ["name"] = "app_component_list" } } }),
                },
            }.ToJsonString(ComoLaApp);
            await OrdenAsync(host, sesion, prueba, cancelar);
        }
        catch (Exception e)
        {
            Anotar($"prueba del canal: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Diagnóstico: pasos y respuestas de la cámara (nunca contraseñas ni claves).</summary>
    public Action<string>? Registro { get; set; }

    private void Anotar(string texto)
    {
        try
        {
            Registro?.Invoke(texto.Length > 4000 ? texto[..4000] + "…" : texto);
        }
        catch
        {
            // El diagnóstico nunca debe romper nada.
        }
    }

    private static string Clave(Camara c, string contrasena) =>
        c.Host + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contrasena)));

    private static int Codigo(JsonNode n) => n["error_code"] is JsonValue v && v.TryGetValue<int>(out var c) ? c : 0;

    private sealed class SesionCaducada : Exception;

    private Task<JsonNode> OrdenAsync(string host, Sesion sesion, string orden, CancellationToken cancelar) => sesion.Acceso switch
    {
        Acceso.Nuevo => CanalCcmAsync(host, sesion, orden, cancelar),
        Acceso.Anterior => CanalCbcAsync(host, sesion, orden, cancelar),
        _ => CanalPlanoAsync(host, sesion, orden, cancelar),
    };

    /// <summary>Acceso nuevo: seq (4 bytes) ‖ texto cifrado con AES-CCM ‖ etiqueta (16).</summary>
    private async Task<JsonNode> CanalCcmAsync(string host, Sesion sesion, string orden, CancellationToken cancelar)
    {
        var seq = (uint)(sesion.Seq & 0xFFFFFFFF);
        sesion.Seq++;
        var claro = Encoding.UTF8.GetBytes(orden);
        var cuerpo = new byte[4 + claro.Length + 16];
        BinaryPrimitives.WriteUInt32BigEndian(cuerpo, seq);
        using (var aes = new AesCcm(sesion.Clave))
            aes.Encrypt(NonceDe(sesion, seq), claro, cuerpo.AsSpan(4, claro.Length), cuerpo.AsSpan(4 + claro.Length, 16));

        using var peticion = Peticion(host, $"/stok={sesion.Stok}/ds", new ByteArrayContent(cuerpo), "application/octet-stream");
        var bytes = await EnviarAsync(peticion, cancelar);
        Anotar($"/ds seq={seq} orden={orden} → {bytes.Length} bytes");

        // Si la cámara rechaza la orden contesta con JSON sin cifrar (p. ej. {"error_code":-40401}).
        if (LeerJson(bytes) is { } plano && plano["error_code"] is not null)
        {
            var codigo = Codigo(plano);
            Anotar($"/ds respuesta sin cifrar: {plano.ToJsonString()}");
            if (codigo is -40401 or -40421) throw new SesionCaducada();
            throw new ErrorPrivacidad($"La cámara ha rechazado la orden (código {codigo}).");
        }
        if (bytes.Length < 4 + 16) throw new ErrorPrivacidad("La cámara ha contestado algo incompleto.");

        var seqRespuesta = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var largo = bytes.Length - 20;
        var resultado = new byte[largo];
        try
        {
            using var aes = new AesCcm(sesion.Clave);
            aes.Decrypt(NonceDe(sesion, seqRespuesta), bytes.AsSpan(4, largo), bytes.AsSpan(4 + largo, 16), resultado);
        }
        catch (CryptographicException e)
        {
            throw new ErrorPrivacidad("No se ha podido leer la respuesta de la cámara.", causa: e);
        }
        var json = LeerJson(resultado) ?? throw new ErrorPrivacidad("La cámara ha contestado algo que no se entiende.");
        Anotar($"/ds respuesta: {json.ToJsonString()}");
        return json;
    }

    private static byte[] NonceDe(Sesion s, uint seq)
    {
        var n = new byte[12];
        s.Nonce.AsSpan(0, 8).CopyTo(n);
        BinaryPrimitives.WriteUInt32BigEndian(n.AsSpan(8), seq);
        return n;
    }

    /// <summary>
    /// Acceso anterior: la orden cifrada con AES-CBC dentro de «securePassthrough», con las cabeceras «Seq» y
    /// «Tapo_tag» = SHA256(base + cuerpo + seq). La respuesta llega cifrada igual en «result.response».
    /// </summary>
    private async Task<JsonNode> CanalCbcAsync(string host, Sesion sesion, string orden, CancellationToken cancelar)
    {
        string cifrada;
        using (var aes = Aes.Create())
        {
            aes.Key = sesion.Clave;
            cifrada = Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(orden), sesion.Iv, PaddingMode.PKCS7));
        }
        var sobre = new JsonObject { ["method"] = "securePassthrough", ["params"] = new JsonObject { ["request"] = cifrada } }.ToJsonString(ComoLaApp);
        var seq = sesion.Seq;
        sesion.Seq++;

        using var peticion = Peticion(host, $"/stok={sesion.Stok}/ds", new StringContent(sobre, Encoding.UTF8), "application/json");
        peticion.Headers.TryAddWithoutValidation("Seq", seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        peticion.Headers.TryAddWithoutValidation("Tapo_tag", EtiquetaAnterior(sesion.BaseEtiqueta, sobre, seq));
        var respuesta = LeerJson(await EnviarAsync(peticion, cancelar)) ?? throw new ErrorPrivacidad("La cámara ha contestado algo que no se entiende.");
        Anotar($"/ds (anterior) seq={seq} orden={orden} → error_code={Codigo(respuesta)}");

        if (respuesta["result"]?["response"] is JsonValue r && r.TryGetValue<string>(out var b64))
        {
            try
            {
                using var aes = Aes.Create();
                aes.Key = sesion.Clave;
                var claro = aes.DecryptCbc(Convert.FromBase64String(b64), sesion.Iv, PaddingMode.PKCS7);
                var json = LeerJson(claro) ?? throw new ErrorPrivacidad("La cámara ha contestado algo que no se entiende.");
                Anotar($"/ds respuesta: {json.ToJsonString()}");
                return json;
            }
            catch (Exception e) when (e is CryptographicException or FormatException)
            {
                // Clave que ya no vale: se entra otra vez.
                throw new SesionCaducada();
            }
        }
        if (Codigo(respuesta) is -40401 or -1) throw new SesionCaducada();
        return respuesta;
    }

    /// <summary>Acceso antiguo: la orden tal cual (va dentro de HTTPS).</summary>
    private async Task<JsonNode> CanalPlanoAsync(string host, Sesion sesion, string orden, CancellationToken cancelar)
    {
        using var peticion = Peticion(host, $"/stok={sesion.Stok}/ds", new StringContent(orden, Encoding.UTF8), "application/json");
        var respuesta = LeerJson(await EnviarAsync(peticion, cancelar)) ?? throw new ErrorPrivacidad("La cámara ha contestado algo que no se entiende.");
        Anotar($"/ds (antiguo) orden={orden} → {respuesta.ToJsonString()}");
        if (Codigo(respuesta) == -40401) throw new SesionCaducada();
        return respuesta;
    }

    // ——— Entrar ———

    private async Task<Sesion> EntrarAsync(string host, string contrasena, CancellationToken cancelar)
    {
        if (!_accesos.TryGetValue(host, out var acceso))
        {
            acceso = await AveriguarAccesoAsync(host, cancelar);
            _accesos[host] = acceso;
        }
        return acceso switch
        {
            Acceso.Nuevo => await EntrarNuevoAsync(host, contrasena, cancelar),
            Acceso.Anterior => await EntrarAnteriorAsync(host, contrasena, cancelar),
            _ => await EntrarAntiguoAsync(host, contrasena, cancelar),
        };
    }

    /// <summary>
    /// Pregunta a la cámara qué acceso usa, sin mandar la contraseña (no cuenta como intento fallido):
    /// «discover» dice si tiene el nuevo («tpap.pake» con 2) o el anterior (-40413 con encrypt_type «3»); si no lo
    /// dice, un intento del anterior sin contraseña: -40211 = solo el nuevo; -40413 = el anterior; otra cosa = el antiguo.
    /// </summary>
    internal async Task<Acceso> AveriguarAccesoAsync(string host, CancellationToken cancelar)
    {
        var descubre = await EntradaAsync(host, new JsonObject { ["sub_method"] = "discover" }, cancelar);
        if (descubre["result"]?["tpap"]?["pake"] is JsonArray pake && pake.Any(p => p is JsonValue v && v.TryGetValue<int>(out var n) && n == 2))
            return Acceso.Nuevo;
        if (OfreceAnterior(descubre)) return Acceso.Anterior;

        var prueba = await EntradaAsync(host, new JsonObject { ["encrypt_type"] = "3", ["username"] = Usuario, ["cnonce"] = Cnonce() }, cancelar);
        return Codigo(prueba) switch
        {
            -40211 => Acceso.Nuevo,
            -40413 when OfreceAnterior(prueba) => Acceso.Anterior,
            _ => Acceso.Antiguo,
        };
    }

    private static bool OfreceAnterior(JsonNode r) =>
        Codigo(r) == -40413 && r["result"]?["data"]?["encrypt_type"] is JsonNode tipos
        && (tipos is JsonArray a ? a.Any(t => t?.ToString() == "3") : tipos.ToString().Contains('3'));

    private static string Cnonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    // — Acceso nuevo (SPAKE2+) —

    private async Task<Sesion> EntrarNuevoAsync(string host, string contrasena, CancellationToken cancelar)
    {
        // Sin «extra_crypt» la credencial es el MD5 de la contraseña. Con él, la cámara puede esperar el MD5 o el
        // SHA-256 (como pytapo, se prueba MD5 y, si no vale, SHA-256; luego se recuerda cuál era).
        var primero = _resumenBueno.GetValueOrDefault(host, 0);
        try
        {
            return await IntentoNuevoAsync(host, contrasena, primero, cancelar);
        }
        catch (ErrorPrivacidad e) when (e.Data["extra_crypt"] is true && e.ContrasenaIncorrecta && primero == 0 && QuedanIntentos(e))
        {
            return await IntentoNuevoAsync(host, contrasena, 1, cancelar);
        }
    }

    private static bool QuedanIntentos(ErrorPrivacidad e) => e.Data["quedan"] is not int q || q > 1;

    private async Task<Sesion> IntentoNuevoAsync(string host, string contrasena, int resumen, CancellationToken cancelar)
    {
        var azarCliente = RandomNumberGenerator.GetBytes(32);
        JsonObject Registro(string usuario) => new()
        {
            ["sub_method"] = "pake_register",
            ["username"] = usuario,
            ["user_random"] = Convert.ToBase64String(azarCliente),
            ["cipher_suites"] = new JsonArray(1),
            ["passcode_type"] = "userpw",
        };

        var reg = await EntradaAsync(host, Registro(Usuario), cancelar);
        // Algunas cámaras solo conocen el usuario resumido (es lo que manda la app).
        if (Codigo(reg) == -40209) reg = await EntradaAsync(host, Registro(UsuarioMd5), cancelar);
        var r = reg["result"] as JsonObject;
        if (r is null) throw ErrorDeEntrada(reg, "pake_register");

        var conExtra = r["extra_crypt"] is JsonObject;
        var credencial = resumen == 0 ? Spake2Plus.Credencial(contrasena) : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contrasena)));
        credencial = ExtraCrypt(credencial, r["extra_crypt"] as JsonObject);

        var sal = Convert.FromBase64String(Texto(r, "dev_salt"));
        var azarCamara = Convert.FromBase64String(Texto(r, "dev_random"));
        var y = P256.Decodificar(Convert.FromBase64String(Texto(r, "dev_share")));
        var iteraciones = r["iterations"] is JsonValue it && it.TryGetValue<int>(out var n) && n > 0 ? n : 10000;

        var (w0, w1) = Spake2Plus.Derivar(credencial, sal, iteraciones);
        var x = Spake2Plus.Azar();
        var xp = Spake2Plus.Compartir(x, w0);
        var claves = Spake2Plus.Terminar(x, w0, w1, xp, y, azarCliente, azarCamara);

        var share = await EntradaAsync(host, new JsonObject
        {
            ["sub_method"] = "pake_share",
            ["user_share"] = Convert.ToBase64String(P256.Codificar(xp)),
            ["user_confirm"] = Convert.ToBase64String(claves.ConfirmacionCliente),
        }, cancelar);
        if (share["result"] is not JsonObject s)
        {
            var error = ErrorDeEntrada(share, "pake_share");
            error.Data["extra_crypt"] = conExtra;
            throw error;
        }

        var confirmacion = Convert.FromBase64String(Texto(s, "dev_confirm"));
        if (!CryptographicOperations.FixedTimeEquals(confirmacion, claves.ConfirmacionEsperada))
            throw new ErrorPrivacidad("La cámara no ha confirmado la contraseña de la cuenta Tapo.", contrasenaIncorrecta: true);
        if (conExtra) _resumenBueno[host] = resumen;

        var (clave, nonce) = Spake2Plus.ClavesSesion(claves.ClaveCompartida);
        var dura = s["expired"] is JsonValue e && e.TryGetValue<int>(out var seg) && seg > 0 ? seg : 3600;
        return new Sesion
        {
            Acceso = Acceso.Nuevo,
            Stok = Texto(s, "stok"),
            Clave = clave,
            Nonce = nonce,
            Seq = s["start_seq"]!.GetValue<long>(),
            Caduca = DateTime.UtcNow.AddSeconds(Math.Max(30, dura - 60)),
        };
    }

    /// <summary>«extra_crypt» de tipo «password_shadow»: passwd_id 5 = SHA-256-crypt con el prefijo que da la cámara; 2 = SHA-1.</summary>
    internal static string ExtraCrypt(string credencial, JsonObject? extra)
    {
        if (extra is null) return credencial;
        var tipo = (extra["type"]?.ToString() ?? "").ToLowerInvariant();
        var p = extra["params"];
        if (tipo == "password_shadow")
        {
            var id = p?["passwd_id"] is JsonValue v && (v.TryGetValue<int>(out var i) || int.TryParse(v.ToString(), out i)) ? i : 0;
            if (id == 5) return Sha256Crypt.Calcular(credencial, p?["passwd_prefix"]?.ToString() ?? "");
            if (id == 2) return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(credencial)));
        }
        throw new ErrorPrivacidad($"Esta cámara usa una variante del acceso de Tapo que la app aún no sabe hacer ({extra.ToJsonString()}).");
    }

    // — Acceso anterior (encrypt_type 3) —

    private async Task<Sesion> EntrarAnteriorAsync(string host, string contrasena, CancellationToken cancelar)
    {
        var cnonce = Cnonce();
        var primera = await EntradaAsync(host, new JsonObject { ["cnonce"] = cnonce, ["encrypt_type"] = "3", ["username"] = Usuario }, cancelar);
        var datos = primera["result"]?["data"];
        var nonce = datos?["nonce"]?.ToString();
        var confirmaCamara = datos?["device_confirm"]?.ToString();
        if (nonce is null || confirmaCamara is null) throw ErrorDeEntrada(primera, "login");

        // La cámara demuestra que conoce la contraseña; se comprueba aquí, así que una contraseña mala no gasta intentos.
        var resumen = ResumenQueConfirma(contrasena, cnonce, nonce, confirmaCamara)
            ?? throw new ErrorPrivacidad("La cámara no acepta la contraseña de la cuenta Tapo (la de la app del móvil).", contrasenaIncorrecta: true);

        var digest = HexMayus(SHA256.HashData(Encoding.UTF8.GetBytes(resumen + cnonce + nonce)));
        var segunda = await EntradaAsync(host, new JsonObject
        {
            ["cnonce"] = cnonce,
            ["encrypt_type"] = "3",
            ["digest_passwd"] = digest + cnonce + nonce,
            ["username"] = Usuario,
        }, cancelar);
        var r = segunda["result"];
        if (Codigo(segunda) != 0 || r?["stok"] is null || r["start_seq"] is null) throw ErrorDeEntrada(segunda, "login");
        if (r["user_group"]?.ToString() is { } grupo && grupo != "root")
            throw new ErrorPrivacidad("La cámara solo deja cambiar el modo privacidad con la cuenta principal de Tapo.");

        var (lsk, ivb) = ClavesAnterior(resumen, cnonce, nonce);
        return new Sesion
        {
            Acceso = Acceso.Anterior,
            Stok = r["stok"]!.ToString(),
            Seq = r["start_seq"]!.GetValue<long>(),
            Clave = lsk,
            Iv = ivb,
            BaseEtiqueta = HexMayus(SHA256.HashData(Encoding.UTF8.GetBytes(resumen + cnonce))),
            Caduca = DateTime.UtcNow.AddMinutes(30),
        };
    }

    private static string HexMayus(byte[] b) => Convert.ToHexString(b);

    private static string Md5Mayus(string s) => HexMayus(MD5.HashData(Encoding.UTF8.GetBytes(s)));

    private static string Sha256Mayus(string s) => HexMayus(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    /// <summary>device_confirm = SHA256(cnonce + resumen + nonce) + nonce + cnonce; el resumen es SHA-256 o MD5 de la contraseña.</summary>
    internal static string? ResumenQueConfirma(string contrasena, string cnonce, string nonce, string confirmaCamara)
    {
        foreach (var resumen in new[] { Sha256Mayus(contrasena), Md5Mayus(contrasena) })
            if (confirmaCamara == Sha256Mayus(cnonce + resumen + nonce) + nonce + cnonce) return resumen;
        return null;
    }

    internal static (byte[] Lsk, byte[] Ivb) ClavesAnterior(string resumen, string cnonce, string nonce)
    {
        var hk = Sha256Mayus(cnonce + resumen + nonce);
        byte[] Token(string tipo) => SHA256.HashData(Encoding.UTF8.GetBytes(tipo + cnonce + nonce + hk))[..16];
        return (Token("lsk"), Token("ivb"));
    }

    internal static string EtiquetaAnterior(string baseEtiqueta, string cuerpo, long seq) =>
        Sha256Mayus(baseEtiqueta + cuerpo + seq.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // — Acceso antiguo —

    private async Task<Sesion> EntrarAntiguoAsync(string host, string contrasena, CancellationToken cancelar)
    {
        var r = await EntradaAsync(host, new JsonObject { ["hashed"] = true, ["password"] = Md5Mayus(contrasena), ["username"] = Usuario }, cancelar);
        if (Codigo(r) != 0 || r["result"]?["stok"] is null) throw ErrorDeEntrada(r, "login");
        return new Sesion { Acceso = Acceso.Antiguo, Stok = r["result"]!["stok"]!.ToString(), Caduca = DateTime.UtcNow.AddMinutes(30) };
    }

    private static ErrorPrivacidad ErrorDeEntrada(JsonNode respuesta, string paso)
    {
        var codigo = Codigo(respuesta);
        var info = respuesta["error_info"];
        var datos = respuesta["result"]?["data"];
        var minutos = info?["lockedMinute"] is JsonValue lm && lm.TryGetValue<int>(out var m) ? m : 0;
        var segundos = datos?["sec_left"] is JsonValue sl && sl.TryGetValue<int>(out var sg) ? sg : 0;
        var quedan = info?["remainAttempts"] is JsonValue ra && ra.TryGetValue<int>(out var q) ? q : -1;
        if (segundos > 0) minutos = Math.Max(minutos, (segundos + 59) / 60);
        var error = codigo switch
        {
            -40404 or -40408 => new ErrorPrivacidad(
                $"La cámara ha bloqueado el acceso por demasiados intentos fallidos{(minutos > 0 ? $" ({minutos} min)" : "")}. Espera un rato antes de probar otra vez."),
            _ when segundos > 0 => new ErrorPrivacidad(
                $"La cámara ha bloqueado el acceso por demasiados intentos fallidos ({minutos} min). Espera un rato antes de probar otra vez."),
            -40401 or -40411 => new ErrorPrivacidad(
                "La cámara no acepta la contraseña de la cuenta Tapo (la de la app del móvil)." + (quedan >= 0 ? $" Quedan {quedan} intentos antes de que se bloquee." : ""),
                contrasenaIncorrecta: true),
            -40211 or -40413 => new ErrorPrivacidad("Esta cámara usa un acceso de Tapo distinto que la app no sabe hacer."),
            -40209 => new ErrorPrivacidad("La cámara no reconoce el usuario. En la app Tapo, mira si hay que activar «Compatibilidad con terceros» (Tapo Lab)."),
            _ when datos?["code"] is JsonValue dc && dc.TryGetValue<int>(out var c) && c == -40411 => new ErrorPrivacidad(
                "La cámara no acepta la contraseña de la cuenta Tapo (la de la app del móvil).", contrasenaIncorrecta: true),
            _ => new ErrorPrivacidad($"La cámara no deja entrar ({paso}, código {codigo})."),
        };
        if (quedan >= 0) error.Data["quedan"] = quedan;
        return error;
    }

    private static string Texto(JsonObject o, string campo) =>
        o[campo]?.GetValue<string>() ?? throw new ErrorPrivacidad($"Falta «{campo}» en la respuesta de la cámara.");

    private async Task<JsonNode> EntradaAsync(string host, JsonObject parametros, CancellationToken cancelar)
    {
        var json = new JsonObject { ["method"] = "login", ["params"] = parametros }.ToJsonString(ComoLaApp);
        using var peticion = Peticion(host, "/", new StringContent(json, Encoding.UTF8), "application/json");
        var bytes = await EnviarAsync(peticion, cancelar);
        var respuesta = LeerJson(bytes) ?? throw new ErrorPrivacidad("La cámara ha contestado algo que no se entiende al entrar.");
        // En el diagnóstico solo los nombres de los campos y los códigos, no los valores de las claves.
        var campos = respuesta["result"] is JsonObject r ? string.Join(",", r.Select(p => p.Key)) : "";
        var paso = parametros["sub_method"]?.ToString() ?? (parametros["digest_passwd"] is not null ? "digest" : parametros["hashed"] is not null ? "antiguo" : "encrypt_type 3");
        Anotar($"login {paso} usuario={parametros["username"]} → error_code={Codigo(respuesta)} campos=[{campos}] error_info={respuesta["error_info"]?.ToJsonString()} extra_crypt={respuesta["result"]?["extra_crypt"]?.ToJsonString()}");
        return respuesta;
    }

    // ——— HTTP ———

    private static HttpRequestMessage Peticion(string host, string ruta, HttpContent contenido, string tipo)
    {
        // El stok va tal cual en la ruta: la cámara no acepta que se codifique.
        var p = new HttpRequestMessage(HttpMethod.Post, new Uri($"https://{host}{ruta}", UriKind.Absolute)) { Content = contenido };
        p.Content.Headers.ContentType = new MediaTypeHeaderValue(tipo);
        p.Headers.TryAddWithoutValidation("requestByApp", "true");
        p.Headers.TryAddWithoutValidation("Referer", $"https://{host}:443");
        p.Headers.TryAddWithoutValidation("User-Agent", "Tapo CameraClient Android");
        p.Headers.TryAddWithoutValidation("Accept", tipo);
        return p;
    }

    private async Task<byte[]> EnviarAsync(HttpRequestMessage peticion, CancellationToken cancelar)
    {
        try
        {
            using var r = await _http.SendAsync(peticion, cancelar);
            return await r.Content.ReadAsByteArrayAsync(cancelar);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancelar.IsCancellationRequested)
        {
            throw new ErrorPrivacidad("La cámara no contesta (puerto 443). ¿Está encendida y en la misma red?", causa: e);
        }
    }

    private static JsonNode? LeerJson(byte[] bytes)
    {
        try
        {
            return JsonNode.Parse(bytes);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _deUnaEnUna.Dispose();
    }
}
