using System.Globalization;
using System.Text.RegularExpressions;
using DvrNext.Core;

namespace DvrNext.Server;

public sealed record MotionSpan(DateTime Start, DateTime End);

/// <summary>
/// Horários em que houve movimento, para a linha do tempo. Um arquivo de texto por câmera e dia, na pasta das gravações:
/// eles acompanham o disco se ele mudar de servidor e não crescem no cadastro.
/// </summary>
public sealed partial class MotionLog(string recordings, Func<bool> usable)
{
    /// <summary>Movimentos separados por menos que isto contam como um só.</summary>
    internal static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);
    /// <summary>Um movimento sem fim é gravado aos pedaços: uma queda de energia perde no máximo um minuto.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(1);
    /// <summary>A vigia só confirma o movimento depois de alguns quadros.</summary>
    private static readonly TimeSpan Before = TimeSpan.FromSeconds(1);
    private const string DayFormat = "yyyy-MM-dd", TimeFormat = "HH:mm:ss";
    private readonly object _gate = new();
    private readonly Dictionary<ViewCamera, MotionSpan> _open = [];
    private bool _failed;

    [GeneratedRegex(@"^(\d{1,18})-(\d{1,5})$")] private static partial Regex CameraName();

    private string Root => Path.Combine(recordings, ".movimento");
    private string FileOf(ViewCamera camera, DateOnly day) => Path.Combine(Root, $"{camera.Device}-{camera.Channel}", day.ToString(DayFormat, CultureInfo.InvariantCulture) + ".txt");

    /// <summary>Chamado a cada quadro com movimento.</summary>
    public void Add(ViewCamera camera, DateTime now)
    {
        lock (_gate)
        {
            var start = now - Before;
            if (start.Date != now.Date) start = now;
            if (_open.TryGetValue(camera, out var span))
            {
                var goesOn = now >= span.End && now - span.End <= Gap && now.Date == span.Start.Date;
                // Relógio acertado para trás, virada do dia ou pausa: começa outro.
                if (goesOn && now - span.Start < Longest) { _open[camera] = span with { End = now }; return; }
                Save(camera, span);
                if (goesOn) start = span.End;
            }
            _open[camera] = new(start, now);
        }
    }

    /// <summary>Grava os movimentos que já terminaram, ou todos.</summary>
    public void Close(DateTime now, bool all = false)
    {
        lock (_gate)
            foreach (var (camera, span) in _open.Where(o => all || now - o.Value.End > Gap || now < o.Value.End).ToList()) { Save(camera, span); _open.Remove(camera); }
    }

    private void Save(ViewCamera camera, MotionSpan span)
    {
        // Sem o disco das gravações, a pasta nasceria no disco do sistema.
        if (!Directory.Exists(recordings) || !usable()) return;
        try
        {
            var path = FileOf(camera, DateOnly.FromDateTime(span.Start));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{span.Start.ToString(TimeFormat, CultureInfo.InvariantCulture)} {span.End.ToString(TimeFormat, CultureInfo.InvariantCulture)}\n");
            _failed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_failed) AppLog.Warn("Não foi possível guardar os horários de movimento.", ex);
            _failed = true;
        }
    }

    /// <summary>Movimentos do dia, em ordem e já juntos.</summary>
    public List<MotionSpan> Read(ViewCamera camera, DateOnly day)
    {
        var found = new List<MotionSpan>(); var midnight = day.ToDateTime(TimeOnly.MinValue);
        lock (_gate)
        {
            var path = FileOf(camera, day);
            try
            {
                // Dia sem movimento é o caso comum: não abre arquivo nem paga uma exceção por poll.
                if (File.Exists(path)) foreach (var line in File.ReadLines(path))
                    // Uma linha cortada por uma queda de energia é ignorada.
                    if (line.Length == 17 && TimeOnly.TryParseExact(line.AsSpan(0, 8), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
                        && TimeOnly.TryParseExact(line.AsSpan(9), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var to) && to >= from)
                        found.Add(new(midnight + from.ToTimeSpan(), midnight + to.ToTimeSpan()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (_open.TryGetValue(camera, out var open) && open.Start.Date == midnight) found.Add(open);
        }
        var result = new List<MotionSpan>();
        foreach (var span in found.OrderBy(s => s.Start))
            if (result.Count > 0 && span.Start - result[^1].End <= Gap) { if (span.End > result[^1].End) result[^1] = result[^1] with { End = span.End }; }
            else result.Add(span);
        return result;
    }

    /// <summary>Apaga os dias que já não têm gravação nenhuma. Hoje e ontem ficam sempre.</summary>
    public void Clean(DateTime now, Func<ViewCamera, IReadOnlyCollection<DateOnly>> recorded)
    {
        if (!Directory.Exists(Root) || !usable()) return;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(Root))
            {
                if (CameraName().Match(Path.GetFileName(folder)) is not { Success: true } name || !long.TryParse(name.Groups[1].Value, out var device) || !ushort.TryParse(name.Groups[2].Value, out var channel)) continue;
                var days = recorded(new(device, channel));
                foreach (var file in Directory.EnumerateFiles(folder, "*.txt").ToList())
                    if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < DateOnly.FromDateTime(now).AddDays(-1) && !days.Contains(day)) File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn("Não foi possível limpar os horários de movimento antigos.", ex); }
    }
}
