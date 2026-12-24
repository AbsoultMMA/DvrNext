using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using DvrNext.Core;

namespace DvrNext.Media;

public sealed record PlayerStartedInfo(string Codec, int SourceWidth, int SourceHeight, string Backend);
public readonly record struct PlayerStats(long? Frames, double? Fps, double? BitrateKbps);

/// <summary>
/// Decodifica um stream RTSP com FFmpeg e publica quadros BGRA no VideoFrameBuffer.
/// O FFmpeg roda como processo filho (sem janela); credenciais nunca aparecem nas mensagens de erro.
/// </summary>
public sealed class RtspVideoPlayer : IAsyncDisposable
{
    private static readonly Regex OutputSize = new(@"\b(\d{2,5})x(\d{2,5})\b", RegexOptions.Compiled);
    private static readonly Regex InputCodec = new(@"Video:\s*([A-Za-z0-9_]+)", RegexOptions.Compiled);
    private static readonly Regex CredentialsInUrl = new(@"rtsp://[^\s@/]+@", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex StatFrames = new(@"(?:^|\s)frame=\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex StatFps = new(@"(?:^|\s)fps=\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.Compiled);
    private static readonly Regex StatBitrate = new(@"(?:^|\s)bitrate=\s*([0-9]+(?:\.[0-9]+)?)\s*(kbits/s|Mbits/s)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly string _ffmpegPath;
    private readonly string _url;
    private readonly bool _hardwareDecode;
    private readonly string? _hardwareAccelOverride;
    private readonly bool _playback;
    private readonly bool _rtspInput;
    private readonly long _generation;
    private readonly int _maxWidth;
    private readonly int _maxHeight;
    private readonly TimeSpan? _firstFrameTimeout;
    private readonly TimeSpan? _frameTimeout;
    private TaskCompletionSource<(int Width, int Height)> _outputReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _recentLines = [];
    private Process? _process;
    private int _killRequested;
    private volatile bool _paused;
    private volatile bool _disposed;
    private volatile bool _started;
    private long _positionMs;
    private long _frameCount;
    private long _decodedFrames;
    private double _fps;
    private double _bitrateKbps;
    private bool _outputSection;
    private bool _unsupportedCodec;
    private string _codec = "";
    private int _sourceWidth;
    private int _sourceHeight;
    private string _backend = "CPU";

    public VideoFrameBuffer Frames { get; } = new();

    /// <summary>Posição informada pelo progresso do FFmpeg (microssegundos convertidos em ms); 0 em tempo real.</summary>
    public long PositionMs => Volatile.Read(ref _positionMs);
    public long FrameCount => Volatile.Read(ref _frameCount);
    /// <summary>Quadros efetivamente publicados no buffer (independe do overlay de estatísticas do FFmpeg).</summary>
    public long DecodedFrames => Volatile.Read(ref _decodedFrames);
    public double Fps => Volatile.Read(ref _fps);
    public double BitrateKbps => Volatile.Read(ref _bitrateKbps);
    public event Action<PlayerStartedInfo>? Started;

    public RtspVideoPlayer(string ffmpegPath, string url, bool hardwareDecode, bool playback, long generation, bool rtspInput = true, string? hardwareAccelOverride = null, int maxWidth = 1280, int maxHeight = 720, TimeSpan? firstFrameTimeout = null, TimeSpan? frameTimeout = null)
    {
        _ffmpegPath = ffmpegPath;
        _url = url;
        _hardwareDecode = hardwareDecode;
        _hardwareAccelOverride = hardwareAccelOverride;
        _playback = playback;
        _rtspInput = rtspInput;
        _generation = generation;
        _maxWidth = maxWidth;
        _maxHeight = maxHeight;
        _firstFrameTimeout = firstFrameTimeout;
        _frameTimeout = frameTimeout;
    }

    public void Pause() => _paused = true;
    public void Resume() => _paused = false;

    public async Task RunAsync(CancellationToken ct)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RtspVideoPlayer));
        var hwaccel = HardwareAcceleration.Resolve(_ffmpegPath, _hardwareDecode, _hardwareAccelOverride);
        try
        {
            await RunProcessAsync(hwaccel, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (VideoPipelineException) when (hwaccel is not null && !_started && !ct.IsCancellationRequested && !_disposed)
        {
            // A aceleração por GPU pode falhar antes do primeiro quadro (drive ausente, perfil não suportado).
            await RunProcessAsync(null, ct).ConfigureAwait(false);
        }
    }

    private async Task RunProcessAsync(string? hwaccel, CancellationToken ct)
    {
        _outputReady = new TaskCompletionSource<(int Width, int Height)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _recentLines.Clear();
        _outputSection = false; _unsupportedCodec = false; _started = false;
        _codec = ""; _sourceWidth = 0; _sourceHeight = 0; _positionMs = 0; _frameCount = 0;
        _decodedFrames = 0; _fps = 0; _bitrateKbps = 0;
        _backend = HardwareAcceleration.BackendLabel(hwaccel);
        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
        };
        foreach (var argument in FfmpegCommands.Video(_url, _hardwareDecode, _playback, _rtspInput, hwaccel, _maxWidth, _maxHeight)) startInfo.ArgumentList.Add(argument);
        Process process;
        try { process = FfmpegProcess.Start(startInfo); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new MediaException("Não foi possível iniciar o FFmpeg. Verifique se o executável está disponível.");
        }
        _process = process;
        Interlocked.Exchange(ref _killRequested, 0);
        using var registration = ct.Register(() => TryKill(process));
        var stderrTask = PumpStderrAsync(process);
        var stdoutTask = PumpStdoutAsync(process, ct);
        var watchdogTrip = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watchdogTask = WatchFramesAsync(process, watchdogTrip, watchdogCts.Token);
        Exception? stdoutError = null;
        try
        {
            try
            {
                var exitTask = process.WaitForExitAsync(ct);
                var first = await Task.WhenAny(exitTask, stdoutTask).ConfigureAwait(false);
                if (ReferenceEquals(first, stdoutTask))
                {
                    // Se a leitura do stdout falhar (codec não suportado, resolução inválida etc.), o processo
                    // pode continuar escrevendo para sempre: encerra-o e propaga a exceção original.
                    try { await stdoutTask.ConfigureAwait(false); }
                    catch (Exception ex) { stdoutError = ex; }
                    if (stdoutError is not null) TryKill(process);
                    try { await exitTask.ConfigureAwait(false); }
                    catch (OperationCanceledException) { TryKill(process); }
                }
                else
                {
                    try { await exitTask.ConfigureAwait(false); }
                    catch (OperationCanceledException) { TryKill(process); }
                    try { await stdoutTask.ConfigureAwait(false); }
                    catch (Exception ex) { stdoutError ??= ex; }
                }
            }
            catch (OperationCanceledException) { TryKill(process); }
            try { await stderrTask.ConfigureAwait(false); } catch (Exception ex) { stdoutError ??= ex; }
            try { await stdoutTask.ConfigureAwait(false); } catch (Exception ex) { stdoutError ??= ex; }
        }
        finally
        {
            watchdogCts.Cancel();
            try { await watchdogTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        ct.ThrowIfCancellationRequested();
        if (watchdogTrip.Task.IsCompletedSuccessfully)
            throw new VideoPipelineException(VideoFailureKind.Timeout, watchdogTrip.Task.Result);
        if (stdoutError is VideoPipelineException known) throw known;
        int exitCode;
        try { exitCode = process.ExitCode; } catch { exitCode = -1; }
        if (_playback && exitCode == 0 && stdoutError is null or TaskCanceledException) return;
        throw MapFailure(exitCode);
    }

    /// <summary>Encerra somente o processo deste jogador quando o vídeo ao vivo para de produzir quadros.</summary>
    private async Task WatchFramesAsync(Process process, TaskCompletionSource<string> trip, CancellationToken ct)
    {
        if (_firstFrameTimeout is not { } firstFrameTimeout || _frameTimeout is not { } frameTimeout ||
            firstFrameTimeout <= TimeSpan.Zero || frameTimeout <= TimeSpan.Zero) return;
        var poll = TimeSpan.FromMilliseconds(Math.Clamp(Math.Min(firstFrameTimeout.TotalMilliseconds, frameTimeout.TotalMilliseconds) / 10, 10, 500));
        var startedAt = Stopwatch.GetTimestamp();
        var lastChangeAt = startedAt;
        long lastFrames = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(poll, ct).ConfigureAwait(false);
                var now = Stopwatch.GetTimestamp();
                var frames = Volatile.Read(ref _decodedFrames);
                if (frames != lastFrames) { lastFrames = frames; lastChangeAt = now; }
                var limit = lastFrames > 0 ? frameTimeout : firstFrameTimeout;
                if (Stopwatch.GetElapsedTime(lastChangeAt, now) < limit) continue;
                var seconds = limit.TotalSeconds;
                var reason = lastFrames > 0
                    ? string.Create(System.Globalization.CultureInfo.CurrentCulture, $"Imagem congelada: sem quadro novo há {seconds:0.#} s.")
                    : string.Create(System.Globalization.CultureInfo.CurrentCulture, $"Sem primeiro quadro do vídeo ao vivo após {seconds:0.#} s.");
                if (trip.TrySetResult(reason))
                {
                    var pid = 0; try { pid = process.Id; } catch { }
                    AppLog.Warn($"Vigia de imagem: {reason} Processo FFmpeg {pid} encerrado.");
                    TryKill(process);
                }
                return;
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task PumpStderrAsync(Process process)
    {
        try
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (line.Length == 0) continue;
                Remember(line);
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
                {
                    if (long.TryParse(line[12..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
                        Volatile.Write(ref _positionMs, microseconds / 1000);
                    continue;
                }
                if (line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                {
                    if (long.TryParse(line[12..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
                        Volatile.Write(ref _positionMs, microseconds / 1000);
                    continue;
                }
                if (line.StartsWith("frame=", StringComparison.Ordinal) || line.StartsWith("fps=", StringComparison.Ordinal) || line.StartsWith("bitrate=", StringComparison.Ordinal))
                {
                    var stats = ParseStats(line);
                    if (stats.Frames is { } frames) Volatile.Write(ref _frameCount, frames);
                    if (stats.Fps is { } fps) Volatile.Write(ref _fps, fps);
                    if (stats.BitrateKbps is { } bitrate) Volatile.Write(ref _bitrateKbps, bitrate);
                    continue;
                }
                if (line.StartsWith("progress=", StringComparison.Ordinal)) continue;
                if (line.StartsWith("Output #0", StringComparison.Ordinal)) { _outputSection = true; continue; }
                if (line.Contains("Stream #0:", StringComparison.Ordinal) && line.Contains("Video:", StringComparison.Ordinal))
                {
                    if (_outputSection)
                    {
                        var outputMatch = OutputSize.Match(line);
                        if (outputMatch.Success &&
                            int.TryParse(outputMatch.Groups[1].Value, out var width) &&
                            int.TryParse(outputMatch.Groups[2].Value, out var height))
                            _outputReady.TrySetResult((width, height));
                    }
                    else
                    {
                        var codecMatch = InputCodec.Match(line);
                        if (codecMatch.Success)
                        {
                            _codec = codecMatch.Groups[1].Value;
                            if (_rtspInput && _codec is not ("h264" or "hevc")) _unsupportedCodec = true;
                        }
                        var sizeMatch = OutputSize.Match(line);
                        if (sizeMatch.Success &&
                            int.TryParse(sizeMatch.Groups[1].Value, out var sw) &&
                            int.TryParse(sizeMatch.Groups[2].Value, out var sh))
                        {
                            _sourceWidth = sw; _sourceHeight = sh;
                        }
                    }
                }
            }
        }
        catch (Exception) when (!_outputReady.Task.IsCompleted)
        {
            // O erro real será classificado após a saída do processo.
        }
        finally
        {
            _outputReady.TrySetCanceled();
        }
    }

    private void Remember(string line)
    {
        var safe = CredentialsInUrl.Replace(line, "rtsp://***@").Trim();
        if (safe.Length > 400) safe = safe[..400];
        _recentLines.Add(safe);
        if (_recentLines.Count > 40) _recentLines.RemoveAt(0);
    }

    private async Task PumpStdoutAsync(Process process, CancellationToken ct)
    {
        var (width, height) = await _outputReady.Task.ConfigureAwait(false);
        if (width is <= 0 or > 8192 || height is <= 0 or > 8192 || width % 2 != 0 || height % 2 != 0)
            throw new VideoPipelineException(VideoFailureKind.Other, "Quadro de vídeo inválido ou resolução não suportada.");
        if (_unsupportedCodec)
            throw new VideoPipelineException(VideoFailureKind.Unsupported, "O stream não contém vídeo H.264/H.265 compatível.");
        var stream = process.StandardOutput.BaseStream;
        var frameSize = checked(width * height * 4);
        while (true)
        {
            while (_paused && !ct.IsCancellationRequested) await Task.Delay(20, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var buffer = Frames.GetBackBuffer(frameSize);
            var read = 0;
            while (read < frameSize)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(read, frameSize - read), ct).ConfigureAwait(false);
                if (count == 0) break;
                read += count;
            }
            if (read < frameSize) break;
            Frames.Publish(width, height, _generation);
            Interlocked.Increment(ref _decodedFrames);
            if (!_started)
            {
                _started = true;
                var info = new PlayerStartedInfo(
                    string.IsNullOrEmpty(_codec) ? "VÍDEO" : _codec.ToUpperInvariant(),
                    _sourceWidth > 0 ? _sourceWidth : width,
                    _sourceHeight > 0 ? _sourceHeight : height,
                    _backend);
                try { Started?.Invoke(info); }
                catch (Exception ex) { AppLog.Error("Falha ao processar o primeiro quadro de vídeo.", ex); }
            }
        }
    }

    private VideoPipelineException MapFailure(int exitCode)
    {
        var text = string.Join("\n", _recentLines);
        // Algumas versões do FFmpeg rejeitam opções antes de abrir o RTSP ("Option ... not found").
        // Classificar isso como 404 do DVR confundia o usuário; trate primeiro como falha de configuração.
        if (Regex.IsMatch(text, @"Option .* not found|Option not found|Unrecognized option", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.Other, $"O FFmpeg rejeitou uma opção de linha de comando (código {exitCode}).", exitCode);
        if (Regex.IsMatch(text, @"\b401\b|Unauthorized", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.Authentication, "Autenticação recusada pelo servidor RTSP.", exitCode);
        if (Regex.IsMatch(text, @"\b404\b|Not Found", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.NotFound, "Stream não encontrado no DVR.", exitCode);
        if (Regex.IsMatch(text, @"timed out|Connection timeout|Operation timeout", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.Timeout, "Tempo limite na conexão de vídeo.", exitCode);
        if (Regex.IsMatch(text, @"Connection refused|No route to host|Network is unreachable|Connection reset|Connection closed|Broken pipe", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.Connection, "Não foi possível conectar ao DVR para o vídeo.", exitCode);
        if (Regex.IsMatch(text, @"Error number -(111|138|10061)\b|Connection to tcp://.*failed", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.Connection, "Não foi possível conectar ao DVR para o vídeo.", exitCode);
        if (Regex.IsMatch(text, @"Error number -(110|10060)\b|Connection timeout", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.Timeout, "Tempo limite na conexão de vídeo.", exitCode);
        if (Regex.IsMatch(text, @"Invalid data found|could not find codec parameters|method DESCRIBE failed|Decoder .* not found|Protocol not found|Unsupported codec|Unknown decoder", RegexOptions.IgnoreCase))
            return new VideoPipelineException(VideoFailureKind.Unsupported, "O stream não contém vídeo H.264/H.265 compatível.", exitCode);
        if (exitCode == 0 && !_playback)
            return new VideoPipelineException(VideoFailureKind.Other, "O stream de vídeo foi encerrado.", 0);
        return new VideoPipelineException(VideoFailureKind.Other, $"Falha no pipeline de vídeo (código {exitCode}).", exitCode);
    }

    /// <summary>Extrai frame/fps/bitrate das linhas de estatística/progresso do FFmpeg.</summary>
    public static PlayerStats ParseStats(string line)
    {
        long? frames = null;
        double? fps = null;
        double? bitrate = null;
        var frameMatch = StatFrames.Match(line);
        if (frameMatch.Success && long.TryParse(frameMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frameValue))
            frames = frameValue;
        var fpsMatch = StatFps.Match(line);
        if (fpsMatch.Success && double.TryParse(fpsMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fpsValue))
            fps = fpsValue;
        var bitrateMatch = StatBitrate.Match(line);
        if (bitrateMatch.Success && double.TryParse(bitrateMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var kbps))
            bitrate = bitrateMatch.Groups[2].Value.StartsWith("M", StringComparison.OrdinalIgnoreCase) ? kbps * 1000 : kbps;
        return new PlayerStats(frames, fps, bitrate);
    }

    private void TryKill(Process process)
    {
        if (Interlocked.Exchange(ref _killRequested, 1) != 0) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _paused = false;
        if (_process is { } process)
        {
            TryKill(process);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
    }
}
