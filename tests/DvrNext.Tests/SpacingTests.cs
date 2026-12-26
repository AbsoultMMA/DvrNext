using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DvrNext.Tests;

/// <summary>As medidas da interface saem de uma escala só. Número fora dela precisa de um nome em App.axaml.</summary>
public sealed partial class SpacingTests
{
    private static readonly double[] AppScale = [0, 4, 8, 12, 16, 24];
    private static readonly double[] PageScale = [0, 1, 2, 4, 8, 12, 16, 24, 32, 48];

    [Fact]
    public void Screens_use_only_the_shared_spacing_scale()
    {
        var files = Directory.GetFiles(Path.Combine(Root(), "src", "DvrNext.App", "Views"), "*.axaml");
        Assert.NotEmpty(files);
        var wrong = files.SelectMany(file => AppSpacing().Matches(File.ReadAllText(file))
            .Where(m => !m.Groups["value"].Value.Split(',', ' ').All(n => Fits(n, AppScale)))
            .Select(m => $"{Path.GetFileName(file)}: {m.Value}")).ToList();
        // Estilos comuns: 1 e 2 só para contornos e etiquetas miúdas.
        wrong.AddRange(AppSpacing().Matches(File.ReadAllText(Path.Combine(Root(), "src", "DvrNext.App", "App.axaml")))
            .Where(m => !m.Groups["value"].Value.Split(',', ' ').All(n => Fits(n, [1, 2, .. AppScale])))
            .Select(m => $"App.axaml: {m.Value}"));
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Fact]
    public void Server_page_uses_only_its_spacing_scale()
    {
        var css = File.ReadAllText(Path.Combine(Root(), "src", "DvrNext.Server", "wwwroot", "admin.css"));
        var rules = PageSpacing().Matches(css);
        Assert.NotEmpty(rules);
        var wrong = rules.Where(m => !m.Groups["value"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(n => n != "auto" && !n.EndsWith("vh", StringComparison.Ordinal))
            .All(n => Fits(n.Replace("px", ""), PageScale))).Select(m => m.Value).ToList();
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    // Negativo só leva o conteúdo até a margem que já existe, com a mesma medida.
    private static bool Fits(string text, double[] scale) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && scale.Contains(Math.Abs(value));

    private static string Root([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));

    [GeneratedRegex(@"(?:\b(?:Margin|Padding|\w*Spacing)=|Property=""(?:Margin|Padding|\w*Spacing)"" Value=)""(?<value>[^""{]+)""")]
    private static partial Regex AppSpacing();

    [GeneratedRegex(@"(?<![\w-])(?:margin|padding|gap)(?:-\w+)?:\s*(?<value>[^;}]+)")]
    private static partial Regex PageSpacing();
}
