using VisorCamaras.Domain;

namespace VisorCamaras.Application;

/// <summary>Cómo se dejó la ventana la última vez.</summary>
public sealed record Ajustes
{
    public Guid? UltimaCamara { get; init; }
    public bool SiempreEncima { get; init; }
    public bool Silencio { get; init; } = true;
    public bool PanelVisible { get; init; } = true;
    /// <summary>Las flechas para mover la cámara, encima del vídeo.</summary>
    public bool MandoVisible { get; init; } = true;
    /// <summary>Contraseña de la cuenta TP-Link (para el modo privacidad). Se guarda cifrada.</summary>
    public string? ContrasenaTapo { get; init; }
    /// <summary>Ver todas las cámaras a la vez (con dos o más).</summary>
    public bool Mosaico { get; init; }
}

/// <summary>Todo lo que se guarda: las cámaras y los ajustes.</summary>
public sealed record Configuracion(IReadOnlyList<Camara> Camaras, Ajustes Ajustes)
{
    public static Configuracion Vacia { get; } = new([], new Ajustes());
}

/// <summary>Dónde se guarda la configuración (un archivo en AppData, con la contraseña cifrada).</summary>
public interface IAlmacenConfiguracion
{
    Configuracion Cargar();
    void Guardar(Configuracion configuracion);
}

public enum EstadoRed
{
    Responde,
    NoResponde,
    NoEncontrada,
}

/// <summary>Comprueba si la cámara contesta en la red (sin abrir el vídeo).</summary>
public interface IComprobadorRed
{
    Task<EstadoRed> ComprobarAsync(string host, int puerto, CancellationToken cancelar = default);
}

/// <summary>Un aparato de la red de casa que tiene abierto el puerto buscado.</summary>
public sealed record EquipoRed(string Ip, string? Mac);

/// <summary>Recorre la red de casa buscando aparatos (para encontrar la cámara si le cambia la IP).</summary>
public interface IExploradorRed
{
    /// <summary>Los aparatos de la red local con ese puerto abierto, con su MAC si se sabe.</summary>
    Task<IReadOnlyList<EquipoRed>> BuscarAsync(int puerto, CancellationToken cancelar = default);

    /// <summary>La MAC de una IP de la red local; null si no se sabe.</summary>
    Task<string?> MacDeAsync(string ip, CancellationToken cancelar = default);
}

/// <summary>Algo que ha ido mal al mover la cámara, explicado para el usuario.</summary>
public sealed class ErrorMovimiento(string mensaje, Exception? causa = null) : Exception(mensaje, causa);

/// <summary>Gira la cámara (ONVIF en las Tapo).</summary>
public interface IMotorCamara
{
    /// <summary>Empieza a girar hacia ese lado hasta que se llame a <see cref="PararAsync"/>.</summary>
    Task MoverAsync(Camara camara, Direccion direccion, CancellationToken cancelar = default);

    Task PararAsync(Camara camara, CancellationToken cancelar = default);
}

/// <summary>Algo que ha ido mal con el modo privacidad, explicado para el usuario.</summary>
public sealed class ErrorPrivacidad(string mensaje, bool contrasenaIncorrecta = false, Exception? causa = null) : Exception(mensaje, causa)
{
    /// <summary>La cámara no acepta la contraseña de la cuenta Tapo: hay que volver a pedirla.</summary>
    public bool ContrasenaIncorrecta { get; } = contrasenaIncorrecta;
}

/// <summary>
/// El modo privacidad de la cámara (la lente escondida, sin vídeo). Va por la conexión propia de Tapo,
/// con la contraseña de la cuenta TP-Link (la de la app del móvil), no con la cuenta de la cámara.
/// </summary>
public interface IPrivacidadCamara
{
    Task<bool> EstaPrivadaAsync(Camara camara, string contrasenaCuenta, CancellationToken cancelar = default);

    Task PonerPrivacidadAsync(Camara camara, string contrasenaCuenta, bool privada, CancellationToken cancelar = default);
}

/// <summary>Lo que la cámara dice de sí misma.</summary>
public sealed record DescripcionCamara(string? Modelo, bool? PuedeMover);

/// <summary>Pregunta a la cámara su modelo y si puede girar (ONVIF, con la cuenta de la cámara).</summary>
public interface IDescriptorCamara
{
    /// <summary>null en lo que no se haya podido saber (no contesta, no lo dice…).</summary>
    Task<DescripcionCamara> DescribirAsync(Camara camara, CancellationToken cancelar = default);
}

/// <summary>Una cámara encontrada en la red de casa.</summary>
public sealed record CamaraEncontrada(string Ip, string? Mac, string? Modelo);

/// <summary>Busca las cámaras de la red de casa (para añadirlas sin escribir la IP).</summary>
public interface IBuscadorCamaras
{
    Task<IReadOnlyList<CamaraEncontrada>> BuscarAsync(CancellationToken cancelar = default);
}
