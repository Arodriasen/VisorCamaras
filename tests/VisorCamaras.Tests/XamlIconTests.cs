using System.Text.RegularExpressions;
using MaterialDesignThemes.Wpf;

namespace VisorCamaras.Tests;

/// <summary>
/// WPF no comprueba al compilar que un icono (Kind="...") exista: un nombre mal escrito solo revienta
/// al dibujar ese control. Este test revisa todos los XAML de la app contra la lista real de iconos
/// (igual que en BookLibrary).
/// </summary>
public class XamlIconTests
{
    private static readonly Regex KindAttribute = new("Kind=\"([A-Za-z0-9]+)\"");
    private static readonly Regex KindSetter = new("Property=\"Kind\" Value=\"([A-Za-z0-9]+)\"");

    private static string CarpetaApp()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VisorCamaras.sln")))
            dir = dir.Parent;
        return dir is null
            ? throw new DirectoryNotFoundException("No se encuentra VisorCamaras.sln")
            : Path.Combine(dir.FullName, "src", "VisorCamaras.App");
    }

    [Fact]
    public void Todos_los_iconos_de_los_XAML_existen()
    {
        var sep = Path.DirectorySeparatorChar;
        var xamls = Directory.GetFiles(CarpetaApp(), "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}obj{sep}"))
            .ToList();
        Assert.NotEmpty(xamls);

        var malos = new List<string>();
        foreach (var archivo in xamls)
        {
            var lineas = File.ReadAllLines(archivo);
            for (var i = 0; i < lineas.Length; i++)
            {
                foreach (Match m in KindAttribute.Matches(lineas[i]).Concat(KindSetter.Matches(lineas[i])))
                {
                    if (!Enum.TryParse<PackIconKind>(m.Groups[1].Value, out _))
                        malos.Add($"{Path.GetFileName(archivo)}:{i + 1} → {m.Groups[1].Value}");
                }
            }
        }
        Assert.True(malos.Count == 0, "Iconos que no existen en MaterialDesignThemes:\n" + string.Join("\n", malos));
    }
}
