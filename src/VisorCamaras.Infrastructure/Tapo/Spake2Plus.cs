using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace VisorCamaras.Infrastructure.Tapo;

/// <summary>
/// El acceso SPAKE2+ (P-256, SHA-256, HKDF, HMAC) que usan las Tapo con firmware reciente. Ni la contraseña ni
/// su resumen viajan: cada lado demuestra que la conoce. Constantes y orden de los datos según la
/// especificación abierta de la comunidad (freeKC/tapo-v4-protocol, MIT) y pytapo (TPAP).
/// </summary>
internal static class Spake2Plus
{
    /// <summary>Puntos M y N de SPAKE2+ para P-256 (RFC 9383).</summary>
    public static readonly Punto M = P256.Decodificar(Convert.FromHexString("02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f"));
    public static readonly Punto N = P256.Decodificar(Convert.FromHexString("03d8bbd6c639c62937b04d997f38c3770719c629d7014d49a24b4f98baa1292b49"));

    private static readonly byte[] SinSal = new byte[32];

    /// <summary>w0 y w1 a partir de la credencial (PBKDF2-SHA256, 80 bytes).</summary>
    public static (BigInteger W0, BigInteger W1) Derivar(string credencial, byte[] sal, int iteraciones)
    {
        var dk = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(credencial), sal, iteraciones, HashAlgorithmName.SHA256, 80);
        return (P256.Entero(dk.AsSpan(0, 40)) % P256.N, P256.Entero(dk.AsSpan(40, 40)) % P256.N);
    }

    /// <summary>La credencial que usa la app Tapo: MD5 de la contraseña de la cuenta, en hexadecimal minúsculo.</summary>
    public static string Credencial(string contrasenaCuenta) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(contrasenaCuenta)));

    /// <summary>Número al azar en [1, n-1].</summary>
    public static BigInteger Azar() => P256.Entero(RandomNumberGenerator.GetBytes(32)) % (P256.N - 1) + 1;

    /// <summary>Lo que manda el cliente: X = x·G + w0·M.</summary>
    public static Punto Compartir(BigInteger x, BigInteger w0) =>
        P256.Sumar(P256.Multiplicar(x, P256.G), P256.Multiplicar(w0, M));

    public sealed record Resultado(byte[] ConfirmacionCliente, byte[] ConfirmacionEsperada, byte[] ClaveCompartida);

    /// <summary>Con la parte de la cámara (Y), calcula las confirmaciones y la clave compartida.</summary>
    public static Resultado Terminar(BigInteger x, BigInteger w0, BigInteger w1, Punto X, Punto Y, byte[] azarCliente, byte[] azarCamara)
    {
        var h = P256.Sumar(Y, P256.Negar(P256.Multiplicar(w0, N)));
        var z = P256.Multiplicar(x, h);
        var v = P256.Multiplicar(w1, h);
        var xb = P256.Codificar(X);
        var yb = P256.Codificar(Y);

        var contexto = SHA256.HashData([.. "PAKE V1"u8, .. azarCliente, .. azarCamara]);
        var tt = Prefijados(contexto, [], [], P256.Codificar(M), P256.Codificar(N), xb, yb, P256.Codificar(z), P256.Codificar(v), P256.Bytes32(w0));
        return Claves(tt, xb, yb);
    }

    /// <summary>Del transcript salen las claves de confirmación y la compartida.</summary>
    internal static Resultado Claves(byte[] tt, byte[] xb, byte[] yb)
    {
        var ke = SHA256.HashData(tt);
        var conf = Hkdf(ke, SinSal, "ConfirmationKeys", 64);
        var compartida = Hkdf(ke, SinSal, "SharedKey", 32);
        return new Resultado(
            HMACSHA256.HashData(conf[..32], yb),
            HMACSHA256.HashData(conf[32..], xb),
            compartida);
    }

    /// <summary>Clave AES-128 y base del nonce para el canal cifrado.</summary>
    public static (byte[] Clave, byte[] Nonce) ClavesSesion(byte[] compartida) =>
        (Hkdf(compartida, "tp-kdf-salt-aes128-key"u8.ToArray(), "tp-kdf-info-aes128-key", 32)[..16],
         Hkdf(compartida, "tp-kdf-salt-aes128-iv"u8.ToArray(), "tp-kdf-info-aes128-iv", 32)[..12]);

    public static byte[] Hkdf(byte[] ikm, byte[] sal, string info, int largo) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, largo, sal, Encoding.ASCII.GetBytes(info));

    /// <summary>Cada trozo precedido de su longitud en 8 bytes little-endian.</summary>
    public static byte[] Prefijados(params byte[][] trozos)
    {
        using var ms = new MemoryStream();
        Span<byte> largo = stackalloc byte[8];
        foreach (var t in trozos)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(largo, (ulong)t.Length);
            ms.Write(largo);
            ms.Write(t);
        }
        return ms.ToArray();
    }
}
