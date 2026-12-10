using System.Globalization;
using System.Numerics;

namespace VisorCamaras.Infrastructure.Tapo;

/// <summary>Un punto de la curva P-256 (o el infinito, el «cero» de la suma).</summary>
internal readonly record struct Punto(BigInteger X, BigInteger Y, bool Infinito = false)
{
    public static Punto Cero { get; } = new(0, 0, true);
}

/// <summary>
/// Cuentas con puntos de la curva NIST P-256, que .NET no ofrece sueltas (solo firma y ECDH ya hechos).
/// Coordenadas afines con BigInteger: lento comparado con una librería, pero el acceso a la cámara
/// solo necesita cinco multiplicaciones (unos milisegundos).
/// </summary>
internal static class P256
{
    public static readonly BigInteger P = Hex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    public static readonly BigInteger A = P - 3;
    public static readonly BigInteger B = Hex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
    public static readonly BigInteger N = Hex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
    public static readonly Punto G = new(
        Hex("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296"),
        Hex("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5"));

    public static BigInteger Hex(string hex) => BigInteger.Parse("0" + hex, NumberStyles.HexNumber);

    private static BigInteger Mod(BigInteger a) => ((a % P) + P) % P;

    private static BigInteger Inverso(BigInteger a) => BigInteger.ModPow(Mod(a), P - 2, P);

    public static bool EnLaCurva(Punto q) =>
        q.Infinito || Mod(q.Y * q.Y) == Mod(q.X * q.X * q.X + A * q.X + B);

    public static Punto Negar(Punto q) => q.Infinito ? q : new Punto(q.X, Mod(-q.Y));

    public static Punto Sumar(Punto a, Punto b)
    {
        if (a.Infinito) return b;
        if (b.Infinito) return a;
        BigInteger l;
        if (a.X == b.X)
        {
            if (Mod(a.Y + b.Y) == 0) return Punto.Cero;
            l = Mod((3 * a.X * a.X + A) * Inverso(2 * a.Y));
        }
        else
        {
            l = Mod((b.Y - a.Y) * Inverso(b.X - a.X));
        }
        var x = Mod(l * l - a.X - b.X);
        return new Punto(x, Mod(l * (a.X - x) - a.Y));
    }

    public static Punto Multiplicar(BigInteger k, Punto q)
    {
        k %= N;
        var r = Punto.Cero;
        var s = q;
        while (k > 0)
        {
            if (!k.IsEven) r = Sumar(r, s);
            s = Sumar(s, s);
            k >>= 1;
        }
        return r;
    }

    /// <summary>0x04 ‖ X ‖ Y (65 bytes).</summary>
    public static byte[] Codificar(Punto q)
    {
        if (q.Infinito) throw new InvalidOperationException("No se puede enviar el punto infinito.");
        return [0x04, .. Bytes32(q.X), .. Bytes32(q.Y)];
    }

    /// <summary>Lee un punto sin comprimir (65 bytes) o comprimido (33) y comprueba que esté en la curva.</summary>
    public static Punto Decodificar(ReadOnlySpan<byte> b)
    {
        Punto q;
        if (b.Length == 65 && b[0] == 0x04)
        {
            q = new Punto(Entero(b[1..33]), Entero(b[33..]));
        }
        else if (b.Length == 33 && b[0] is 0x02 or 0x03)
        {
            var x = Entero(b[1..]);
            var y = BigInteger.ModPow(Mod(x * x * x + A * x + B), (P + 1) / 4, P);
            if (y.IsEven != (b[0] == 0x02)) y = P - y;
            q = new Punto(x, y);
        }
        else
        {
            throw new FormatException("Punto de la curva con un formato desconocido.");
        }
        return EnLaCurva(q) ? q : throw new FormatException("El punto no está en la curva P-256.");
    }

    public static BigInteger Entero(ReadOnlySpan<byte> b) => new(b, isUnsigned: true, isBigEndian: true);

    /// <summary>Un número como 32 bytes big-endian (con ceros delante si hace falta).</summary>
    public static byte[] Bytes32(BigInteger n)
    {
        var b = n.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (b.Length > 32) throw new ArgumentOutOfRangeException(nameof(n));
        var r = new byte[32];
        b.CopyTo(r, 32 - b.Length);
        return r;
    }

    public static byte[] HexABytes(string hex) => Convert.FromHexString(hex);
}
