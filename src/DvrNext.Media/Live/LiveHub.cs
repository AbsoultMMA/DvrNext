using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using DvrNext.Core;

namespace DvrNext.Media.Live;

public sealed record LiveKey(long Device, ushort Channel, bool Hd);

/// <summary>Mensagem para quem assiste: um trecho de vídeo ou um aviso de estado (Chunk nulo).</summary>
public sealed record LiveMessage(Mp4Chunk? Chunk, string Status = "");

public sealed record LiveStreamInfo(LiveKey Key, int Viewers, bool Playing, string Status);

public sealed record LiveHubPolicy
{
    public static LiveHubPolicy Default { get; } = new();
    /// <summary>Mantém a conexão após a última TV sair, para trocar de página sem reconectar ao DVR.</summary>
    public TimeSpan Linger { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan FirstFrameTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan AuthenticationRetry { get; init; } = TimeSpan.FromMinutes(30);
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1)];
}

/// <summary>
/// Uma conexão com o DVR por câmera e qualidade, dividida entre todas as telas. O FFmpeg só troca a embalagem do vídeo
/// (sem recodificar) e é encerrado quando ninguém assiste. Se a câmera já grava na mesma qualidade, o vídeo vem da
/// gravação (<c>recording</c>; o segundo argumento aceita uma gravação que ainda está conectando).
/// </summary>
public sealed class LiveHub(Func<string> ffmpegPath, Func<LiveKey, CancellationToken, Task<string>> url, LiveHubPolicy? policy = null, Func<LiveKey, bool, LiveFeed?>? recording = null) : IAsyncDisposable
{
    private readonly LiveHubPolicy _policy = policy ?? LiveHubPolicy.Default;
    private readonly object _gate = new();
    private readonly Dictionary<LiveKey, LiveStream> _streams = [];
    private readonly Dictionary<long, DeviceGate> _devices = [];
    private bool _disposed;

    /// <summary>
    /// Freio por DVR: até a primeira câmera conectar, só uma tenta por vez. Assim uma senha errada gera um login,
    /// e não um por câmera, o que poderia bloquear o usuário no aparelho.
    /// </summary>
    internal sealed class DeviceGate
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public volatile bool Proven;
        public long BlockedUntil;
    }

    public LiveSubscription Subscribe(LiveKey key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_devices.TryGetValue(key.Device, out var device)) _devices[key.Device] = device = new DeviceGate();
            if (!_streams.TryGetValue(key, out var stream))
                _streams[key] = stream = new LiveStream(key, ffmpegPath, url, _policy, device, Remove, recording);
            return stream.Add();
        }
    }

    /// <summary>Remove só se continuar sem ninguém; a decisão e uma nova inscrição usam a mesma trava.</summary>
    private bool Remove(LiveStream stream)
    {
        lock (_gate)
        {
            if (stream.Viewers > 0 && !_disposed) return false;
            if (_streams.TryGetValue(stream.Key, out var current) && ReferenceEquals(current, stream)) _streams.Remove(stream.Key);
            return true;
        }
    }

    /// <summary>O cadastro mudou ou foi excluído: encerra as conexões do DVR e esquece o bloqueio por senha.</summary>
    public void ResetDevice(long device)
    {
        LiveStream[] affected;
        lock (_gate)
        {
            _devices.Remove(device);
            affected = [.. _streams.Values.Where(s => s.Key.Device == device)];
            foreach (var stream in affected) _streams.Remove(stream.Key);
        }
        foreach (var stream in affected) stream.Stop();
    }

    public IReadOnlyList<LiveStreamInfo> Streams { get { lock (_gate) return [.. _streams.Values.Select(s => s.Info)]; } }

    public async ValueTask DisposeAsync()
    {
        LiveStream[] all;
        lock (_gate) { if (_disposed) return; _disposed = true; all = [.. _streams.Values]; _streams.Clear(); }
        foreach (var stream in all) stream.Stop();
        await Task.WhenAll(all.Select(s => s.Completion)).ConfigureAwait(false);
    }
}

/// <summary>Fila de uma tela. Se ela não acompanha, perde trechos e retoma no próximo quadro completo.</summary>
public sealed class LiveSubscription : IDisposable
{
    private readonly Channel<LiveMessage> _queue = System.Threading.Channels.Channel.CreateBounded<LiveMessage>(150);
    private readonly LiveStream _owner;
    private bool _needsKeyframe = true;
    private bool _hasInit;

    internal LiveSubscription(LiveStream owner) => _owner = owner;
    public ChannelReader<LiveMessage> Reader => _queue.Reader;

    internal void Push(LiveMessage message)
    {
        if (message.Chunk is not { } chunk) { _queue.Writer.TryWrite(message); return; }
        if (chunk.IsInit)
        {
            // Cabeçalho novo invalida o que estava na fila e não pode ser perdido.
            while (_queue.Reader.TryRead(out _)) { }
            _hasInit = _queue.Writer.TryWrite(message); _needsKeyframe = true;
            return;
        }
        if (!_hasInit || (_needsKeyframe && !chunk.IsKeyframe)) return;
        _needsKeyframe = !_queue.Writer.TryWrite(message);
    }

    internal void Complete() => _queue.Writer.TryComplete();
    public void Dispose() => _owner.Remove(this);
}

internal sealed class LiveStream
{
    private static readonly Regex Credentials = new(@"rtsp://[^@\s/]+@", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly Func<string> _ffmpegPath;
    private readonly Func<LiveKey, CancellationToken, Task<string>> _url;
    private readonly LiveHubPolicy _policy;
    private readonly LiveHub.DeviceGate _device;
    private readonly Func<LiveStream, bool> _remove;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<LiveSubscription> _viewers = [];
    private readonly LiveReplay _replay = new();
    private readonly Func<LiveKey, bool, LiveFeed?>? _recording;
    private string _status = "Conectando…";
    private bool _playing;
    private long _emptySince;

    public LiveStream(LiveKey key, Func<string> ffmpegPath, Func<LiveKey, CancellationToken, Task<string>> url, LiveHubPolicy policy, LiveHub.DeviceGate device, Func<LiveStream, bool> remove, Func<LiveKey, bool, LiveFeed?>? recording)
    {
        _recording = recording;
        Key = key; _ffmpegPath = ffmpegPath; _url = url; _policy = policy; _device = device; _remove = remove;
        Completion = Task.Run(RunAsync);
        _ = Task.Run(WatchViewersAsync);
    }

    public LiveKey Key { get; }
    public Task Completion { get; }
    public int Viewers { get { lock (_gate) return _viewers.Count; } }
    public LiveStreamInfo Info { get { lock (_gate) return new(Key, _viewers.Count, _playing, _status); } }

    public LiveSubscription Add()
    {
        var viewer = new LiveSubscription(this);
        lock (_gate)
        {
            _viewers.Add(viewer);
            if (_replay.Init is { } init)
            {
                viewer.Push(new LiveMessage(init));
                foreach (var chunk in _replay.Chunks) viewer.Push(new LiveMessage(chunk));
            }
            else viewer.Push(new LiveMessage(null, _status));
        }
        return viewer;
    }

    public void Remove(LiveSubscription viewer)
    {
        lock (_gate) if (_viewers.Remove(viewer) && _viewers.Count == 0) _emptySince = Stopwatch.GetTimestamp();
        viewer.Complete();
    }

    public void Stop() { try { _cts.Cancel(); } catch (ObjectDisposedException) { } }

    private async Task WatchViewersAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(_policy.Linger.TotalMilliseconds / 4, 20, 1000)), _cts.Token).ConfigureAwait(false);
                bool idle; lock (_gate) idle = _viewers.Count == 0 && _emptySince != 0 && Stopwatch.GetElapsedTime(_emptySince) >= _policy.Linger;
                if (idle && _remove(this)) { Stop(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var remaining = Interlocked.Read(ref _device.BlockedUntil) - Environment.TickCount64;
                if (remaining > 0)
                {
                    Report("Senha recusada pelo DVR. Confira o cadastro.");
                    await Task.Delay(TimeSpan.FromMilliseconds(remaining), ct).ConfigureAwait(false);
                    continue;
                }
                var turn = !_device.Proven;
                if (turn) await _device.Turn.WaitAsync(ct).ConfigureAwait(false);
                // Quem esperava não precisa mais de fila se outra câmera já provou que a senha está certa.
                if (turn && _device.Proven) { turn = false; _device.Turn.Release(); }
                try
                {
                    if (Interlocked.Read(ref _device.BlockedUntil) > Environment.TickCount64) continue;
                    Report("Conectando…");
                    await PlayOnceAsync(() => { failures = 0; _device.Proven = true; if (turn) { turn = false; _device.Turn.Release(); } }, ct).ConfigureAwait(false);
                }
                catch (VideoPipelineException ex) when (ex.Kind == VideoFailureKind.Authentication)
                {
                    Interlocked.Exchange(ref _device.BlockedUntil, Environment.TickCount64 + (long)_policy.AuthenticationRetry.TotalMilliseconds);
                    _device.Proven = false;
                    AppLog.Warn($"Vídeo do dispositivo {Key.Device}: senha recusada. Nova tentativa só após {_policy.AuthenticationRetry.TotalMinutes:0} min ou ao salvar o cadastro.");
                    continue;
                }
                finally { if (turn) _device.Turn.Release(); }
            }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                failures++;
                var delay = _policy.RetryDelays[Math.Clamp(failures, 1, _policy.RetryDelays.Count) - 1];
                var message = ex is VideoPipelineException or MediaException or ProtocolException or InvalidOperationException ? ex.Message : "Falha na transmissão.";
                Report($"{message} Nova tentativa em {delay.TotalSeconds:0} s.");
                AppLog.Warn($"Vídeo do dispositivo {Key.Device}, canal {Key.Channel + 1}: {message}");
                try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        }
        lock (_gate) { foreach (var viewer in _viewers) viewer.Complete(); _playing = false; }
    }

    private async Task PlayOnceAsync(Action onPlaying, CancellationToken ct)
    {
        if (_recording?.Invoke(Key, true) is { } feed) { await PlayFeedAsync(feed, onPlaying, ct).ConfigureAwait(false); return; }
        var source = await _url(Key, ct).ConfigureAwait(false);
        // O FFmpeg recebe só o endereço local do proxy; as credenciais ficam fora da linha de comando.
        await using var proxy = RtspCountingProxy.Start(source);
        var info = new ProcessStartInfo { FileName = _ffmpegPath(), UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in FfmpegCommands.LiveFragments(proxy.Url)) info.ArgumentList.Add(argument);
        Process process;
        try { process = FfmpegProcess.Start(info); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { throw new MediaException("Não foi possível iniciar o FFmpeg."); }
        using (process)
        using (var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var lines = new Queue<string>();
            var errors = ReadErrorsAsync(process, lines);
            var playing = false;
            try
            {
                watchdog.CancelAfter(_policy.FirstFrameTimeout);
                await foreach (var chunk in Mp4Fragments.ReadAsync(process.StandardOutput.BaseStream, watchdog.Token).ConfigureAwait(false))
                {
                    // A gravação desta câmera começou depois: passa a usar o vídeo dela e solta esta conexão.
                    if (playing && chunk.IsKeyframe && _recording?.Invoke(Key, false) is not null) return;
                    if (!chunk.IsInit)
                    {
                        if (!playing) { playing = true; onPlaying(); }
                        watchdog.CancelAfter(_policy.StallTimeout);
                    }
                    Publish(chunk);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new VideoPipelineException(VideoFailureKind.Timeout, playing ? "O vídeo do DVR parou de chegar." : "O DVR não enviou vídeo.");
            }
            catch (EndOfStreamException) { }
            finally
            {
                lock (_gate) { _replay.Clear(); _playing = false; }
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); await errors.ConfigureAwait(false); } catch { }
            }
            string text; lock (lines) text = string.Join("\n", lines);
            throw RtspVideoPlayer.ClassifyFailure(text, process.ExitCode, playback: false);
        }
    }

    /// <summary>Repassa o vídeo da gravação. Ao terminar, volta sem erro e a próxima volta escolhe de onde continuar.</summary>
    private async Task PlayFeedAsync(LiveFeed feed, Action onPlaying, CancellationToken ct)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(_policy.FirstFrameTimeout);
        var playing = false;
        try
        {
            await foreach (var chunk in feed.ReadAsync(watchdog.Token).ConfigureAwait(false))
            {
                if (!chunk.IsInit)
                {
                    if (!playing) { playing = true; onPlaying(); }
                    watchdog.CancelAfter(_policy.StallTimeout);
                }
                Publish(chunk);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new VideoPipelineException(VideoFailureKind.Timeout, playing ? "O vídeo do DVR parou de chegar." : "O DVR não enviou vídeo.");
        }
        finally { lock (_gate) { _replay.Clear(); _playing = false; } }
        // Evita girar em falso enquanto a gravação troca de estado.
        await Task.Delay(100, ct).ConfigureAwait(false);
    }

    private void Publish(Mp4Chunk chunk)
    {
        lock (_gate)
        {
            _replay.Add(chunk);
            if (!chunk.IsInit) { _playing = true; _status = "Ao vivo"; }
            var message = new LiveMessage(chunk);
            foreach (var viewer in _viewers) viewer.Push(message);
        }
    }

    private void Report(string status)
    {
        lock (_gate) { _status = status; foreach (var viewer in _viewers) viewer.Push(new LiveMessage(null, status)); }
    }

    private static async Task ReadErrorsAsync(Process process, Queue<string> lines)
    {
        while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            line = Credentials.Replace(line, "rtsp://***@");
            lock (lines) { lines.Enqueue(line.Length > 400 ? line[..400] : line); if (lines.Count > 20) lines.Dequeue(); }
        }
    }
}
