using System.Runtime.InteropServices;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App.ViewModels;

public sealed record LiveStreamContext(DeviceSessionManager Manager, Func<long, string?> PasswordProvider, Func<string> FfmpegPath, Func<bool> GpuEnabled, int RtspPort = 554, LiveStreamPolicy? Policy = null, Func<long, ushort, bool>? IsRegistered = null);

public enum LiveSlotConnectionState { Connecting, Live, NoSignal }

/// <summary>Uma posição do mosaico ao vivo. Mantém o decoder próprio, o quadro atual e o estado exibido no tile.</summary>
public sealed partial class LiveSlotViewModel : ObservableObject, IDisposable
{
    private readonly LiveStreamContext _context;
    private CancellationTokenSource? _cts;
    private VideoFrameBuffer? _currentFrames;
    private VideoFrameBuffer? _framesRef;
    private byte[]? _copyBuffer;
    private WriteableBitmap? _writeBuffer;
    private long _lastVersion = -1;
    private volatile RtspVideoPlayer? _player;
    private RtspCountingProxy? _proxy;
    private DateTime _lastStatsAt;
    private long _lastStatsVersion = -1;
    private string _codec = "";
    private string _backend = "";
    private string _qualityLabel = "";
    private string _cameraName = "";
    private int _sourceWidth;
    private int _sourceHeight;
    private int _failures;
    private int _slowFailures;
    private LiveSlotConnectionState? _loggedSignalState;
    private string _loggedSignalStatus = "";
    private string? _lastLoggedFailureKey;
    private int _suppressedFailureLogs;
    private readonly object _failureLogGate = new();

    public int Index { get; }
    public string NumberText => (Index + 1).ToString();

    [ObservableProperty] private bool _isAssigned;
    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private bool _isTvMode;
    [ObservableProperty] private bool _isCompact;
    [ObservableProperty] private bool _showCameraName = true;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isDropTarget;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private LiveSlotConnectionState _connectionState;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private string _liveStats = "";
    [ObservableProperty] private string _technicalDetails = "";
    [ObservableProperty] private long _frameCount;
    [ObservableProperty] private WriteableBitmap? _bitmap;
    public bool ShowNumber => !IsAssigned;
    public bool ShowStatus => IsAssigned && !IsPlaying;
    public bool ShowCameraTitle => ShowCameraName && IsAssigned && !string.IsNullOrWhiteSpace(Title);
    public string LabelTitle => IsCompact
        ? (string.IsNullOrEmpty(_cameraName) ? CameraNameFromTitle(Title) : _cameraName)
        : Title;
    private static string CameraNameFromTitle(string title)
    {
        var separator = title.LastIndexOf(" · ", StringComparison.Ordinal);
        return separator >= 0 ? title[(separator + 3)..] : title;
    }
    public bool CanSavePhoto => IsPlaying && Bitmap is not null && _writeBuffer is not null;
    public event Action<LiveSlotViewModel>? PictureAvailable;
    partial void OnIsAssignedChanged(bool value) { OnPropertyChanged(nameof(ShowNumber)); OnPropertyChanged(nameof(ShowStatus)); OnPropertyChanged(nameof(ShowCameraTitle)); }
    partial void OnTitleChanged(string value) { OnPropertyChanged(nameof(ShowCameraTitle)); OnPropertyChanged(nameof(LabelTitle)); }
    partial void OnIsCompactChanged(bool value) => OnPropertyChanged(nameof(LabelTitle));
    partial void OnShowCameraNameChanged(bool value) => OnPropertyChanged(nameof(ShowCameraTitle));
    partial void OnBitmapChanged(WriteableBitmap? value) => OnPropertyChanged(nameof(CanSavePhoto));
    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowStatus));
        OnPropertyChanged(nameof(CanSavePhoto));
        if (!value) { ResetStats(); }
    }

    /// <summary>FPS de decodificação medido/reportado pelo FFmpeg (atualizado pelo timer da janela).</summary>
    public double CurrentFps { get; private set; }
    /// <summary>Bitrate do stream em kbps reportado pelo FFmpeg (atualizado pelo timer da janela).</summary>
    public double CurrentBitrateKbps { get; private set; }
    public string Codec => _codec;
    public string Backend => _backend;
    public string QualityLabel => _qualityLabel;
    public int SourceWidth => _sourceWidth;
    public int SourceHeight => _sourceHeight;
    /// <summary>Há uma sessão de decodificação ativa para esta posição (inclusive enquanto conecta).</summary>
    public bool IsStreaming => _cts is not null;
    internal int ConsecutiveFailures => Volatile.Read(ref _failures);
    internal int SlowRetryAttempts => Volatile.Read(ref _slowFailures);

    public LiveSlotViewModel(int index, LiveStreamContext context)
    {
        Index = index;
        _context = context;
        IsVisible = index < 4;
    }

    /// <summary>Inicia (ou reinicia) a decodificação desta posição. Deve ser chamado na thread da interface.</summary>
    public void Start(Device device, Binding binding, QualityMode mode, long generation)
    {
        CancelInternal();
        // O novo loop já conta como ativo antes das notificações abaixo, para ninguém ver o tile "parado" no reinício.
        var cts = new CancellationTokenSource();
        _cts = cts;
        IsAssigned = true;
        _cameraName = device.Config.Channels.FirstOrDefault(c => c.Number == binding.Channel)?.Name ?? "";
        Title = binding.Title; Status = "Conectando…"; Details = ""; IsPlaying = false; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        ResetFailureLog();
        OnPropertyChanged(nameof(LabelTitle));
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
        _failures = 0; _slowFailures = 0;
        OnPropertyChanged(nameof(IsStreaming));
        _ = Task.Run(() => StreamLoopAsync(device, binding.Channel, mode, generation, cts));
    }

    public void Stop()
    {
        CancelInternal();
        _cameraName = ""; IsAssigned = false; IsPlaying = false; Title = ""; Status = ""; Details = ""; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
        OnPropertyChanged(nameof(IsStreaming));
    }

    /// <summary>Suspende a decodificação sem perder o vínculo/título: usado para posições fora do layout.</summary>
    public void Suspend()
    {
        if (_cts is null) return;
        CancelInternal();
        IsPlaying = false; Status = ""; Details = ""; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
        OnPropertyChanged(nameof(IsStreaming));
    }

    /// <summary>Mantém a câmera vinculada e visível como atribuída, sem iniciar o decoder (posição fora do layout).</summary>
    public void Attach(Binding binding)
    {
        CancelInternal();
        _cameraName = ""; IsAssigned = true; Title = binding.Title; Status = "Fora do layout."; Details = ""; IsPlaying = false; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        OnPropertyChanged(nameof(LabelTitle));
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
        OnPropertyChanged(nameof(IsStreaming));
    }

    public void CancelStreaming() => CancelInternal();

    /// <summary>Copia o quadro exibido na thread da interface. Devolve null quando ainda não há imagem.</summary>
    public PhotoFrame? CapturePhoto()
    {
        if (!CanSavePhoto || _writeBuffer is null) return null;
        return PhotoCapture.Copy(_writeBuffer);
    }

    private void CancelInternal()
    {
        _player = null;
        _proxy = null;
        if (_cts is { } cts)
        {
            _cts = null;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void PostIfCurrent(CancellationTokenSource cts, Action action)
    {
        UiDispatch.Post(() => { if (ReferenceEquals(_cts, cts)) action(); });
    }

    private async Task StreamLoopAsync(Device device, ushort channel, QualityMode requestedQuality, long generation, CancellationTokenSource cts)
    {
        try { await StreamLoopCoreAsync(device, channel, requestedQuality, generation, cts).ConfigureAwait(false); }
        finally
        {
            try
            {
                await UiDispatch.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_cts, cts)) return;
                    _cts = null;
                    OnPropertyChanged(nameof(IsStreaming));
                    cts.Dispose();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { }
        }
    }

    private async Task StreamLoopCoreAsync(Device device, ushort channel, QualityMode requestedQuality, long generation, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var policy = _context.Policy ?? LiveStreamPolicy.Default;
        var quality = requestedQuality == QualityMode.Auto ? QualityMode.Sd : requestedQuality;
        var fallback = false;
        var gpu = _context.GpuEnabled();
        var lastMainAttempt = 0L;
        Interlocked.Exchange(ref _failures, 0);
        Interlocked.Exchange(ref _slowFailures, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!StillRegistered(device, channel, cts)) return;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var (state, message) = _context.Manager.GetState(device.Id);
                    if (state == DeviceConnectionState.Online) break;
                    if (state is DeviceConnectionState.Error or DeviceConnectionState.Offline)
                    {
                        if (message.StartsWith("Autenticação recusada", StringComparison.Ordinal))
                        {
                            PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = message; LogSignalState(); });
                            return;
                        }
                        PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = $"Sem sinal: {message}"; LogSignalState(); });
                        _context.Manager.Connect(device);
                        var failures = Interlocked.Increment(ref _failures);
                        await WaitForCommonRetryAsync(failures, policy, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        PostIfCurrent(cts, () => { if (Status.Length == 0 || Status == "Conectando…") { Status = "Conectando…"; ConnectionState = LiveSlotConnectionState.Connecting; } });
                        await Task.Delay(policy.DevicePollInterval, ct).ConfigureAwait(false);
                    }
                }
                if (!StillRegistered(device, channel, cts)) return;
                if (fallback && lastMainAttempt != 0 && policy.MainQualityRetryDue(Stopwatch.GetElapsedTime(lastMainAttempt)))
                {
                    quality = requestedQuality;
                    fallback = false;
                }
                var attemptQuality = quality;
                var attemptFallback = fallback;
                if (attemptQuality.IsMainStream()) lastMainAttempt = Stopwatch.GetTimestamp();
                try
                {
                    var password = _context.PasswordProvider(device.Id);
                    if (password is null)
                    {
                        if (!StillRegistered(device, channel, cts)) return;
                        throw new InvalidOperationException("Dispositivo não encontrado no cadastro.");
                    }
                    var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
                    var url = RtspUrls.Live(new System.Net.IPEndPoint(ip, _context.RtspPort), device.Config.Username, password, channel, attemptQuality.IsMainStream());
                    await using var proxy = RtspCountingProxy.Start(url);
                    var (maxWidth, maxHeight) = attemptQuality.MaxDecodeSize();
                    // O RtspVideoPlayer resolve o método (D3D11VA/VAAPI/CUDA/QSV) e tenta CPU de novo em caso de falha.
                    await using var player = new RtspVideoPlayer(_context.FfmpegPath(), proxy.Url, gpu, playback: false, generation: generation, maxWidth: maxWidth, maxHeight: maxHeight,
                        firstFrameTimeout: policy.FirstFrameTimeout, frameTimeout: policy.FrozenFrameTimeout);
                    _player = player;
                    var frames = player.Frames;
                    var firstFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    player.Started += info =>
                    {
                        Interlocked.Exchange(ref _slowFailures, 0);
                        firstFrame.TrySetResult(true);
                        PostIfCurrent(cts, () =>
                        {
                            var qualityText = attemptQuality.Label();
                            var suffix = attemptFallback ? " (fallback SD)" : "";
                            _codec = info.Codec;
                            _sourceWidth = info.SourceWidth;
                            _sourceHeight = info.SourceHeight;
                            _backend = info.Backend;
                            _qualityLabel = $"{qualityText}{suffix}";
                            IsPlaying = true;
                            ConnectionState = LiveSlotConnectionState.Live;
                            Status = $"{info.Codec} · {info.SourceWidth}×{info.SourceHeight} · {qualityText}{suffix} · {info.Backend}";
                            Details = $"{info.SourceWidth}×{info.SourceHeight} · {qualityText}{suffix} · {info.Backend}";
                            RebuildTechnicalDetails();
                            PictureAvailable?.Invoke(this);
                            ResetFailureLogOnLive();
                            LogSignalState();
                        });
                    };
                    await UiDispatch.InvokeAsync(() =>
                    {
                        if (!ReferenceEquals(_cts, cts)) return;
                        _currentFrames = frames; _framesRef = null; _lastVersion = -1; _copyBuffer = null; _writeBuffer = null;
                        _proxy = proxy;
                    });
                    if (!ReferenceEquals(_cts, cts)) return;
                    using var healthCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var healthyTask = ResetFailuresAfterHealthyAsync(firstFrame.Task, policy.HealthyResetAfter, healthCts.Token);
                    try
                    {
                        try
                        {
                            await player.RunAsync(ct).ConfigureAwait(false);
                        }
                        catch (VideoPipelineException ex) when (!ct.IsCancellationRequested && attemptQuality.IsMainStream() && !attemptFallback && ex.SubstreamFallback)
                        {
                            quality = QualityMode.Sd;
                            fallback = true;
                            LogFailure("vp|" + ex.Kind + "|" + ex.Message, ex.Message, ex);
                            PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = "HD indisponível; abrindo SD."; LogSignalState(); });
                            continue;
                        }
                        if (ct.IsCancellationRequested) break;
                        var failures = Interlocked.Increment(ref _failures);
                        LogFailure("ended", "O stream de vídeo foi encerrado.");
                        PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = "Sem sinal · reconectando: O stream de vídeo foi encerrado."; LogSignalState(); });
                        await WaitForCommonRetryAsync(failures, policy, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        healthCts.Cancel();
                        await healthyTask.ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (VideoPipelineException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    LogFailure("vp|" + ex.Kind + "|" + ex.Message, ex.Message, ex);
                    if (ex.Kind == VideoFailureKind.Authentication)
                    {
                        PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = ex.Message; LogSignalState(); });
                        return;
                    }
                    if (ex.SlowRetry)
                    {
                        if (!StillRegistered(device, channel, cts)) return;
                        await WaitForSlowRetryAsync(cts, policy, ex.Message, ct).ConfigureAwait(false);
                        continue;
                    }
                    var failures = Interlocked.Increment(ref _failures);
                    PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = $"Sem sinal · reconectando: {ex.Message}"; LogSignalState(); });
                    await WaitForCommonRetryAsync(failures, policy, ct).ConfigureAwait(false);
                    continue;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (!StillRegistered(device, channel, cts)) return;
                    var reason = ex is OperationCanceledException ? "Tempo limite ao abrir o vídeo." : ex is MediaException media ? media.Message : DeviceSessionManager.Friendly(ex);
                    LogFailure(ex.GetType().Name + "|" + reason, reason, ex);
                    await WaitForSlowRetryAsync(cts, policy, reason, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private bool StillRegistered(Device device, ushort channel, CancellationTokenSource cts)
    {
        if (_context.IsRegistered is null || _context.IsRegistered(device.Id, channel)) return true;
        PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = "Canal removido do cadastro."; LogSignalState(); });
        return false;
    }

    private void ResetSignalLog()
    {
        _loggedSignalState = null;
        _loggedSignalStatus = "";
    }

    /// <summary>Registra somente mudanças reais de estado/imagem da câmera, não cada tentativa de reconexão.</summary>
    private void LogSignalState()
    {
        if (!IsAssigned || ConnectionState == LiveSlotConnectionState.Connecting || Status.Length == 0)
        {
            ResetSignalLog();
            return;
        }
        if (_loggedSignalState == ConnectionState && _loggedSignalStatus == Status) return;
        _loggedSignalState = ConnectionState;
        _loggedSignalStatus = Status;
        var label = Title.Length > 0 ? Title : $"posição {Index + 1}";
        AppLog.Info($"Câmera '{label}' (posição {Index + 1}): {(ConnectionState == LiveSlotConnectionState.Live ? "com imagem" : "sem imagem")} — {Status}");
    }

    private void ResetFailureLog()
    {
        lock (_failureLogGate) { _lastLoggedFailureKey = null; _suppressedFailureLogs = 0; }
    }

    private void ResetFailureLogOnLive()
    {
        lock (_failureLogGate) { _lastLoggedFailureKey = null; _suppressedFailureLogs = 0; }
    }

    /// <summary>Guarda a primeira falha de vídeo e só registra de novo quando o motivo muda; repetições são contadas.</summary>
    private void LogFailure(string key, string message, Exception? exception = null)
    {
        lock (_failureLogGate)
        {
            if (_lastLoggedFailureKey == key) { _suppressedFailureLogs++; return; }
            var repeats = _suppressedFailureLogs;
            _lastLoggedFailureKey = key;
            _suppressedFailureLogs = 0;
            var label = Title.Length > 0 ? Title : $"posição {Index + 1}";
            var suffix = repeats > 0 ? $" (falha anterior repetida {repeats} vez(es) sem mudança)" : "";
            if (exception is not null) AppLog.Warn($"Falha de vídeo (FFmpeg) em '{label}': {message}{suffix}", exception);
            else AppLog.Warn($"Falha de vídeo (FFmpeg) em '{label}': {message}{suffix}");
        }
    }

    private static async Task WaitForCommonRetryAsync(int failures, LiveStreamPolicy policy, CancellationToken ct)
    {
        var delay = policy.FailureRetryDelay((uint)Math.Max(1, failures));
        await Task.Delay(policy.AddJitter(delay), ct).ConfigureAwait(false);
    }

    private async Task WaitForSlowRetryAsync(CancellationTokenSource cts, LiveStreamPolicy policy, string reason, CancellationToken ct)
    {
        var slowFailures = Interlocked.Increment(ref _slowFailures);
        Interlocked.Increment(ref _failures);
        var baseDelay = policy.SlowRetryDelay(slowFailures);
        var minutes = Math.Max(1, (int)Math.Round(baseDelay.TotalMinutes, MidpointRounding.AwayFromZero));
        PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; ConnectionState = LiveSlotConnectionState.NoSignal; Status = $"{reason} Nova tentativa em {minutes} min."; LogSignalState(); });
        await Task.Delay(policy.AddJitter(baseDelay), ct).ConfigureAwait(false);
    }

    private async Task ResetFailuresAfterHealthyAsync(Task firstFrame, TimeSpan healthyAfter, CancellationToken ct)
    {
        try
        {
            await firstFrame.WaitAsync(ct).ConfigureAwait(false);
            if (healthyAfter > TimeSpan.Zero) await Task.Delay(healthyAfter, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        Interlocked.Exchange(ref _failures, 0);
        Interlocked.Exchange(ref _slowFailures, 0);
    }

    /// <summary>Chamado pelo timer da janela na thread da interface: copia o quadro mais recente para o bitmap exibido.</summary>
    public void PullFrame()
    {
        var frames = _currentFrames;
        if (frames is null) return;
        if (!ReferenceEquals(frames, _framesRef)) { _framesRef = frames; _lastVersion = -1; _copyBuffer = null; _writeBuffer = null; }
        var info = frames.Peek();
        if (info is not { } meta || meta.Version == _lastVersion) return;
        if (_copyBuffer is null || _copyBuffer.Length < meta.ByteCount) _copyBuffer = new byte[meta.ByteCount];
        if (!frames.CopyLatest(_copyBuffer, out var copied)) return;
        if (_writeBuffer is null || _writeBuffer.PixelSize.Width != copied.Width || _writeBuffer.PixelSize.Height != copied.Height)
            _writeBuffer = new WriteableBitmap(new PixelSize(copied.Width, copied.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var locked = _writeBuffer.Lock())
        {
            var rowBytes = copied.Width * 4;
            if (locked.RowBytes == rowBytes) Marshal.Copy(_copyBuffer, 0, locked.Address, rowBytes * copied.Height);
            else for (var y = 0; y < copied.Height; y++) Marshal.Copy(_copyBuffer, y * rowBytes, locked.Address + y * locked.RowBytes, rowBytes);
        }
        _lastVersion = copied.Version;
        if (!ReferenceEquals(Bitmap, _writeBuffer)) Bitmap = _writeBuffer;
        UpdateLiveStats(meta);
    }

    private void UpdateLiveStats(FrameInfo meta)
    {
        if (!IsPlaying) { ResetStats(); return; }
        var now = DateTime.UtcNow;
        if (_lastStatsAt == default)
        {
            _lastStatsAt = now; _lastStatsVersion = meta.Version;
            return;
        }
        var elapsed = (now - _lastStatsAt).TotalSeconds;
        if (elapsed < 0.4) return;
        var player = _player;
        var fps = player?.Fps ?? 0;
        var kbps = _proxy is { } proxy ? proxy.SampleKbps() : player?.BitrateKbps ?? 0;
        if (fps <= 0.01)
        {
            var delta = meta.Version - _lastStatsVersion;
            if (delta > 0) fps = delta / elapsed;
        }
        _lastStatsAt = now; _lastStatsVersion = meta.Version;
        CurrentFps = Math.Max(0, fps);
        CurrentBitrateKbps = Math.Max(0, kbps);
        FrameCount = player?.DecodedFrames ?? meta.Version;
        var parts = new List<string>(2);
        if (CurrentFps > 0.05) parts.Add($"{CurrentFps:0.#} fps");
        if (CurrentBitrateKbps > 1) parts.Add(FormatBitrate(CurrentBitrateKbps));
        LiveStats = parts.Count > 0 ? string.Join(" · ", parts) : $"{meta.Width}×{meta.Height}";
        RebuildTechnicalDetails();
    }

    private void RebuildTechnicalDetails()
    {
        if (!IsPlaying) { TechnicalDetails = ""; return; }
        var parts = new List<string>(7);
        if (_codec.Length > 0) parts.Add(_codec);
        if (_sourceWidth > 0 && _sourceHeight > 0) parts.Add($"{_sourceWidth}×{_sourceHeight}");
        if (_qualityLabel.Length > 0) parts.Add(_qualityLabel);
        if (_backend.Length > 0) parts.Add(_backend);
        if (CurrentFps > 0.05) parts.Add($"{CurrentFps:0.#} fps");
        if (CurrentBitrateKbps > 1) parts.Add(FormatBitrate(CurrentBitrateKbps));
        if (FrameCount > 0) parts.Add($"{FrameCount} quadros");
        TechnicalDetails = string.Join(" · ", parts);
    }

    private static string FormatBitrate(double kbps) =>
        kbps >= 1000 ? $"{kbps / 1000:0.0} Mbps" : $"{kbps:0} kbps";

    private void ResetStats()
    {
        _lastStatsAt = default;
        _lastStatsVersion = -1;
        CurrentFps = 0;
        CurrentBitrateKbps = 0;
        FrameCount = 0;
        _codec = ""; _backend = ""; _qualityLabel = ""; _sourceWidth = 0; _sourceHeight = 0;
        if (LiveStats.Length != 0) LiveStats = "";
        if (TechnicalDetails.Length != 0) TechnicalDetails = "";
    }

    public void Dispose() => CancelInternal();
}
