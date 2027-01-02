using System.Diagnostics;
using Avalonia.Media;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App.ViewModels;

public sealed record LiveStreamContext(DeviceSessionManager Manager, Func<long, string?> PasswordProvider, Func<string> FfmpegPath, Func<bool> GpuEnabled, int RtspPort = 554, LiveStreamPolicy? Policy = null, Func<long, ushort, bool>? IsRegistered = null, DecoderCache? DecoderCache = null);

public enum LiveSlotConnectionState { Connecting, Live, NoSignal }

/// <summary>Uma posição do mosaico ao vivo. Mantém o decoder próprio, o quadro atual e o estado exibido no tile.</summary>
public sealed partial class LiveSlotViewModel : ObservableObject, IDisposable
{
    private readonly LiveStreamContext _context;
    private CancellationTokenSource? _cts;
    private VideoFrameBuffer? _currentFrames;
    private readonly FrameBitmap _picture = new();
    private volatile RtspVideoPlayer? _player;
    private IVideoRelay? _proxy;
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
    [ObservableProperty] private string _technicalDetails = "";
    [ObservableProperty] private long _frameCount;
    [ObservableProperty] private IImage? _bitmap;
    public bool ShowNumber => !IsAssigned;
    public bool ShowStatus => IsAssigned && !IsPlaying;
    /// <summary>Aviso em linguagem simples sobre o vídeo; o motivo técnico (<see cref="Status"/>) fica na barra de status.</summary>
    public string TileMessage => ConnectionState != LiveSlotConnectionState.NoSignal || Status.StartsWith("HD indisponível", StringComparison.Ordinal) ? "Conectando…"
        : Status.StartsWith("Autenticação recusada", StringComparison.Ordinal) ? "Usuário ou senha recusados\nCorrija em Câmeras"
        : Status.StartsWith("Canal removido", StringComparison.Ordinal) ? "Esta câmera foi removida"
        : Status.Contains("FFmpeg não encontrado", StringComparison.Ordinal) ? "Falta um componente de vídeo\nAvise o T.I."
        : "Sem imagem\nTentando de novo sozinho";
    /// <summary>Vezes em que a imagem caiu desde que a câmera foi aberta nesta posição.</summary>
    public int Drops { get; private set; }
    private long _liveSince;
    public TimeSpan LiveFor => _liveSince == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_liveSince);
    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(TileMessage));
    partial void OnConnectionStateChanged(LiveSlotConnectionState value) => OnPropertyChanged(nameof(TileMessage));
    public bool ShowCameraTitle => ShowCameraName && IsAssigned && !string.IsNullOrWhiteSpace(Title);
    public string LabelTitle => IsCompact
        ? (string.IsNullOrEmpty(_cameraName) ? CameraNameFromTitle(Title) : _cameraName)
        : Title;
    private static string CameraNameFromTitle(string title)
    {
        var separator = title.LastIndexOf(" · ", StringComparison.Ordinal);
        return separator >= 0 ? title[(separator + 3)..] : title;
    }
    public bool CanSavePhoto => IsPlaying && Bitmap is not null;
    /// <summary>Aproximação da imagem neste tile, informada pela tela.</summary>
    [ObservableProperty] private double _zoom = 1;
    public bool IsZoomed => Zoom > 1;
    public string ZoomText => $"Zoom {Zoom:0.0}×";
    partial void OnZoomChanged(double value) { OnPropertyChanged(nameof(IsZoomed)); OnPropertyChanged(nameof(ZoomText)); }
    public event Action<LiveSlotViewModel>? PictureAvailable;
    partial void OnIsAssignedChanged(bool value) { OnPropertyChanged(nameof(ShowNumber)); OnPropertyChanged(nameof(ShowStatus)); OnPropertyChanged(nameof(ShowCameraTitle)); }
    partial void OnTitleChanged(string value) { OnPropertyChanged(nameof(ShowCameraTitle)); OnPropertyChanged(nameof(LabelTitle)); }
    partial void OnIsCompactChanged(bool value) => OnPropertyChanged(nameof(LabelTitle));
    partial void OnShowCameraNameChanged(bool value) => OnPropertyChanged(nameof(ShowCameraTitle));
    partial void OnBitmapChanged(IImage? value) => OnPropertyChanged(nameof(CanSavePhoto));
    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowStatus));
        OnPropertyChanged(nameof(CanSavePhoto));
        if (value) _liveSince = Stopwatch.GetTimestamp();
        else { _liveSince = 0; Drops++; ResetStats(); }
    }

    /// <summary>FPS de decodificação medido/reportado pelo FFmpeg (atualizado pelo timer da janela).</summary>
    public double CurrentFps { get; private set; }
    /// <summary>Bitrate do stream em kbps reportado pelo FFmpeg (atualizado pelo timer da janela).</summary>
    public double CurrentBitrateKbps { get; private set; }
    /// <summary>H.265 decodificado pelo processador, por falta de aceleração para ele.</summary>
    public bool IsHeavyCodec => IsPlaying && _codec == "HEVC" && _backend == "CPU" && !_cpuByChoice;
    public string Codec => _codec;
    public string Backend => _backend;
    public string QualityLabel => _qualityLabel;
    public int SourceWidth => _sourceWidth;
    public int SourceHeight => _sourceHeight;
    /// <summary>Há uma sessão de decodificação ativa para esta posição (inclusive enquanto conecta).</summary>
    public bool IsStreaming => _cts is not null;
    internal int ConsecutiveFailures => Volatile.Read(ref _failures);
    internal int SlowRetryAttempts => Volatile.Read(ref _slowFailures);

    private volatile LiveTarget _target = LiveTarget.Full;
    /// <summary>O secundário desta câmera é H.265: a escolha pelo processador, medida em H.264, não vale.</summary>
    private volatile bool _subIsHevc;
    private bool _cpuByChoice;
    /// <summary>A placa não decodificou o último vídeo desta câmera; não adianta tratar os quadros nela.</summary>
    private volatile bool _decodedOnCpu;
    private volatile TaskCompletionSource _targetChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public LiveTarget Target => _target;

    /// <summary>Informa o tamanho e a leveza que o tile precisa. O vídeo aberto só é trocado se fizer diferença.</summary>
    public void SetTarget(LiveTarget target)
    {
        if (_target == target) return;
        _target = target;
        Interlocked.Exchange(ref _targetChanged!, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    public LiveSlotViewModel(int index, LiveStreamContext context)
    {
        Index = index;
        _context = context;
        IsVisible = index < 4;
    }

    /// <summary>Inicia (ou reinicia) a decodificação desta posição. Deve ser chamado na thread da interface.</summary>
    public void Start(Device device, Binding binding, QualityMode mode, long generation)
    {
        // O novo loop já conta como ativo antes das notificações abaixo, para ninguém ver o tile "parado" no reinício.
        var cts = new CancellationTokenSource();
        CancelInternal(cts);
        // Um aviso atrasado do DVR pode chegar com a janela já fechada; o vídeo ficaria aberto sem dono.
        if (_disposed) { CancelInternal(); return; }
        IsAssigned = true;
        _cameraName = device.Config.Channels.FirstOrDefault(c => c.Number == binding.Channel)?.Name ?? "";
        Title = binding.Title; Status = "Conectando…"; IsPlaying = false; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        ResetFailureLog();
        OnPropertyChanged(nameof(LabelTitle));
        _player = null; _proxy = null; ResetStats();
        _currentFrames = null; _picture.Reset();
        _failures = 0; _slowFailures = 0; Drops = 0;
        _subIsHevc = false; _decodedOnCpu = false;
        OnPropertyChanged(nameof(IsStreaming));
        _ = Task.Run(() => StreamLoopAsync(device, binding.Channel, mode, generation, cts));
    }

    public void Stop()
    {
        CancelInternal();
        _cameraName = ""; IsAssigned = false; IsPlaying = false; Title = ""; Status = ""; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        _player = null; _proxy = null; ResetStats();
        _currentFrames = null; _picture.Reset();
        OnPropertyChanged(nameof(IsStreaming));
    }

    /// <summary>Suspende a decodificação sem perder o vínculo/título: usado para posições fora do layout.</summary>
    public void Suspend()
    {
        if (_cts is null) return;
        CancelInternal();
        IsPlaying = false; Status = ""; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        _player = null; _proxy = null; ResetStats();
        _currentFrames = null; _picture.Reset();
        OnPropertyChanged(nameof(IsStreaming));
    }

    /// <summary>Mantém a câmera vinculada e visível como atribuída, sem iniciar o decoder (posição fora do layout).</summary>
    public void Attach(Binding binding, string status = "Fora do layout.")
    {
        CancelInternal();
        _cameraName = ""; IsAssigned = true; Title = binding.Title; Status = status; IsPlaying = false; Bitmap = null;
        ConnectionState = LiveSlotConnectionState.Connecting;
        ResetSignalLog();
        OnPropertyChanged(nameof(LabelTitle));
        _player = null; _proxy = null; ResetStats();
        _currentFrames = null; _picture.Reset();
        OnPropertyChanged(nameof(IsStreaming));
    }

    public void CancelStreaming() => CancelInternal();

    /// <summary>Copia o quadro exibido na thread da interface. Devolve null quando ainda não há imagem.</summary>
    public PhotoFrame? CapturePhoto()
    {
        return CanSavePhoto ? PhotoCapture.Copy(Bitmap) : null;
    }

    /// <summary>Cancela o loop atual e põe o próximo no lugar numa única troca, para nenhum ficar sem dono.</summary>
    private void CancelInternal(CancellationTokenSource? next = null)
    {
        _player = null;
        _proxy = null;
        if (Interlocked.Exchange(ref _cts, next) is { } cts)
        {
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
                    if (!ReferenceEquals(Interlocked.CompareExchange(ref _cts, null, cts), cts)) return;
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
                        // A situação da câmera aparece na barra do T.I.: usa o texto técnico.
                        var (detail, refused) = _context.Manager.GetFailure(device.Id);
                        if (detail.Length > 0) message = detail;
                        if (refused)
                        {
                            PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = message; LogSignalState(); });
                            return;
                        }
                        PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = $"Sem sinal: {message}"; LogSignalState(); });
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
                        throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
                    }
                    async Task<LiveSession> OpenAsync(LiveSpec spec)
                    {
                        IVideoRelay proxy = device.Config.IsServer
                        ? await OpenServerAsync(device, password, channel, spec.Main, ct).ConfigureAwait(false)
                        : RtspCountingProxy.Start(RtspUrls.Live(new System.Net.IPEndPoint(await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false), _context.RtspPort), device.Config.Username, password, channel, spec.Main));
                        // O RtspVideoPlayer resolve o método (D3D11VA/VAAPI/CUDA/QSV) e tenta CPU de novo em caso de falha.
                        return new LiveSession(spec, proxy, new RtspVideoPlayer(_context.FfmpegPath(), proxy.Url, gpu && !spec.Cpu, playback: false, generation: generation, rtspInput: !device.Config.IsServer, maxWidth: spec.Width, maxHeight: spec.Height,
                            firstFrameTimeout: policy.FirstFrameTimeout, frameTimeout: policy.FrozenFrameTimeout, maxFps: spec.Fps,
                            largeSource: spec.Main, dropOnGpu: !_decodedOnCpu, nv12: spec.Nv12, skipLoopFilter: spec.Rough,
                            decoderCache: _context.DecoderCache));
                    }
                    void ShowInfo(LiveSession shown, PlayerStartedInfo info)
                    {
                        var label = shown.Spec.Main == attemptQuality.IsMainStream() ? attemptQuality.Label() : QualityMode.Sd.Label() + " (modo leve)";
                        var suffix = attemptFallback ? " (fallback SD)" : "";
                        _codec = info.Codec;
                        _sourceWidth = info.SourceWidth;
                        _sourceHeight = info.SourceHeight;
                        _backend = info.Backend;
                        _cpuByChoice = shown.Spec.Cpu;
                        _qualityLabel = $"{label}{suffix}";
                        IsPlaying = true;
                        ConnectionState = LiveSlotConnectionState.Live;
                        Status = $"{info.Codec} · {info.SourceWidth}×{info.SourceHeight} · {label}{suffix} · {info.Backend}";
                        RebuildTechnicalDetails();
                    }
                    var session = await OpenAsync(LiveSpec.For(attemptQuality, _target, _subIsHevc, _decodedOnCpu)).ConfigureAwait(false);
                    try
                    {
                        var player = session.Player;
                        _player = player;
                        var frames = player.Frames;
                        var firstFrame = session.FirstFrame;
                        player.Started += info =>
                        {
                            Interlocked.Exchange(ref _slowFailures, 0);
                            PostIfCurrent(cts, () =>
                            {
                                ShowInfo(session, info);
                                PictureAvailable?.Invoke(this);
                                ResetFailureLogOnLive();
                                LogSignalState();
                            });
                        };
                        await UiDispatch.InvokeAsync(() =>
                        {
                            if (!ReferenceEquals(_cts, cts)) return;
                            Bitmap = null;
                            _currentFrames = frames; _picture.Reset();
                            _proxy = session.Proxy;
                        });
                        if (!ReferenceEquals(_cts, cts)) return;
                        using var healthCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var healthyTask = ResetFailuresAfterHealthyAsync(firstFrame.Task, policy.HealthyResetAfter, healthCts.Token);
                        try
                        {
                            try
                            {
                                session.Run(ct);
                                LiveSpec? refused = null;
                                while (true)
                                {
                                    var changed = _targetChanged.Task;
                                    NoteCodec(session);
                                    var wanted = LiveSpec.For(attemptQuality, _target, _subIsHevc, _decodedOnCpu);
                                    if (session.Info is null || wanted == refused || session.GivesSameImage(wanted))
                                    {
                                        await Task.WhenAny(session.Running, session.Info is null ? firstFrame.Task : changed).ConfigureAwait(false);
                                        if (session.Running.IsCompleted) break;
                                        if (changed.IsCompleted) refused = null; // um novo pedido merece outra tentativa
                                        continue;
                                    }
                                    // Escalona a troca entre as posições: reabrir tudo junto pesaria justo no PC sobrecarregado.
                                    var delay = wanted.IsRicherThan(session.Spec) ? policy.GrowAfter : policy.ShrinkAfter + TimeSpan.FromMilliseconds(400 * Index);
                                    await Task.WhenAny(session.Running, changed, Task.Delay(delay, ct)).ConfigureAwait(false);
                                    if (session.Running.IsCompleted) break;
                                    if (changed.IsCompleted) continue;
                                    ct.ThrowIfCancellationRequested();
                                    // O vídeo novo só entra quando já tem imagem; até lá o atual continua na tela.
                                    LiveSession? next = null;
                                    try
                                    {
                                        next = await OpenAsync(wanted).ConfigureAwait(false);
                                        next.Run(ct);
                                        await Task.WhenAny(next.FirstFrame.Task, next.Running, session.Running, Task.Delay(policy.FirstFrameTimeout, ct)).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (!ct.IsCancellationRequested) { AppLog.Warn("Não foi possível trocar o tamanho do vídeo; o atual continua.", ex); }
                                    if (next?.Info is not { } nextInfo || session.Running.IsCompleted)
                                    {
                                        if (next is not null) await next.DisposeAsync().ConfigureAwait(false);
                                        refused = wanted;
                                        if (session.Running.IsCompleted) break;
                                        continue;
                                    }
                                    var previous = session;
                                    session = next;
                                    await UiDispatch.InvokeAsync(() =>
                                    {
                                        if (!ReferenceEquals(_cts, cts)) return;
                                        _currentFrames = next.Player.Frames; _player = next.Player; _proxy = next.Proxy;
                                        ShowInfo(next, nextInfo);
                                    }).ConfigureAwait(false);
                                    await previous.DisposeAsync().ConfigureAwait(false);
                                }
                                await session.Running.ConfigureAwait(false);
                            }
                            catch (VideoPipelineException ex) when (!ct.IsCancellationRequested && attemptQuality.IsMainStream() && !attemptFallback && ex.SubstreamFallback)
                            {
                                quality = QualityMode.Sd;
                                fallback = true;
                                // O prazo para voltar ao HD conta daqui: num PC lento, a própria tentativa poderia gastá-lo sem o SD abrir.
                                lastMainAttempt = Stopwatch.GetTimestamp();
                                LogFailure("vp|" + ex.Kind + "|" + ex.Message, ex.Message, ex);
                                PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = "HD indisponível; abrindo SD."; LogSignalState(); });
                                continue;
                            }
                            if (ct.IsCancellationRequested) break;
                            var failures = Interlocked.Increment(ref _failures);
                            LogFailure("ended", "O stream de vídeo foi encerrado.");
                            PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = "Sem sinal · reconectando: O stream de vídeo foi encerrado."; LogSignalState(); });
                            await WaitForCommonRetryAsync(failures, policy, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            healthCts.Cancel();
                            await healthyTask.ConfigureAwait(false);
                        }
                    }
                    finally { await session.DisposeAsync().ConfigureAwait(false); }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (VideoPipelineException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    LogFailure("vp|" + ex.Kind + "|" + ex.Message, ex.Message, ex);
                    if (ex.Kind == VideoFailureKind.Authentication)
                    {
                        PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = ex.Message; LogSignalState(); });
                        return;
                    }
                    if (ex.SlowRetry)
                    {
                        if (!StillRegistered(device, channel, cts)) return;
                        await WaitForSlowRetryAsync(cts, policy, ex.Message, ct).ConfigureAwait(false);
                        continue;
                    }
                    var failures = Interlocked.Increment(ref _failures);
                    PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = $"Sem sinal · reconectando: {ex.Message}"; LogSignalState(); });
                    await WaitForCommonRetryAsync(failures, policy, ct).ConfigureAwait(false);
                    continue;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (!StillRegistered(device, channel, cts)) return;
                    var reason = ex is OperationCanceledException ? "Tempo limite ao abrir o vídeo." : ex is MediaException media ? media.Message : FriendlyError.Text(ex);
                    LogFailure(ex.GetType().Name + "|" + reason, reason, ex);
                    await WaitForSlowRetryAsync(cts, policy, reason, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>O que pedir ao DVR e ao FFmpeg para uma posição.</summary>
    internal readonly record struct LiveSpec(bool Main, int Width, int Height, int Fps, bool Cpu = false, bool Nv12 = false, bool Rough = false)
    {
        public static LiveSpec For(QualityMode quality, LiveTarget target, bool subIsHevc = false, bool decodedOnCpu = false)
        {
            if (target.Substream) quality = QualityMode.Sd;
            var (width, height) = quality.MaxDecodeSize();
            var cpu = target.SmallOnCpu && !subIsHevc && !quality.IsMainStream();
            return new LiveSpec(quality.IsMainStream(), Math.Min(width, target.Width), Math.Min(height, target.Height), target.Fps, cpu, target.Compact, Rough: target.Fps > 0 && (cpu || decodedOnCpu));
        }

        public bool IsRicherThan(LiveSpec other) => (Main && !other.Main) || (Main == other.Main && Height > other.Height);
    }

    private void NoteCodec(LiveSession session)
    {
        if (session.Info is not { } info) return;
        if (!session.Spec.Main) _subIsHevc = info.Codec == "HEVC";
        if (!session.Spec.Cpu) _decodedOnCpu = info.Backend == "CPU";
    }

    /// <summary>Uma conexão de vídeo com o decodificador dela.</summary>
    private sealed class LiveSession : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private CancellationTokenSource? _linked;
        private volatile PlayerStartedInfo? _info;
        public LiveSpec Spec { get; }
        public IVideoRelay Proxy { get; }
        public RtspVideoPlayer Player { get; }
        public PlayerStartedInfo? Info => _info;
        public TaskCompletionSource<bool> FirstFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Running { get; private set; } = Task.CompletedTask;

        public LiveSession(LiveSpec spec, IVideoRelay proxy, RtspVideoPlayer player)
        {
            Spec = spec; Proxy = proxy; Player = player;
            player.Started += info => { _info = info; FirstFrame.TrySetResult(true); };
        }

        public void Run(CancellationToken ct)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            Running = Player.RunAsync(_linked.Token);
        }

        /// <summary>Se a câmera já cabe inteira nos dois tamanhos, reabrir não muda a imagem.</summary>
        public bool GivesSameImage(LiveSpec wanted) => wanted.Main == Spec.Main && wanted.Fps == Spec.Fps && wanted.Cpu == Spec.Cpu && wanted.Nv12 == Spec.Nv12 && wanted.Rough == Spec.Rough
            && (wanted == Spec || (_info is { } info && info.SourceWidth <= Math.Min(Spec.Width, wanted.Width) && info.SourceHeight <= Math.Min(Spec.Height, wanted.Height)));

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await Player.DisposeAsync().ConfigureAwait(false);
            try { await Running.ConfigureAwait(false); } catch { }
            await Proxy.DisposeAsync().ConfigureAwait(false);
            _linked?.Dispose();
            _stop.Dispose();
        }
    }

    private static async Task<ServerVideoRelay> OpenServerAsync(Device device, string password, ushort channel, bool hd, CancellationToken ct)
    {
        try { return await ServerVideoRelay.StartAsync(device.Config, password, channel, hd, ct).ConfigureAwait(false); }
        catch (ProtocolException ex) { throw ServerVideoRelay.AsVideoFailure(ex); }
    }

    private bool StillRegistered(Device device, ushort channel, CancellationTokenSource cts)
    {
        if (_context.IsRegistered is null || _context.IsRegistered(device.Id, channel)) return true;
        PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = "Canal removido do cadastro."; LogSignalState(); });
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
        PostIfCurrent(cts, () => { IsPlaying = false; ClearPicture(); ConnectionState = LiveSlotConnectionState.NoSignal; Status = $"{reason} Nova tentativa em {minutes} min."; LogSignalState(); });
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

    /// <summary>Chamado pelo timer da janela na thread da interface. Devolve true só quando há quadro novo para desenhar.</summary>
    public bool PullFrame()
    {
        if (_currentFrames is not { } frames || _picture.Pull(frames) is not { } info) return false;
        if (!ReferenceEquals(Bitmap, _picture.Bitmap)) Bitmap = _picture.Bitmap;
        UpdateLiveStats(info);
        return true;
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

    internal static string FormatBitrate(double kbps) =>
        kbps >= 1000 ? $"{kbps / 1000:0.0} Mbps" : $"{kbps:0} kbps";

    private void ResetStats()
    {
        _lastStatsAt = default;
        _lastStatsVersion = -1;
        CurrentFps = 0;
        CurrentBitrateKbps = 0;
        FrameCount = 0;
        _codec = ""; _backend = ""; _qualityLabel = ""; _sourceWidth = 0; _sourceHeight = 0;
        if (TechnicalDetails.Length != 0) TechnicalDetails = "";
    }

    private volatile bool _disposed;
    public void Dispose()
    {
        _disposed = true;
        CancelInternal();
        Bitmap = null;
        _currentFrames = null;
        _picture.Dispose();
    }

    /// <summary>Solta a imagem exibida e o buffer antigo; chamar na thread da interface.</summary>
    private void ClearPicture()
    {
        Bitmap = null;
        _currentFrames = null;
        _picture.Reset();
    }
}
