using System.Globalization;
using DvrNext.Core;

namespace DvrNext.Media.Recording;

/// <summary>Um trecho que falta na gravação local e existe no DVR, já com os dois horários: o local e o do DVR.</summary>
public sealed record GapPiece(long Device, ushort Channel, string DeviceName, string ChannelName, bool Hd, DateTime From, DateTime To, DateTime DvrFrom, DateTime DvrTo)
{
    public RecordingFolderInfo Folder => new(Device, Channel, DeviceName, ChannelName);
    public string DayFolder => From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string FileName => From.ToString("HH-mm-ss", CultureInfo.InvariantCulture) + ".mp4";
    public string PathIn(string root) => Path.Combine(RecordingLibrary.CameraFolder(root, Folder), DayFolder, FileName);
}

/// <summary>
/// Descobre os períodos em que a câmera deveria estar gravando neste computador, não tem arquivo local e o DVR tem gravação.
/// Só planeja: quem copia é o <see cref="RecordingBackfiller"/>.
/// </summary>
public static class RecordingGapFiller
{
    /// <summary>Falhas menores que isso são ruído de reinício, não um período que valha copiar.</summary>
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MinimumPiece = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(24);

    /// <summary>Dias a completar: o pedido em <see cref="RecordingSettings.BackfillDays"/>, limitado pela retenção quando houver.</summary>
    public static int Days(RecordingSettings settings)
    {
        var days = Math.Clamp(settings.BackfillDays, 0, 365);
        if (settings.RetentionDays > 0) days = Math.Min(days, settings.RetentionDays);
        return days;
    }

    /// <summary>
    /// Planeja os trechos do canal. <paramref name="dvrRecords"/> está no relógio do DVR e <paramref name="clockOffset"/>
    /// é DVR menos computador. Cada trecho sai em pedaços de até <see cref="RecordingSettings.SegmentMinutes"/>,
    /// para a linha do tempo e a limpeza tratarem como qualquer gravação local.
    /// </summary>
    public static List<GapPiece> Plan(RecordingSettings settings, Device device, RecordingCamera camera, IReadOnlyList<RecordingFile> files, IReadOnlyList<DvrNext.Core.Recording> dvrRecords, TimeSpan clockOffset, DateTime now)
    {
        if (camera.Mode == RecordingMode.Off || !Window(settings, now, out var start, out var end)) return [];
        var offset = TimeSpan.FromSeconds(Math.Round(clockOffset.TotalSeconds));
        var expected = Expected(camera, start, end);
        if (expected.Count == 0) return [];
        var segment = TimeSpan.FromMinutes(settings.SegmentMinutes);
        var coverage = Coverage(device, camera, files, segment);
        var gaps = Subtract(expected, coverage);
        if (gaps.Count == 0) return [];
        var records = MergeDvr(dvrRecords, offset);
        if (records.Count == 0) return [];
        var channelName = device.Config.Channels.FirstOrDefault(c => c.Number == camera.Channel)?.Name ?? $"Canal {camera.Channel + 1}";
        var result = new List<GapPiece>();
        foreach (var gap in gaps)
        {
            if (gap.To - gap.From < MinimumGap) continue;
            foreach (var record in records)
            {
                var from = gap.From > record.From ? gap.From : record.From;
                var to = gap.To < record.To ? gap.To : record.To;
                for (var cursor = from; cursor < to;)
                {
                    var next = cursor + segment < to ? cursor + segment : to;
                    if (next - cursor >= MinimumPiece)
                    {
                        var dvrFrom = cursor + offset;
                        result.Add(new GapPiece(device.Id, camera.Channel, device.Config.Name, channelName, camera.Hd, cursor, next, dvrFrom, dvrFrom + (next - cursor)));
                    }
                    cursor = next;
                }
            }
        }
        return [.. result.OrderBy(p => p.From)];
    }

    /// <summary>Há algum período esperado sem gravação local (sem olhar o DVR)? Serve para não consultar o DVR à toa.</summary>
    public static bool HasMissing(RecordingSettings settings, Device device, RecordingCamera camera, IReadOnlyList<RecordingFile> files, DateTime now)
    {
        if (camera.Mode == RecordingMode.Off || !Window(settings, now, out var start, out var end)) return false;
        var expected = Expected(camera, start, end);
        if (expected.Count == 0) return false;
        var coverage = Coverage(device, camera, files, TimeSpan.FromMinutes(settings.SegmentMinutes));
        return Subtract(expected, coverage).Any(g => g.To - g.From >= MinimumGap);
    }

    private static bool Window(RecordingSettings settings, DateTime now, out DateTime start, out DateTime end)
    {
        var days = Days(settings);
        end = FloorSecond(now - RecordingService.ProtectRecent(settings));
        start = FloorSecond(now - TimeSpan.FromDays(Math.Max(0, days)));
        return days > 0 && end - start >= MinimumGap;
    }

    private static List<(DateTime From, DateTime To)> Coverage(Device device, RecordingCamera camera, IReadOnlyList<RecordingFile> files, TimeSpan segment)
    {
        var cameraFiles = files.Where(f => f.Device == device.Id && f.Channel == camera.Channel).OrderBy(f => f.Start).ToList();
        return Merge(RecordingLibrary.Spans(cameraFiles, segment).Select(s => (From: FloorSecond(s.File.Start), To: CeilSecond(s.End))));
    }

    private static List<(DateTime From, DateTime To)> Expected(RecordingCamera camera, DateTime start, DateTime end)
    {
        if (camera.Mode == RecordingMode.Continuous) return [(start, end)];
        var result = new List<(DateTime, DateTime)>();
        DateTime? open = null;
        var minute = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0);
        for (var t = minute; t < end; t = t.AddMinutes(1))
        {
            var on = camera.ShouldRecord(t);
            if (on && open is null) open = t < start ? start : t;
            else if (!on && open is not null) { result.Add((open.Value, t)); open = null; }
        }
        if (open is not null) result.Add((open.Value, end));
        return result;
    }

    private static List<(DateTime From, DateTime To)> MergeDvr(IReadOnlyList<DvrNext.Core.Recording> records, TimeSpan offset)
    {
        var result = new List<(DateTime From, DateTime To)>();
        foreach (var record in records)
        {
            try
            {
                var from = CeilSecond(DateTime.ParseExact(record.Start.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) - offset);
                var to = FloorSecond(DateTime.ParseExact(record.End.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) - offset);
                if (to > from) result.Add((from, to));
            }
            catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException) { }
        }
        return Merge(result);
    }

    private static List<(DateTime From, DateTime To)> Merge(IEnumerable<(DateTime From, DateTime To)> intervals)
    {
        var result = new List<(DateTime From, DateTime To)>();
        foreach (var item in intervals.Where(i => i.To > i.From).OrderBy(i => i.From))
        {
            if (result.Count > 0 && item.From <= result[^1].To)
            {
                if (item.To > result[^1].To) result[^1] = (result[^1].From, item.To);
            }
            else result.Add(item);
        }
        return result;
    }

    private static List<(DateTime From, DateTime To)> Subtract(List<(DateTime From, DateTime To)> expected, List<(DateTime From, DateTime To)> coverage)
    {
        var result = new List<(DateTime From, DateTime To)>();
        foreach (var want in expected)
        {
            var cursor = want.From;
            foreach (var have in coverage)
            {
                if (have.To <= cursor) continue;
                if (have.From >= want.To) break;
                if (have.From > cursor) result.Add((cursor, have.From < want.To ? have.From : want.To));
                if (have.To > cursor) cursor = have.To;
                if (cursor >= want.To) break;
            }
            if (cursor < want.To) result.Add((cursor, want.To));
        }
        return result;
    }

    private static DateTime FloorSecond(DateTime value) => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond));
    private static DateTime CeilSecond(DateTime value) { var floor = FloorSecond(value); return floor == value ? floor : floor.AddSeconds(1); }
}
