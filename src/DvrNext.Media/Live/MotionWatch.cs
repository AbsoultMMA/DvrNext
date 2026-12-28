using DvrNext.Core;
using DvrNext.Media.Recording;

namespace DvrNext.Media.Live;

/// <summary>
/// Decide, quadro a quadro, se algo novo se mexeu na frente da câmera. Ao contrário da análise das gravações, aqui o erro
/// caro é avisar à toa: ignora o que se mexe o tempo todo (relógio do DVR, árvore, ventilador) e a troca de luz da cena inteira.
/// </summary>
public sealed class LiveMotion(int minimumBlocks)
{
    private const int Rate = MotionDetector.Rate, Blocks = MotionDetector.Blocks;
    /// <summary>10 s para conhecer a cena antes de avisar, e 1 min de memória do que costuma se mexer.</summary>
    private const int Learning = 10 * Rate, Memory = 60 * Rate;
    private const double Usual = 0.35, WholeScene = 0.6;
    private readonly byte[][] _history = [.. Enumerable.Range(0, Rate).Select(_ => new byte[MotionDetector.Width * MotionDetector.Height])];
    private readonly double[] _often = new double[Blocks];
    private readonly bool[] _active = new bool[Blocks];
    private readonly bool[] _recent = new bool[Rate];
    private long _frames;
    private int _settling;

    /// <summary>Verdadeiro enquanto há movimento confirmado: três dos últimos cinco quadros.</summary>
    public bool Add(ReadOnlySpan<byte> frame)
    {
        var slot = (int)(_frames % Rate);
        if (_frames < Rate) { frame.CopyTo(_history[slot]); _frames++; return false; }
        MotionDetector.Compare(frame, _history[slot], _active);
        frame.CopyTo(_history[slot]);
        _frames++;
        var all = 0; var unusual = 0; var weight = 1d / Math.Min(_frames - Rate, Memory);
        for (var b = 0; b < Blocks; b++)
        {
            if (_active[b]) { all++; if (_often[b] < Usual) unusual++; }
            _often[b] += ((_active[b] ? 1 : 0) - _often[b]) * weight;
        }
        // Luz acesa ou modo noturno: tudo muda junto, e a comparação com 1 s antes ainda mostra isso por mais 1 s.
        if (all > Blocks * WholeScene) { _settling = Rate; Array.Clear(_recent); return false; }
        if (_settling > 0) { _settling--; return false; }
        _recent[slot] = unusual >= minimumBlocks;
        return _frames > Rate + Learning && _recent.Count(r => r) >= 3;
    }
}

/// <summary>Acompanha câmeras escolhidas pela mesma conexão do ao vivo e avisa quando há movimento.</summary>
public sealed class MotionWatch(LiveHub hub, Func<string> ffmpegPath, Action<LiveKey> moved) : IAsyncDisposable
{
    private sealed record Watcher(int Blocks, CancellationTokenSource Stop, Task Loop);
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private readonly Dictionary<LiveKey, Watcher> _watchers = [];
    private bool _disposed;

    /// <summary>Câmeras vigiadas agora. Cada uma conta como um espectador no <see cref="LiveHub"/>.</summary>
    public IReadOnlyCollection<LiveKey> Keys { get { lock (_gate) return [.. _watchers.Keys]; } }

    /// <summary>Troca a lista de câmeras. As que continuam iguais seguem sem interrupção.</summary>
    public void Set(IReadOnlyCollection<LiveKey> keys, int minimumBlocks)
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (key, watcher) in _watchers.Where(w => !keys.Contains(w.Key) || w.Value.Blocks != minimumBlocks).ToList()) { watcher.Stop.Cancel(); _watchers.Remove(key); }
            foreach (var key in keys)
            {
                if (_watchers.ContainsKey(key)) continue;
                var stop = new CancellationTokenSource();
                _watchers[key] = new Watcher(minimumBlocks, stop, Task.Run(() => WatchAsync(key, minimumBlocks, stop.Token)));
            }
        }
    }

    private async Task WatchAsync(LiveKey key, int minimumBlocks, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunAsync(key, minimumBlocks, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { AppLog.Warn("A vigia de movimento de uma câmera parou e vai recomeçar.", ex); }
            try { await Task.Delay(Retry, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunAsync(LiveKey key, int minimumBlocks, CancellationToken ct)
    {
        using var source = hub.Subscribe(key);
        LiveConverter? converter = null;
        try
        {
            await foreach (var message in source.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (message.Chunk is not { } chunk) continue;
                if (chunk.IsInit)
                {
                    if (converter is not null) await converter.DisposeAsync().ConfigureAwait(false);
                    // Vídeo novo, cena nova: recomeça a aprender.
                    var motion = new LiveMotion(minimumBlocks);
                    converter = new LiveConverter(ffmpegPath(), FfmpegCommands.LiveMotion(), async output =>
                    {
                        var frame = new byte[MotionDetector.Width * MotionDetector.Height];
                        while (await output.ReadAtLeastAsync(frame, frame.Length, throwOnEndOfStream: false).ConfigureAwait(false) == frame.Length)
                            if (motion.Add(frame) && !ct.IsCancellationRequested) moved(key);
                    }, System.Diagnostics.ProcessPriorityClass.BelowNormal);
                }
                if (converter is null) continue;
                try { await converter.WriteAsync(chunk.Data, ct).ConfigureAwait(false); }
                catch (IOException) { AppLog.Warn("A análise de movimento parou. " + converter.Error); return; }
            }
        }
        finally { if (converter is not null) await converter.DisposeAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        Watcher[] all;
        lock (_gate) { if (_disposed) return; _disposed = true; all = [.. _watchers.Values]; _watchers.Clear(); }
        foreach (var watcher in all) watcher.Stop.Cancel();
        await Task.WhenAll(all.Select(w => w.Loop)).ConfigureAwait(false);
    }
}
