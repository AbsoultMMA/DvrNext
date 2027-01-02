using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;

namespace DvrNext.App.Services;

/// <summary>
/// Scheduler de frames sincronizado com VSync via DispatcherTimer (priority Render).
/// Substitui o DispatcherTimer fixo (40ms) por entrega frame-perfeita na passada de render.
/// </summary>
public sealed class FrameScheduler : IDisposable
{
    private readonly Action _tick;
    private TimeSpan _minInterval;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private long _lastRenderMs;
    private bool _running;
    private bool _disposed;
    private readonly object _gate = new();
    private readonly DispatcherTimer _timer;

    /// <param name="tick">Callback chamado no render thread (UI thread) a cada frame.</param>
    /// <param name="maxFps">Teto de FPS (ex.: 60 → intervalo mínimo 16.67ms). 0 = sem limite.</param>
    public FrameScheduler(Action tick, int maxFps = 60)
    {
        _tick = tick ?? throw new ArgumentNullException(nameof(tick));
        _minInterval = maxFps > 0 ? TimeSpan.FromSeconds(1.0 / maxFps) : TimeSpan.Zero;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(1), DispatcherPriority.Render, OnTick);
        _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !_running) return;

        var now = _sw.ElapsedMilliseconds;
        if (_minInterval > TimeSpan.Zero && now - _lastRenderMs < _minInterval.TotalMilliseconds)
            return;

        _lastRenderMs = now;
        try { _tick(); }
        catch (Exception ex) { Debug.WriteLine($"FrameScheduler tick error: {ex}"); }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _running = true;
            _lastRenderMs = _sw.ElapsedMilliseconds;
            _timer.Start();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _running = false;
            _timer.Stop();
        }
    }

    public void SetMaxFps(int maxFps)
    {
        lock (_gate)
        {
            if (maxFps > 0) _minInterval = TimeSpan.FromSeconds(1.0 / maxFps);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}