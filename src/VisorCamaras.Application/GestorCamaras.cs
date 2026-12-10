using VisorCamaras.Domain;

namespace VisorCamaras.Application;

/// <summary>
/// Las cámaras y los ajustes de la ventana. Cada cambio se guarda al momento.
/// </summary>
public sealed class GestorCamaras(IAlmacenConfiguracion almacen)
{
    private readonly List<Camara> _camaras = [];

    public IReadOnlyList<Camara> Camaras => _camaras;
    public Ajustes Ajustes { get; private set; } = new();

    public void Cargar()
    {
        var c = almacen.Cargar();
        _camaras.Clear();
        _camaras.AddRange(c.Camaras);
        Ajustes = c.Ajustes;
    }

    public Camara? Buscar(Guid id) => _camaras.Find(c => c.Id == id);

    /// <summary>La que se estaba viendo la última vez, o la primera.</summary>
    public Camara? Inicial() => (Ajustes.UltimaCamara is { } id ? Buscar(id) : null) ?? _camaras.FirstOrDefault();

    public Camara Anadir(string nombre, string host, int puerto, string usuario, string contrasena, Calidad calidad)
    {
        var camara = Camara.Crear(nombre, host, puerto, usuario, contrasena, calidad);
        _camaras.Add(camara);
        Guardar();
        return camara;
    }

    public void Cambiar(Guid id, string nombre, string host, int puerto, string usuario, string contrasena, Calidad calidad)
    {
        var camara = Buscar(id) ?? throw new DatoNoValido("Esa cámara ya no existe.");
        camara.Cambiar(nombre, host, puerto, usuario, contrasena);
        camara.ElegirCalidad(calidad);
        Guardar();
    }

    public void ElegirCalidad(Guid id, Calidad calidad)
    {
        Buscar(id)?.ElegirCalidad(calidad);
        Guardar();
    }

    /// <summary>El router le ha dado otra IP a la cámara.</summary>
    public void CambiarHost(Guid id, string host)
    {
        Buscar(id)?.CambiarHost(host);
        Guardar();
    }

    /// <summary>Apunta el modelo y si gira (solo guarda si cambia algo).</summary>
    public void RecordarDescripcion(Guid id, string? modelo, bool? puedeMover)
    {
        if (Buscar(id)?.RecordarDescripcion(modelo, puedeMover) == true) Guardar();
    }

    /// <summary>Apunta la MAC de la cámara (solo guarda si es nueva).</summary>
    public void RecordarMac(Guid id, string mac)
    {
        if (Buscar(id)?.RecordarMac(mac) == true) Guardar();
    }

    public void Quitar(Guid id)
    {
        _camaras.RemoveAll(c => c.Id == id);
        if (Ajustes.UltimaCamara == id) Ajustes = Ajustes with { UltimaCamara = null };
        Guardar();
    }

    /// <summary>Sube (-1) o baja (+1) una cámara en la lista.</summary>
    public void Mover(Guid id, int paso)
    {
        var i = _camaras.FindIndex(c => c.Id == id);
        var j = i + paso;
        if (i < 0 || j < 0 || j >= _camaras.Count) return;
        (_camaras[i], _camaras[j]) = (_camaras[j], _camaras[i]);
        Guardar();
    }

    public void CambiarAjustes(Func<Ajustes, Ajustes> cambio)
    {
        var nuevos = cambio(Ajustes);
        if (nuevos == Ajustes) return;
        Ajustes = nuevos;
        Guardar();
    }

    private void Guardar() => almacen.Guardar(new Configuracion(_camaras.ToList(), Ajustes));
}
