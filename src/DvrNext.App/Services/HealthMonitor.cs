using DvrNext.Core;

namespace DvrNext.App.Services;

/// <summary>Emite uma linha de saúde no intervalo configurado (1 hora no aplicativo).</summary>
public sealed class HealthMonitor : IDisposable
{
    private readonly TimeSpan _interval;
    private readonly Func<string> _line;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private int _started;
    private int _disposed;

    public HealthMonitor(TimeSpan interval, Func<string> line)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        _interval = interval;
        _line = line ?? throw new ArgumentNullException(nameof(line));
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_interval);
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                try { AppLog.Info(_line()); }
                catch (Exception ex) { AppLog.Warn("Não foi possível montar a linha de saúde.", ex); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn("O monitor de saúde foi encerrado por falha.", ex); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); _loop?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _cts.Dispose();
    }
}
