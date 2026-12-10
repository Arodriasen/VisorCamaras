using System.Net;
using System.Net.Sockets;
using VisorCamaras.Application;

namespace VisorCamaras.Infrastructure;

/// <summary>Intenta abrir una conexión al puerto RTSP de la cámara, sin pedir vídeo.</summary>
public sealed class ComprobadorTcp(TimeSpan? espera = null) : IComprobadorRed
{
    private readonly TimeSpan _espera = espera ?? TimeSpan.FromSeconds(3);

    public async Task<EstadoRed> ComprobarAsync(string host, int puerto, CancellationToken cancelar = default)
    {
        IPAddress[] direcciones;
        try
        {
            direcciones = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, cancelar);
        }
        catch (SocketException)
        {
            return EstadoRed.NoEncontrada;
        }
        if (direcciones.Length == 0) return EstadoRed.NoEncontrada;

        using var tiempo = CancellationTokenSource.CreateLinkedTokenSource(cancelar);
        tiempo.CancelAfter(_espera);
        try
        {
            using var cliente = new TcpClient(direcciones[0].AddressFamily);
            await cliente.ConnectAsync(direcciones[0], puerto, tiempo.Token);
            return EstadoRed.Responde;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !cancelar.IsCancellationRequested)
        {
            return EstadoRed.NoResponde;
        }
    }
}
