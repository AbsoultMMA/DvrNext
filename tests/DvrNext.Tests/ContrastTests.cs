using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace DvrNext.Tests;

/// <summary>Texto precisa de contraste 4,5 com o fundo e símbolo de 3, a recomendação da WCAG AA. As cores saem de App.axaml.</summary>
public sealed class ContrastTests
{
    // Fundo da janela, dos cartões e das linhas escolhidas; as cores transparentes são somadas na ordem.
    private static readonly string[][] Backgrounds =
    [
        ["DvrMicaBrush"], ["DvrMicaBrush", "DvrTrayBrush"], ["DvrDialogBrush"], ["DvrMicaBrush", "DvrTrayBrush", "DvrSurfaceBrush"],
        ["DvrMicaBrush", "DvrSidebarSelectedBrush"], ["DvrMicaBrush", "DvrTrayBrush", "DvrSurfaceBrush", "DvrRowSelectedBrush"], ["DvrMicaBrush", "DvrHoverBrush"],
    ];

    [Theory]
    [InlineData("App.axaml", "Light")]
    [InlineData("App.axaml", "Dark")]
    [InlineData("Themes/SparxieTheme.axaml", "Dark")]
    public void Texts_and_symbols_can_be_read(string source, string theme)
    {
        var colors = Colors(source, theme);
        var wrong = new List<string>();
        void Check(string front, double minimum, params string[] layers)
        {
            var back = colors[layers[0]];
            foreach (var layer in layers.Skip(1)) back = Over(colors[layer], back);
            var ratio = Ratio(Over(colors[front], back), back);
            if (ratio < minimum) wrong.Add($"{front} em {string.Join(" + ", layers)}: {ratio:0.00}, mínimo {minimum}");
        }
        foreach (var layers in Backgrounds)
        {
            Check("DvrTextBrush", 4.5, layers);
            Check("DvrTextSecondaryBrush", 4.5, layers);
            foreach (var symbol in new[] { "DvrAccentTextBrush", "DvrErrorBrush", "DvrBusyBrush", "DvrOffBrush" }) Check(symbol, 3, layers);
        }
        // O relógio das gravações é texto e fica num cartão.
        Check("DvrAccentTextBrush", 4.5, "DvrMicaBrush", "DvrTrayBrush", "DvrSurfaceBrush");
        foreach (var fill in new[] { "DvrAccentTextBrush", "DvrErrorBrush", "DvrBusyBrush" }) Check("DvrOnMarkBrush", 4.5, fill);
        Check("DvrOnErrorBrush", 4.5, "DvrErrorBrush");
        Check("DvrTileNumberBrush", 3, "DvrVideoBrush");
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    private static Dictionary<string, double[]> Colors(string source, string theme, [CallerFilePath] string file = "")
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var app = XDocument.Load(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "src", "DvrNext.App", source)));
        return app.Descendants().Where(e => e.Name.LocalName == "ResourceDictionary" && (string?)e.Attribute(x + "Key") == theme)
            .Elements().Where(e => e.Name.LocalName == "SolidColorBrush")
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => Parse((string)e.Attribute("Color")!));
    }

    /// <summary>Vermelho, verde, azul e opacidade, de 0 a 1.</summary>
    private static double[] Parse(string color)
    {
        var hex = color.TrimStart('#').PadLeft(8, 'F');
        double Part(int at) => int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        return [Part(2), Part(4), Part(6), Part(0)];
    }

    private static double[] Over(double[] front, double[] back) =>
        [.. Enumerable.Range(0, 3).Select(i => front[i] * front[3] + back[i] * (1 - front[3])), 1];

    private static double Ratio(double[] a, double[] b)
    {
        static double Light(double[] c)
        {
            static double Linear(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            return 0.2126 * Linear(c[0]) + 0.7152 * Linear(c[1]) + 0.0722 * Linear(c[2]);
        }
        var (first, second) = (Light(a), Light(b));
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }
}
