using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using DvrNext.Core;
using DvrNext.Media.Live;

namespace DvrNext.Media.Recording;

public enum RecorderState { Connecting, Recording, Retrying, AuthenticationRefused, DiskError, Stopped }

public sealed record RecorderStatus(RecorderState State, string Message);

/// <summary>Tempos da gravação. Podem ser reduzidos nos testes.</summary>
public sealed record RecordingPolicy
{
    public static RecordingPolicy Default { get; } = new();
    public TimeSpan FirstFrameTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan HealthyResetAfter { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(3);
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)];
    /// <summary>Espera longa após senha recusada: tentativas seguidas poderiam bloquear o usuário no DVR.</summary>
    public TimeSpan AuthenticationRetry { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan SpaceCheckInterval { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan CleanupInterval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan CompactInterval { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>De quanto em quanto tempo procurar no DVR os trechos que faltam na gravação local.</summary>
    public TimeSpan BackfillInterval { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>A análise de movimento cede a vez para gravar e assistir; num computador cheio, ela espera.</summary>
    public System.Diagnostics.ProcessPriorityClass AnalysisPriority { get; init; } = System.Diagnostics.ProcessPriorityClass.BelowNormal;
    /// <summary>Tempo sem gravar, quando deveria, até virar aviso.</summary>
    public TimeSpan AlertAfter { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan RetryDelay(int failure) => RetryDelays[Math.Clamp(failure, 1, RetryDelays.Count) - 1];
}

/// <summary>Grava uma câmera sem recodificar, com um FFmpeg próprio, e reconecta até ser parado.</summary>
public sealed class CameraRecorder : IAsyncDisposable
{
    private static readonly Regex Credentials = new(@"rtsp://[^@\s/]+@", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DiskFailure = new(@"No space left on device|not enough space|Read-only file system|Failed to open segment|(segment|\.mp4|muxing|trailer).*(Permission denied|Input/output error|No such file)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly Func<string> _ffmpegPath;
    private readonly Func<CancellationToken, Task<string>> _url;
    private static readonly Regex Progress = new(@"^(fps|stream_\S+?|bitrate|total_size|out_time\w*|dup_frames|drop_frames|speed|progress)=", RegexOptions.Compiled);
    private readonly string _root;
    private readonly RecordingFolderInfo _info;
    private readonly int _segmentSeconds;
    private readonly RecordingPolicy _policy;
    private readonly Func<DateTime> _now;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private RecorderStatus _status = new(RecorderState.Connecting, "Conectando…");
    private long _frames;

    public CameraRecorder(Func<string> ffmpegPath, Func<CancellationToken, Task<string>> url, string root, RecordingFolderInfo info, int segmentSeconds, RecordingPolicy policy, Func<DateTime> now, bool shareLive = false)
    {
        Feed = shareLive ? new LiveFeed() : null;
        _ffmpegPath = ffmpegPath; _url = url; _root = root; _info = info; _segmentSeconds = segmentSeconds; _policy = policy; _now = now;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    /// <summary>Vídeo ao vivo desta gravação, quando pedido na criação.</summary>
    public LiveFeed? Feed { get; }
    public RecorderStatus Status => Volatile.Read(ref _status);
    private string Name => $"{_info.DeviceName} · {_info.ChannelName}";

    private async Task LoopAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            Set(RecorderState.Connecting, "Conectando…");
            var started = Stopwatch.GetTimestamp();
            Exception error;
            try { await RecordOnceAsync(ct).ConfigureAwait(false); error = new VideoPipelineException(VideoFailureKind.Other, "A gravação foi encerrada pelo DVR."); }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { error = ex; }
            if (ct.IsCancellationRequested) break;
            if (Status.State == RecorderState.Recording && Stopwatch.GetElapsedTime(started) >= _policy.HealthyResetAfter) failures = 0;
            failures++;
            var kind = error switch
            {
                VideoPipelineException { Kind: VideoFailureKind.Authentication } => RecorderState.AuthenticationRefused,
                IOException or UnauthorizedAccessException => RecorderState.DiskError,
                _ => RecorderState.Retrying,
            };
            var delay = kind == RecorderState.AuthenticationRefused ? _policy.AuthenticationRetry : _policy.RetryDelay(failures);
            Set(kind, kind == RecorderState.AuthenticationRefused ? "Senha recusada pelo DVR. Confira o cadastro." : error.Message);
            // Só depois de mudar o estado: quem assistia já vê que esta gravação não serve e abre a própria conexão.
            Feed?.Reset();
            AppLog.Warn($"Gravação de '{Name}': {Status.Message} Nova tentativa em {delay.TotalSeconds:0} s.");
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
        Set(RecorderState.Stopped, "Parada");
        Feed?.Reset(close: true);
    }

    private async Task RecordOnceAsync(CancellationToken ct)
    {
        var folder = RecordingLibrary.Prepare(_root, _info, _now());
        var url = await _url(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // O FFmpeg recebe só o endereço local do proxy; as credenciais ficam fora da linha de comando.
        await using var proxy = RtspCountingProxy.Start(url);
        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath(), WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in FfmpegCommands.RecordSegments(proxy.Url, RecordingLibrary.SegmentPattern, _segmentSeconds, live: Feed is not null)) startInfo.ArgumentList.Add(argument);
        Process process;
        try { process = FfmpegProcess.Start(startInfo); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new MediaException("Não foi possível iniciar o FFmpeg.");
        }
        using (process)
        {
            Interlocked.Exchange(ref _frames, 0);
            var lines = new Queue<string>();
            var stderr = ReadErrorsAsync(process, lines);
            var stdout = Feed is null ? ReadProgressAsync(process) : ReadLiveAsync(process, Feed);
            var exit = process.WaitForExitAsync(CancellationToken.None);
            string? stall = null;
            try { stall = await WatchAsync(folder, exit, ct).ConfigureAwait(false); }
            finally
            {
                if (!exit.IsCompleted)
                {
                    // Com "q" o FFmpeg fecha o arquivo; se travou, o MP4 fragmentado continua legível após o encerramento.
                    if (stall is null) { try { await process.StandardInput.WriteAsync('q').ConfigureAwait(false); await process.StandardInput.FlushAsync().ConfigureAwait(false); } catch { } }
                    var grace = stall is null ? _policy.StopGrace : TimeSpan.Zero;
                    if (await Task.WhenAny(exit, Task.Delay(grace)).ConfigureAwait(false) != exit)
                        try { process.Kill(entireProcessTree: true); } catch { }
                }
                try { await exit.ConfigureAwait(false); await Task.WhenAll(stderr, stdout).ConfigureAwait(false); } catch { }
            }
            ct.ThrowIfCancellationRequested();
            if (stall is not null) throw new VideoPipelineException(VideoFailureKind.Timeout, stall);
            string text; lock (lines) text = string.Join("\n", lines);
            if (DiskFailure.IsMatch(text))
                throw new IOException("Não foi possível gravar na pasta de destino. Confira o disco e as permissões.");
            throw RtspVideoPlayer.ClassifyFailure(text, process.ExitCode, playback: false);
        }
    }

    /// <summary>Acompanha os quadros gravados. Devolve o motivo se parou de avançar, ou null se o processo saiu.</summary>
    private async Task<string?> WatchAsync(string folder, Task exit, CancellationToken ct)
    {
        var lastFrames = 0L;
        var lastChange = Stopwatch.GetTimestamp();
        var preparedFor = _now().Date;
        // No máximo 250 ms: com 1 s, o primeiro andamento do FFmpeg podia esperar quase 1 s para aparecer na tela.
        var poll = TimeSpan.FromMilliseconds(Math.Clamp(_policy.StallTimeout.TotalMilliseconds / 20, 20, 250));
        while (true)
        {
            if (await Task.WhenAny(exit, Task.Delay(poll, ct)).ConfigureAwait(false) == exit) return null;
            ct.ThrowIfCancellationRequested();
            var frames = Interlocked.Read(ref _frames);
            if (frames != lastFrames)
            {
                if (lastFrames == 0)
                {
                    Set(RecorderState.Recording, "Gravando");
                    AppLog.Info($"Gravação de '{Name}' iniciada.");
                }
                lastFrames = frames; lastChange = Stopwatch.GetTimestamp();
            }
            var now = _now();
            if (now.Date != preparedFor) { RecordingLibrary.PrepareDays(folder, now); preparedFor = now.Date; }
            var limit = lastFrames == 0 ? _policy.FirstFrameTimeout : _policy.StallTimeout;
            if (Stopwatch.GetElapsedTime(lastChange) >= limit)
                return lastFrames == 0 ? "O DVR não enviou vídeo para gravar." : "O vídeo do DVR parou de chegar.";
        }
    }

    private async Task ReadProgressAsync(Process process)
    {
        while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) ReadFrames(line);
    }

    private bool ReadFrames(string line)
    {
        if (!line.StartsWith("frame=", StringComparison.Ordinal) || !long.TryParse(line.AsSpan(6).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames)) return false;
        Interlocked.Exchange(ref _frames, frames);
        return true;
    }

    /// <summary>Lê sempre até o fim, mesmo sem ninguém assistindo: se esta saída enchesse, a gravação pararia junto.</summary>
    private static async Task ReadLiveAsync(Process process, LiveFeed feed)
    {
        var stream = process.StandardOutput.BaseStream;
        try { await foreach (var chunk in Mp4Fragments.ReadAsync(stream, CancellationToken.None).ConfigureAwait(false)) feed.Publish(chunk); }
        catch (Exception ex) when (ex is MediaException or IOException) { await stream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
    }

    private async Task ReadErrorsAsync(Process process, Queue<string> lines)
    {
        while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            line = Credentials.Replace(line, "rtsp://***@").Trim();
            if (line.Length == 0 || (Feed is not null && (ReadFrames(line) || Progress.IsMatch(line)))) continue;
            lock (lines) { lines.Enqueue(line.Length > 400 ? line[..400] : line); if (lines.Count > 20) lines.Dequeue(); }
        }
    }

    private void Set(RecorderState state, string message) => Volatile.Write(ref _status, new RecorderStatus(state, message));

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _loop.ConfigureAwait(false);
    }
}
