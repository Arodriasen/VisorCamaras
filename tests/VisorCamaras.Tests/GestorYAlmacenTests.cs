using System.Net;
using System.Net.Sockets;
using VisorCamaras.App.ViewModels;
using VisorCamaras.Application;
using VisorCamaras.Domain;
using VisorCamaras.Infrastructure;

namespace VisorCamaras.Tests;

public sealed class GestorYAlmacenTests : IDisposable
{
    private readonly string _carpeta = Path.Combine(Path.GetTempPath(), "VisorCamarasTests-" + Guid.NewGuid().ToString("N"));
    private string Archivo => Path.Combine(_carpeta, "config.json");

    public void Dispose()
    {
        if (Directory.Exists(_carpeta)) Directory.Delete(_carpeta, recursive: true);
    }

    [Fact]
    public void Guarda_y_vuelve_a_leer_todo_con_la_contrasena_cifrada()
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        gestor.Cargar();
        var a = gestor.Anadir("Salón", "192.168.1.45", 554, "visor", "MuySecreta123", Calidad.Baja);
        gestor.Anadir("Jardín", "192.168.1.46", 554, "visor", "otra", Calidad.Alta);
        gestor.CambiarAjustes(x => x with { UltimaCamara = a.Id, SiempreEncima = true, Silencio = false });

        Assert.DoesNotContain("MuySecreta123", File.ReadAllText(Archivo));

        var otro = new GestorCamaras(new AlmacenJson(Archivo));
        otro.Cargar();
        Assert.Equal(["Salón", "Jardín"], otro.Camaras.Select(c => c.Nombre));
        var salon = otro.Camaras[0];
        Assert.Equal((a.Id, "MuySecreta123", Calidad.Baja), (salon.Id, salon.Contrasena, salon.Calidad));
        Assert.Equal(salon, otro.Inicial());
        Assert.True(otro.Ajustes.SiempreEncima);
        Assert.False(otro.Ajustes.Silencio);
    }

    [Fact]
    public void Sin_archivo_empieza_vacio_con_sonido_apagado()
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        gestor.Cargar();
        Assert.Empty(gestor.Camaras);
        Assert.Null(gestor.Inicial());
        Assert.True(gestor.Ajustes.Silencio);
        Assert.False(File.Exists(Archivo));
    }

    [Fact]
    public void Una_contrasena_que_no_se_puede_descifrar_no_impide_abrir_las_demas()
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        gestor.Cargar();
        gestor.Anadir("Buena", "192.168.1.45", 554, "u", "p", Calidad.Alta);
        gestor.Anadir("Mala", "192.168.1.46", 554, "u", "p", Calidad.Alta);
        // Como si viniera de otro PC: la segunda contraseña no se puede descifrar aquí.
        var json = File.ReadAllText(Archivo);
        var ultima = json.LastIndexOf("\"Contrasena\": \"", StringComparison.Ordinal);
        var desde = ultima + "\"Contrasena\": \"".Length;
        var hasta = json.IndexOf('"', desde);
        File.WriteAllText(Archivo, json[..desde] + "AAAA" + json[hasta..]);

        var otro = new GestorCamaras(new AlmacenJson(Archivo));
        otro.Cargar();
        Assert.Equal(["Buena"], otro.Camaras.Select(c => c.Nombre));
    }

    [Fact]
    public void Quitar_y_mover()
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        var a = gestor.Anadir("A", "192.168.1.1", 554, "u", "p", Calidad.Alta);
        var b = gestor.Anadir("B", "192.168.1.2", 554, "u", "p", Calidad.Alta);
        gestor.CambiarAjustes(x => x with { UltimaCamara = b.Id });
        gestor.Mover(b.Id, -1);
        Assert.Equal(["B", "A"], gestor.Camaras.Select(c => c.Nombre));
        gestor.Mover(b.Id, -1); // ya es la primera: no pasa nada
        gestor.Quitar(b.Id);
        Assert.Equal([a], gestor.Camaras);
        Assert.Null(gestor.Ajustes.UltimaCamara);
    }

    [Fact]
    public async Task Comprueba_si_algo_escucha_en_el_puerto()
    {
        var escucha = new TcpListener(IPAddress.Loopback, 0);
        escucha.Start();
        var puerto = ((IPEndPoint)escucha.LocalEndpoint).Port;
        var red = new ComprobadorTcp(TimeSpan.FromSeconds(2));
        Assert.Equal(EstadoRed.Responde, await red.ComprobarAsync("127.0.0.1", puerto));
        escucha.Stop();
        Assert.Equal(EstadoRed.NoResponde, await red.ComprobarAsync("127.0.0.1", puerto));
        Assert.Equal(EstadoRed.NoEncontrada, await red.ComprobarAsync("no-existe-esta-camara.invalid", 554));
    }

    [Fact]
    public void El_formulario_valida_con_las_reglas_de_la_camara()
    {
        var f = new EditorCamaraViewModel(new ComprobadorTcp(), null) { Host = "192.168.1.45", Usuario = "u", Contrasena = "p", Puerto = "abc" };
        Assert.False(f.Guardar());
        Assert.Contains("puerto", f.Error);
        f.Puerto = "554";
        f.Host = "192.168";
        Assert.False(f.Guardar());
        f.Host = "192.168.1.45";
        f.CalidadAlta = false;
        Assert.True(f.Guardar());
        Assert.Equal(new CamaraFormulario("Cámara", "192.168.1.45", 554, "u", "p", Calidad.Baja), f.Resultado);
    }

    [Fact]
    public void Recuerda_si_se_dejo_en_mosaico()
    {
        var gestor = new GestorCamaras(new AlmacenJson(Archivo));
        gestor.Cargar();
        Assert.False(gestor.Ajustes.Mosaico);
        gestor.CambiarAjustes(a => a with { Mosaico = true });

        var otro = new GestorCamaras(new AlmacenJson(Archivo));
        otro.Cargar();
        Assert.True(otro.Ajustes.Mosaico);
    }
}
