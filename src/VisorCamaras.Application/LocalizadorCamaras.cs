using VisorCamaras.Domain;

namespace VisorCamaras.Application;

/// <summary>
/// Si el router le da otra IP a la cámara, la encuentra en la red por su MAC y guarda la IP nueva.
/// La MAC se aprende sola cuando la cámara se ve bien.
/// </summary>
public sealed class LocalizadorCamaras(GestorCamaras gestor, IExploradorRed red)
{
    /// <summary>Apunta la MAC de la cámara (se llama cuando el vídeo ya se ve: así seguro que es ella).</summary>
    public async Task AprenderMacAsync(Camara camara, CancellationToken cancelar = default)
    {
        if (!camara.HostEsIpV4) return;
        var host = camara.Host;
        var mac = await red.MacDeAsync(host, cancelar);
        // Si mientras tanto ha cambiado la IP, esa MAC ya no sería la suya.
        if (mac is not null && camara.Host == host) gestor.RecordarMac(camara.Id, mac);
    }

    /// <summary>
    /// Busca la cámara por la red. Devuelve la IP nueva (ya guardada) o null si no está o sigue en la misma.
    /// Sin MAC conocida solo se fía si hay un único aparato con el puerto de vídeo abierto.
    /// </summary>
    public async Task<string?> LocalizarAsync(Camara camara, CancellationToken cancelar = default)
    {
        if (!camara.HostEsIpV4) return null;
        var equipos = await red.BuscarAsync(camara.Puerto, cancelar);

        EquipoRed? ella;
        if (camara.Mac is { } mac)
            ella = equipos.FirstOrDefault(e => Camara.NormalizarMac(e.Mac) == mac);
        else
            ella = equipos.Count == 1 ? equipos[0] : null;

        if (ella is null || ella.Ip == camara.Host) return null;
        gestor.CambiarHost(camara.Id, ella.Ip);
        if (ella.Mac is not null) gestor.RecordarMac(camara.Id, ella.Mac);
        return ella.Ip;
    }
}
