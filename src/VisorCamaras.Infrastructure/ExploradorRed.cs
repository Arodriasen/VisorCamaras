using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using VisorCamaras.Application;

namespace VisorCamaras.Infrastructure;

/// <summary>
/// Recorre la red de casa (las redes IPv4 de este PC con puerta de enlace, como 192.168.1.x) probando el
/// puerto en muchas IPs a la vez, y pregunta a Windows la MAC de las que contestan (ARP).
/// Una red /24 se recorre en unos 2-3 segundos.
/// </summary>
public sealed partial class ExploradorRed(TimeSpan? espera = null) : IExploradorRed
{
    /// <summary>Redes más grandes que esto (/22 = 1022 IPs) no se recorren enteras: solo los 254 vecinos.</summary>
    private const int PrefijoMinimo = 22;
    private const int AlaVez = 96;
    private readonly TimeSpan _espera = espera ?? TimeSpan.FromMilliseconds(600);

    public async Task<IReadOnlyList<EquipoRed>> BuscarAsync(int puerto, CancellationToken cancelar = default)
    {
        var ips = IpsDeLaRed();
        var abiertas = new List<IPAddress>();
        await Parallel.ForEachAsync(ips, new ParallelOptions { MaxDegreeOfParallelism = AlaVez, CancellationToken = cancelar }, async (ip, ct) =>
        {
            if (await PuertoAbiertoAsync(ip, puerto, ct))
                lock (abiertas) abiertas.Add(ip);
        });

        var equipos = new List<EquipoRed>();
        foreach (var ip in abiertas.OrderBy(i => i.GetAddressBytes()[3]))
            equipos.Add(new EquipoRed(ip.ToString(), await MacDeAsync(ip.ToString(), cancelar)));
        return equipos;
    }

    public Task<string?> MacDeAsync(string ip, CancellationToken cancelar = default) =>
        IPAddress.TryParse(ip, out var dir) && dir.AddressFamily == AddressFamily.InterNetwork
            ? Task.Run(() => Mac(dir), cancelar)
            : Task.FromResult<string?>(null);

    private async Task<bool> PuertoAbiertoAsync(IPAddress ip, int puerto, CancellationToken cancelar)
    {
        using var tiempo = CancellationTokenSource.CreateLinkedTokenSource(cancelar);
        tiempo.CancelAfter(_espera);
        try
        {
            using var cliente = new TcpClient(AddressFamily.InterNetwork);
            await cliente.ConnectAsync(ip, puerto, tiempo.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !cancelar.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Todas las IPs de las redes de casa de este PC (sin la suya, la de red ni la de difusión).</summary>
    internal static List<IPAddress> IpsDeLaRed()
    {
        var ips = new HashSet<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = nic.GetIPProperties();
            // Solo redes con router (las de máquinas virtuales o VPN sin salida no interesan).
            if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
            foreach (var u in props.UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork || !EsPrivada(u.Address)) continue;
                foreach (var ip in Rango(u.Address, u.PrefixLength)) ips.Add(ip);
                ips.Remove(u.Address);
            }
        }
        return [.. ips];
    }

    /// <summary>Las IPs de una red (192.168.1.20/24 → 192.168.1.1 … 192.168.1.254).</summary>
    internal static IEnumerable<IPAddress> Rango(IPAddress ip, int prefijo)
    {
        if (prefijo < PrefijoMinimo || prefijo > 30) prefijo = 24;
        var n = BitConverter.ToUInt32(ip.GetAddressBytes().Reverse().ToArray());
        var mascara = uint.MaxValue << (32 - prefijo);
        var red = n & mascara;
        var difusion = red | ~mascara;
        for (var i = red + 1; i < difusion; i++)
            yield return new IPAddress(BitConverter.GetBytes(i).Reverse().ToArray());
    }

    private static bool EsPrivada(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>Pregunta a Windows la MAC (ARP). Si no la tiene apuntada, la pide por la red.</summary>
    private static string? Mac(IPAddress ip)
    {
        var mac = new byte[6];
        var largo = (uint)mac.Length;
        var destino = BitConverter.ToUInt32(ip.GetAddressBytes());
        if (SendARP(destino, 0, mac, ref largo) != 0 || largo != 6) return null;
        return string.Join(':', mac.Select(b => b.ToString("X2")));
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int SendARP(uint destino, uint origen, [Out] byte[] mac, ref uint largo);
}
