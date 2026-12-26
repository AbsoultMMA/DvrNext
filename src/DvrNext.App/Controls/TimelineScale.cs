using DvrNext.App.ViewModels;

namespace DvrNext.App.Controls;

/// <summary>Escolhe as horas escritas na linha do tempo conforme o período pesquisado e a largura disponível.</summary>
public static class TimelineScale
{
    private const double MinimumSpacing = 56;
    private static readonly int[] Steps = [10, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 14400, 21600, 43200];

    /// <summary>Segundos do dia, sempre em horas redondas, que cabem entre start e end sem encostar um no outro.</summary>
    public static IReadOnlyList<int> Marks(int start, int end, double width)
    {
        if (end <= start || width <= 0) return [];
        var step = Steps.FirstOrDefault(s => s * width / (end - start) >= MinimumSpacing, Steps[^1]);
        var marks = new List<int>();
        for (var second = (start + step - 1) / step * step; second <= end; second += step) marks.Add(second);
        return marks;
    }

    public static string Label(int second) => second % 60 == 0 ? $"{second / 3600:00}:{second / 60 % 60:00}" : Clock(second);
    public static string Clock(int second) => $"{second / 3600:00}:{second / 60 % 60:00}:{second % 60:00}";

    /// <summary>Hora de um ponto da linha e o que há gravado nele.</summary>
    public static string Describe(IReadOnlyList<TimelineSegment> segments, int start, int end, double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        var clock = Clock(start + (int)((end - start) * fraction));
        // Se dois trechos se cruzam, vale o desenhado por último, que é o que se vê.
        var kinds = segments.Where(s => s.Start <= fraction && s.End > fraction).Select(s => s.Kind).ToList();
        return kinds.Count == 0 ? clock + " · sem gravação" : kinds[^1] switch { 2 => clock + " · movimento", 1 => clock + " · alarme", _ => clock };
    }
}
