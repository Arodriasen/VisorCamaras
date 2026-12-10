using VisorCamaras.Domain;

namespace VisorCamaras.Tests;

public class CamaraTests
{
    private static Camara Nueva(string host = "192.168.1.45", int puerto = 554) =>
        Camara.Crear("Salón", host, puerto, "visor", "secreta");

    [Fact]
    public void La_direccion_de_cada_calidad_es_la_de_las_Tapo_y_no_lleva_la_contrasena()
    {
        var c = Nueva();
        Assert.Equal("rtsp://192.168.1.45:554/stream1", c.DireccionRtsp(Calidad.Alta).ToString());
        Assert.Equal("rtsp://192.168.1.45:554/stream2", c.DireccionRtsp(Calidad.Baja).ToString());
        Assert.DoesNotContain("secreta", c.DireccionRtsp().ToString());
    }

    [Fact]
    public void Una_IPv6_va_entre_corchetes() =>
        Assert.Equal("rtsp://[fe80::1]:554/stream1", Nueva("fe80::1").DireccionRtsp().ToString());

    [Theory]
    [InlineData("192.168.1.45", true)]
    [InlineData("camara-salon", true)]
    [InlineData("camara.local", true)]
    [InlineData("192.168.1", false)]
    [InlineData("300.1.1.1", false)]
    [InlineData("rtsp://192.168.1.45", false)]
    [InlineData("", false)]
    [InlineData("con espacios", false)]
    public void Reconoce_IPs_y_nombres_de_equipo(string host, bool valido) => Assert.Equal(valido, Camara.EsHostValido(host));

    [Fact]
    public void Quita_espacios_y_rechaza_datos_que_faltan()
    {
        var c = Camara.Crear("  Jardín ", " 192.168.1.50 ", 554, " yo ", "x");
        Assert.Equal(("Jardín", "192.168.1.50", "yo"), (c.Nombre, c.Host, c.Usuario));

        Assert.Throws<DatoNoValido>(() => Camara.Crear("", "192.168.1.45", 554, "u", "p"));
        Assert.Throws<DatoNoValido>(() => Camara.Crear("A", "192.168.1.45", 0, "u", "p"));
        Assert.Throws<DatoNoValido>(() => Camara.Crear("A", "192.168.1.45", 554, "", "p"));
        Assert.Throws<DatoNoValido>(() => Camara.Crear("A", "192.168.1.45", 554, "u", ""));
    }

    [Fact]
    public void Un_cambio_que_no_vale_no_deja_la_camara_a_medias()
    {
        var c = Nueva();
        Assert.Throws<DatoNoValido>(() => c.Cambiar("Otro", "mal host", 554, "u", "p"));
        Assert.Equal(("Salón", "192.168.1.45"), (c.Nombre, c.Host));
    }
}
