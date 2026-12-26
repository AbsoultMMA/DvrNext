using System.Runtime.InteropServices;

namespace DvrNext.App.Services;

/// <summary>Uso do processador do computador inteiro entre uma leitura e a seguinte, sem dependências.</summary>
internal sealed class SystemLoad
{
    private (ulong Idle, ulong Total)? _last;

    /// <summary>Percentual desde a leitura anterior; null na primeira leitura ou quando o sistema não informa.</summary>
    public double? Sample()
    {
        var now = Read();
        var last = _last;
        _last = now;
        if (now is not { } n || last is not { } l || n.Total <= l.Total || n.Idle < l.Idle) return null;
        return Math.Clamp(100.0 * (1 - (double)(n.Idle - l.Idle) / (n.Total - l.Total)), 0, 100);
    }

    private static (ulong Idle, ulong Total)? Read()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null; // kernel já inclui o tempo ocioso
            if (OperatingSystem.IsLinux()) return ParseProcStat(File.ReadLines("/proc/stat").First());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return null;
    }

    internal static (ulong Idle, ulong Total)? ParseProcStat(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6 || parts[0] != "cpu") return null;
        // user nice system idle iowait irq softirq steal; guest já está dentro de user.
        var values = parts.Skip(1).Take(8).Select(p => ulong.TryParse(p, out var v) ? v : 0).ToArray();
        return (values[3] + values[4], values.Aggregate(0UL, (sum, v) => sum + v));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}

/// <summary>
/// Decide o nível do modo leve. Sobe depois de 20 s de processador quase cheio; só desce depois de minutos de folga, e
/// espera cada vez mais se a sobrecarga voltar, para a imagem não ficar mudando.
/// </summary>
internal sealed class LoadGovernor
{
    public const int MaxLevel = 2;
    private static readonly TimeSpan RaiseAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LowerAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RelapseWindow = TimeSpan.FromMinutes(10);
    private TimeSpan? _highSince, _lowSince, _loweredAt;
    private int _relapses;

    public int Level { get; private set; }

    public int Update(double cpu, TimeSpan now)
    {
        if (cpu >= 88)
        {
            _lowSince = null;
            _highSince ??= now;
            if (Level < MaxLevel && now - _highSince >= RaiseAfter)
            {
                if (_loweredAt is { } lowered && now - lowered < RelapseWindow) _relapses = Math.Min(_relapses + 1, 5);
                _loweredAt = null;
                Level++;
                _highSince = now;
            }
        }
        else if (cpu <= 50)
        {
            _highSince = null;
            _lowSince ??= now;
            if (Level > 0 && now - _lowSince >= LowerAfter * (1 << _relapses))
            {
                Level--;
                _loweredAt = now;
                _lowSince = now;
            }
        }
        else { _highSince = null; _lowSince = null; }
        return Level;
    }

    public void Reset() { Level = 0; _highSince = _lowSince = _loweredAt = null; _relapses = 0; }
}
