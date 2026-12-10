using System.Security.Cryptography;
using System.Text;

namespace VisorCamaras.Infrastructure.Tapo;

/// <summary>
/// SHA-256-crypt de Unix («$5$», Drepper 2007). Algunas Tapo (por ejemplo C200 de hardware 5) piden que la
/// credencial pase por aquí antes del SPAKE2+ («extra_crypt» de tipo «password_shadow», passwd_id 5).
/// Traducido de tapo_v4.py de freeKC/tapo-v4-protocol.
/// </summary>
internal static class Sha256Crypt
{
    private const string Alfabeto = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private static readonly (int, int, int)[] Orden =
        [(0, 10, 20), (21, 1, 11), (12, 22, 2), (3, 13, 23), (24, 4, 14), (15, 25, 5), (6, 16, 26), (27, 7, 17), (18, 28, 8), (9, 19, 29)];

    /// <summary><paramref name="prefijo"/> es lo que manda la cámara, p. ej. «$5$x1hYMevsEYq2APg+$».</summary>
    public static string Calcular(string clave, string prefijo)
    {
        var resto = prefijo.StartsWith("$5$", StringComparison.Ordinal) ? prefijo[3..] : prefijo;
        int rondas = 5000;
        var explicito = false;
        if (resto.StartsWith("rounds=", StringComparison.Ordinal))
        {
            var i = resto.IndexOf('$');
            if (i >= 0 && i + 1 < resto.Length)
            {
                rondas = (int)Math.Clamp(long.Parse(resto[7..i], System.Globalization.CultureInfo.InvariantCulture), 1000, 999_999_999);
                explicito = true;
                resto = resto[(i + 1)..];
            }
        }
        var fin = resto.IndexOf('$');
        var sal = resto[..Math.Min(fin > 0 ? fin : resto.Length, 16)];

        var k = Encoding.UTF8.GetBytes(clave);
        var s = Encoding.UTF8.GetBytes(sal);
        var b = SHA256.HashData([.. k, .. s, .. k]);

        using var a = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        a.AppendData(k);
        a.AppendData(s);
        a.AppendData(Repetir(b, k.Length));
        for (var n = k.Length; n > 0; n >>= 1) a.AppendData(n % 2 == 1 ? b : k);
        var ad = a.GetHashAndReset();

        var p = Repetir(SHA256.HashData(Repetir(k, k.Length * k.Length)), k.Length);
        var sb = Repetir(SHA256.HashData(Repetir(s, s.Length * (16 + ad[0]))), s.Length);

        var c = ad;
        for (var i = 0; i < rondas; i++)
        {
            a.AppendData(i % 2 == 1 ? p : c);
            if (i % 3 != 0) a.AppendData(sb);
            if (i % 7 != 0) a.AppendData(p);
            a.AppendData(i % 2 == 1 ? c : p);
            c = a.GetHashAndReset();
        }

        var texto = new StringBuilder();
        foreach (var (x, y, z) in Orden) Cripta64(texto, (c[x] << 16) | (c[y] << 8) | c[z], 4);
        Cripta64(texto, (c[31] << 8) | c[30], 3);
        return $"$5${(explicito ? $"rounds={rondas}$" : "")}{sal}${texto}";
    }

    /// <summary>Repite los bytes hasta tener <paramref name="largo"/> (como «(d * …)[:n]» en Python).</summary>
    private static byte[] Repetir(byte[] d, int largo)
    {
        var r = new byte[largo];
        for (var i = 0; i < largo && d.Length > 0; i++) r[i] = d[i % d.Length];
        return r;
    }

    private static void Cripta64(StringBuilder s, int valor, int n)
    {
        for (var i = 0; i < n; i++)
        {
            s.Append(Alfabeto[valor & 0x3F]);
            valor >>= 6;
        }
    }
}
