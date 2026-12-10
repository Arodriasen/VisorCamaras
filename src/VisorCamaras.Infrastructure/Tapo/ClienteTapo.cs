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
/// La conexión propia de las Tapo (HTTPS al puerto 443 de la cámara), con el acceso nuevo (SPAKE2+) y las
/// órdenes cifradas con AES-128-CCM. Usuario «admin» y la contraseña de la cuenta TP-Link. Solo se usa para el
/// modo privacidad (getLensMaskConfig / setLensMaskConfig).
/// Si la contraseña no vale, no se reintenta: la cámara bloquea el acceso tras varios fallos.
/// </summary>
public sealed class ClienteTapo : IPrivacidadCamara, IDisposable
{
    private const string Usuario = "admin";
    /// <summary>«admin» resumido con MD5, que es lo que manda la app (algunas cámaras solo aceptan esto).</summary>
    private const string UsuarioMd5 = "21232f297a57a5a743894a0e4a801fc3";

    /// <summary>
    /// JSON tal cual, sin escapar caracteres: por defecto .NET escribe el «+» del base64 como \u002B y la cámara no lo
    /// entiende (contesta -40210, error de formato).
    /// </summary>
    private static readonly JsonSerializerOptions ComoLaApp = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Sesion> _sesiones = new();
    private readonly SemaphoreSlim _deUnaEnUna = new(1, 1);

    private sealed class Sesion
    {
        public required string Stok { get; init; }
        public required byte[] Clave { get; init; }
        public required byte[] Nonce { get; init; }
        public required DateTime Caduca { get; init; }
        public long Seq { get; set; }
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
                respuesta = await CifradaAsync(camara.Host, sesion, orden, cancelar);
            }
            catch (SesionCaducada) when (!nueva)
            {
                // La cámara ha olvidado la sesión: se entra otra vez, una sola.
                _sesiones.TryRemove(clave, out _);
                sesion = await EntrarAsync(camara.Host, contrasena, cancelar);
                _sesiones[clave] = sesion;
                respuesta = await CifradaAsync(camara.Host, sesion, orden, cancelar);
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
                    $"La contraseña es buena y la cámara deja entrar, pero no acepta «{metodo}» (código {(codigo != 0 ? codigo : codigoUna)}).");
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
            await CifradaAsync(host, sesion, prueba, cancelar);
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

    /// <summary>Una orden por el canal cifrado: seq (4 bytes) ‖ texto cifrado ‖ etiqueta (16).</summary>
    private async Task<JsonNode> CifradaAsync(string host, Sesion sesion, string orden, CancellationToken cancelar)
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

    // ——— Entrar (SPAKE2+) ———

    private async Task<Sesion> EntrarAsync(string host, string contrasena, CancellationToken cancelar)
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
        if (r["extra_crypt"] is not null)
            throw new ErrorPrivacidad("Esta cámara usa una variante del acceso de Tapo que la app aún no sabe hacer.");

        var sal = Convert.FromBase64String(Texto(r, "dev_salt"));
        var azarCamara = Convert.FromBase64String(Texto(r, "dev_random"));
        var y = P256.Decodificar(Convert.FromBase64String(Texto(r, "dev_share")));
        var iteraciones = r["iterations"] is JsonValue it && it.TryGetValue<int>(out var n) && n > 0 ? n : 10000;

        var (w0, w1) = Spake2Plus.Derivar(Spake2Plus.Credencial(contrasena), sal, iteraciones);
        var x = Spake2Plus.Azar();
        var xp = Spake2Plus.Compartir(x, w0);
        var claves = Spake2Plus.Terminar(x, w0, w1, xp, y, azarCliente, azarCamara);

        var share = await EntradaAsync(host, new JsonObject
        {
            ["sub_method"] = "pake_share",
            ["user_share"] = Convert.ToBase64String(P256.Codificar(xp)),
            ["user_confirm"] = Convert.ToBase64String(claves.ConfirmacionCliente),
        }, cancelar);
        if (share["result"] is not JsonObject s) throw ErrorDeEntrada(share, "pake_share");

        var confirmacion = Convert.FromBase64String(Texto(s, "dev_confirm"));
        if (!CryptographicOperations.FixedTimeEquals(confirmacion, claves.ConfirmacionEsperada))
            throw new ErrorPrivacidad("La cámara no ha confirmado la contraseña de la cuenta Tapo.", contrasenaIncorrecta: true);

        var (clave, nonce) = Spake2Plus.ClavesSesion(claves.ClaveCompartida);
        var dura = s["expired"] is JsonValue e && e.TryGetValue<int>(out var seg) && seg > 0 ? seg : 3600;
        return new Sesion
        {
            Stok = Texto(s, "stok"),
            Clave = clave,
            Nonce = nonce,
            Seq = s["start_seq"]!.GetValue<long>(),
            Caduca = DateTime.UtcNow.AddSeconds(Math.Max(30, dura - 60)),
        };
    }

    private static ErrorPrivacidad ErrorDeEntrada(JsonNode respuesta, string paso)
    {
        var codigo = Codigo(respuesta);
        var info = respuesta["error_info"];
        var minutos = info?["lockedMinute"] is JsonValue lm && lm.TryGetValue<int>(out var m) ? m : 0;
        var quedan = info?["remainAttempts"] is JsonValue ra && ra.TryGetValue<int>(out var q) ? q : -1;
        return codigo switch
        {
            -40404 or -40408 => new ErrorPrivacidad(
                $"La cámara ha bloqueado el acceso por demasiados intentos fallidos{(minutos > 0 ? $" ({minutos} min)" : "")}. Espera un rato antes de probar otra vez."),
            -40401 => new ErrorPrivacidad(
                "La cámara no acepta la contraseña de la cuenta Tapo (la de la app del móvil)." + (quedan >= 0 ? $" Quedan {quedan} intentos antes de que se bloquee." : ""),
                contrasenaIncorrecta: true),
            -40211 or -40413 => new ErrorPrivacidad("Esta cámara usa un acceso de Tapo distinto que la app no sabe hacer."),
            -40209 => new ErrorPrivacidad("La cámara no reconoce el usuario. En la app Tapo, mira si hay que activar «Compatibilidad con terceros» (Tapo Lab)."),
            _ => new ErrorPrivacidad($"La cámara no deja entrar ({paso}, código {codigo})."),
        };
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
        Anotar($"login {parametros["sub_method"]} usuario={parametros["username"]} → error_code={Codigo(respuesta)} campos=[{campos}] error_info={respuesta["error_info"]?.ToJsonString()} extra_crypt={respuesta["result"]?["extra_crypt"]?.ToJsonString()}");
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
