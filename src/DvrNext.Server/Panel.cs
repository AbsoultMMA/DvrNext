using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DvrNext.Media.Recording;

namespace DvrNext.Server;

/// <summary>Aparência e estatísticas escolhidas para a página do servidor. Null = o padrão da página.</summary>
public sealed partial class PanelSettings
{
    public string Name { get; set; } = "";
    public string Theme { get; set; } = "auto";
    public string Color { get; set; } = "verde";
    public string Start { get; set; } = "dvrs";
    public List<string>? Cards { get; set; }
    public List<string>? Bar { get; set; }

    [GeneratedRegex("^[a-z0-9-]{1,30}$")] private static partial Regex Id();

    /// <summary>Confere o que veio da página. Uma estatística desconhecida é só ignorada por ela, então aqui basta o formato.</summary>
    public PanelSettings Checked()
    {
        static T Of<T>(T value, params T[] allowed) => allowed.Contains(value) ? value : throw new ServerException("Aparência inválida.");
        static List<string>? Ids(List<string>? ids) => ids is null ? null
            : ids.Count <= 60 && ids.All(i => i is not null && Id().IsMatch(i)) ? [.. ids.Distinct()] : throw new ServerException("Lista de estatísticas inválida.");
        var name = (Name ?? "").Trim();
        if (name.Length > 40 || name.Any(char.IsControl)) throw new ServerException("Use um nome de até 40 letras.");
        return new PanelSettings
        {
            Name = name, Theme = Of(Theme, "auto", "claro", "escuro"), Color = Of(Color, "verde", "azul", "roxo", "laranja", "petroleo"),
            Start = Of(Start, "dvrs", "telas", "assistir", "gravacao", "saude"), Cards = Ids(Cards), Bar = Ids(Bar),
        };
    }
}

/// <summary>Números da página Saúde que não vêm prontos da gravação: processador, rede e uso do disco por dia e por câmera.</summary>
public sealed class ServerStatistics(ServerState state)
{
    public const int Days = 14;
    private const double Gb = 1024d * 1024 * 1024;
    private readonly object _gate = new();
    private long _sent, _sampledAt, _sampledSent, _busy, _total;
    private double? _cpu, _mbps;
    private IReadOnlyList<RecordingFile>? _seen;
    private DateOnly _seenDay;
    private object _files = new();

    public void Sent(int bytes) => Interlocked.Add(ref _sent, bytes);

    public object Read()
    {
        lock (_gate)
        {
            Sample(Environment.TickCount64);
            var files = state.Recorder.Files; var today = DateOnly.FromDateTime(DateTime.Now);
            // Milhares de arquivos: só refaz a conta quando a gravação lê a pasta de novo.
            if (!ReferenceEquals(files, _seen) || today != _seenDay) { _files = Summarize(files, today); _seen = files; _seenDay = today; }
            var streams = state.Hub.Streams; var images = state.Images.Count;
            return new { cpu = _cpu, redeMbps = _mbps, telas = Math.Max(0, streams.Sum(s => s.Viewers) - state.Alerting.Watched.Count), imagens = images, avisos = state.Alerting.History.Count(a => a.Time > DateTime.Now.AddDays(-1)), gravacoes = _files };
        }
    }

    internal static object Summarize(IReadOnlyList<RecordingFile> files, DateOnly today)
    {
        var days = files.GroupBy(f => DateOnly.FromDateTime(f.Start)).ToDictionary(g => g.Key, g => g.Sum(f => f.Bytes));
        return new
        {
            arquivos = files.Count,
            maisAntiga = files.Count == 0 ? null : files.Min(f => f.Start).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture),
            porDia = Enumerable.Range(0, Days).Select(i => today.AddDays(i - Days + 1)).Select(d => new { dia = d.ToString("dd/MM", System.Globalization.CultureInfo.InvariantCulture), gb = Math.Round(days.GetValueOrDefault(d) / Gb, 2) }).ToList(),
            porCamera = files.GroupBy(f => (f.Device, f.Channel)).Select(g => new { device = g.Key.Device, channel = g.Key.Channel, gb = Math.Round(g.Sum(f => f.Bytes) / Gb, 2) }).OrderByDescending(c => c.gb).Take(64).ToList(),
        };
    }

    /// <summary>Média desde a leitura anterior. Depois de uma pausa longa recomeça, para não mostrar a média de horas.</summary>
    private void Sample(long now)
    {
        var elapsed = now - _sampledAt;
        if (_sampledAt != 0 && elapsed < 2000) return;
        var sent = Interlocked.Read(ref _sent); var (busy, total) = Processor();
        var fresh = _sampledAt != 0 && elapsed < 30000;
        _cpu = fresh && total > _total ? Math.Round(Math.Clamp(100d * (busy - _busy) / (total - _total), 0, 100)) : null;
        _mbps = fresh ? Math.Round((sent - _sampledSent) * 8d / 1000 / elapsed, 1) : null;
        _sampledAt = now; _sampledSent = sent; _busy = busy; _total = total;
    }

    /// <summary>Tempo ocupado e total do computador inteiro, porque quem trabalha é o FFmpeg, e não este processo.</summary>
    private static (long Busy, long Total) Processor()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return GetSystemTimes(out var idle, out var kernel, out var user) ? (kernel + user - idle, kernel + user) : default;
            if (!OperatingSystem.IsLinux()) return default;
            using var reader = new StreamReader("/proc/stat");
            return ParseProcessor(reader.ReadLine() ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
    }

    internal static (long Busy, long Total) ParseProcessor(string line)
    {
        // cpu usuário nice sistema ocioso espera irq softirq roubado (os dois seguintes já estão somados em usuário e nice).
        var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(v => long.TryParse(v, out var n) ? n : 0).ToArray();
        if (values.Length < 4) return default;
        var total = values.Sum();
        return (total - values[3] - (values.Length > 4 ? values[4] : 0), total);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
