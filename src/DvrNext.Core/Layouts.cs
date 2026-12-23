namespace DvrNext.Core;

public readonly record struct TileRect(double X, double Y, double Width, double Height);

public static class Layouts
{
    public const int Capacity = 64;
    public const int CustomPreset = 18;
    public static readonly int[] Counts = [1, 4, 9, 16, 25, 36, 49, 64, 6, 8, 10, 12, 14, 4, 5, 6, 7, 8];

    public static int CustomCount(int columns, int rows) => Math.Clamp(columns, 1, 8) * Math.Clamp(rows, 1, 8);

    public static IReadOnlyList<TileRect> CustomRectangles(int columns, int rows)
    {
        columns = Math.Clamp(columns, 1, 8);
        rows = Math.Clamp(rows, 1, 8);
        var cells = new List<TileRect>(columns * rows);
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < columns; x++)
                cells.Add(new TileRect((double)x / columns, (double)y / rows, 1.0 / columns, 1.0 / rows));
        return cells;
    }

    public static string Kind(int preset) => preset switch { <= 7 => "grade", <= 12 => "destaque", _ => "faixa inferior" };
    public static string Label(int preset) => $"{Counts[Math.Clamp(preset, 0, Counts.Length - 1)]} câmeras · {Kind(preset)}";

    public static int Index(int? preset, int count)
    {
        if (preset is { } p && p >= 0 && p < Counts.Length && Counts[p] == count) return p;
        var index = Array.IndexOf(Counts, count);
        return index >= 0 ? index : 1;
    }

    public static IReadOnlyList<TileRect> Rectangles(int preset, int customColumns = 3, int customRows = 3)
    {
        if (preset == CustomPreset) return CustomRectangles(customColumns, customRows);
        var cells = new List<TileRect>();
        if (preset is >= 0 and <= 7)
        {
            double side = preset + 1;
            for (var y = 0; y <= preset; y++)
                for (var x = 0; x <= preset; x++)
                    cells.Add(new TileRect(x / side, y / side, 1.0 / side, 1.0 / side));
        }
        else if (preset is >= 8 and <= 12)
        {
            var side = preset - 5;
            var small = 1.0 / side;
            var big = 1.0 - small;
            cells.Add(new TileRect(0, 0, big, big));
            for (var row = 0; row < side - 1; row++) cells.Add(new TileRect(big, row * small, small, small));
            for (var col = 0; col < side; col++) cells.Add(new TileRect(col * small, big, small, small));
        }
        else if (preset is >= 13 and <= 17)
        {
            var columns = preset - 10;
            var small = 1.0 / columns;
            cells.Add(new TileRect(0, 0, 1, 1 - small));
            for (var col = 0; col < columns; col++) cells.Add(new TileRect(col * small, 1 - small, small, small));
        }
        else return Rectangles(1);
        return cells;
    }
}

public enum QualityMode { Sd, Hd, HdFull, Auto }

public static class QualityModes
{
    /// <summary>Índices persistidos: 1 = SD, 2 = HD (SIMNeo); 3 = HD+ (até 1080p); 4 = Auto; legado/0 = SD.</summary>
    public static QualityMode FromSavedIndex(int? index) => index switch
    {
        2 => QualityMode.Hd,
        3 => QualityMode.HdFull,
        4 => QualityMode.Auto,
        _ => QualityMode.Sd,
    };

    public static int SavedIndex(this QualityMode mode) => mode switch
    {
        QualityMode.Hd => 2,
        QualityMode.HdFull => 3,
        QualityMode.Auto => 4,
        _ => 1,
    };

    public static string Label(this QualityMode mode) => mode switch
    {
        QualityMode.Hd => "HD",
        QualityMode.HdFull => "HD+",
        QualityMode.Auto => "Auto",
        _ => "SD",
    };

    public static bool IsMainStream(this QualityMode mode) => mode is QualityMode.Hd or QualityMode.HdFull;

    public static (int Width, int Height) MaxDecodeSize(this QualityMode mode) => mode switch
    {
        QualityMode.Hd => (1280, 720),
        QualityMode.HdFull => (1920, 1080),
        _ => (960, 540),
    };

    /// <summary>Auto: 1 canal em HD+ (1080p), até 4 canais em HD (720p), acima disso SD (substream).</summary>
    public static QualityMode Resolve(this QualityMode mode, int visibleChannels) => mode != QualityMode.Auto
        ? mode
        : visibleChannels <= 1 ? QualityMode.HdFull : visibleChannels <= 4 ? QualityMode.Hd : QualityMode.Sd;
}

public sealed record Binding(long Device, ushort Channel, string Title);

public sealed class MosaicSlot
{
    public Binding? Binding { get; private set; }
    public long Generation { get; private set; }
    public QualityMode Mode { get; private set; } = QualityMode.Sd;
    public QualityMode? QualityOverride { get; private set; }
    public bool IsAssigned => Binding is not null;

    public void Assign(Binding binding, QualityMode mode, QualityMode? qualityOverride = null)
    {
        Binding = binding;
        QualityOverride = qualityOverride;
        Mode = qualityOverride ?? mode;
        Invalidate();
    }

    public void Clear() { Binding = null; QualityOverride = null; Invalidate(); }
    public void Invalidate() => Generation = unchecked(Generation + 1);

    public bool SetQuality(QualityMode mode)
    {
        var changed = Binding is not null && Mode != mode;
        Mode = mode;
        if (changed) Invalidate();
        return changed;
    }

    /// <summary>Atualiza a exceção da câmera sem descartar a herança global; invalida só se o modo efetivo mudar.</summary>
    public bool SetQualityOverride(QualityMode? qualityOverride, QualityMode globalMode)
    {
        var mode = qualityOverride ?? globalMode;
        var changed = Binding is not null && Mode != mode;
        QualityOverride = qualityOverride;
        Mode = mode;
        if (changed) Invalidate();
        return changed;
    }

    public bool Accepts(long generation) => Binding is not null && Generation == generation;
}

public static class Mosaic
{
    public static IReadOnlyList<Channel> FirstChannels(IEnumerable<Channel> channels, int layout) =>
        channels.OrderBy(c => c.Number).Take(Math.Clamp(layout, 1, Layouts.Capacity)).ToList();

    public static TimeSpan RetryDelay(uint failures) => TimeSpan.FromSeconds(Math.Clamp(Math.Pow(2, Math.Min(failures, 4u)), 2, 20));
}
