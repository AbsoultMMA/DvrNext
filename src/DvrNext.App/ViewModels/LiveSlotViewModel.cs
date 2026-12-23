using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App.ViewModels;

public sealed record LiveStreamContext(DeviceSessionManager Manager, Func<long, string?> PasswordProvider, Func<string> FfmpegPath, Func<bool> GpuEnabled, int RtspPort = 554);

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
    private int _sourceWidth;
    private int _sourceHeight;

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
    public bool CanSavePhoto => IsPlaying && Bitmap is not null && _writeBuffer is not null;
    partial void OnIsAssignedChanged(bool value) { OnPropertyChanged(nameof(ShowNumber)); OnPropertyChanged(nameof(ShowStatus)); OnPropertyChanged(nameof(ShowCameraTitle)); }
    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(ShowCameraTitle));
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
        IsAssigned = true;
        Title = binding.Title; Status = "Conectando…"; Details = ""; IsPlaying = false; Bitmap = null;
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(() => StreamLoopAsync(device, binding.Channel, mode, generation, cts));
    }

    public void Stop()
    {
        CancelInternal();
        IsAssigned = false; IsPlaying = false; Title = ""; Status = ""; Details = ""; Bitmap = null;
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
    }

    /// <summary>Suspende a decodificação sem perder o vínculo/título: usado para posições fora do layout.</summary>
    public void Suspend()
    {
        if (_cts is null) return;
        CancelInternal();
        IsPlaying = false; Status = ""; Details = ""; Bitmap = null;
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
    }

    /// <summary>Mantém a câmera vinculada e visível como atribuída, sem iniciar o decoder (posição fora do layout).</summary>
    public void Attach(Binding binding)
    {
        CancelInternal();
        IsAssigned = true; Title = binding.Title; Status = "Fora do layout."; Details = ""; IsPlaying = false; Bitmap = null;
        _player = null; _proxy = null; ResetStats();
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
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
        var ct = cts.Token;
        var quality = requestedQuality == QualityMode.Auto ? QualityMode.Sd : requestedQuality;
        var fallback = false;
        uint failures = 0;
        var gpu = _context.GpuEnabled();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var (state, message) = _context.Manager.GetState(device.Id);
                    if (state == DeviceConnectionState.Online) break;
                    if (state is DeviceConnectionState.Error or DeviceConnectionState.Offline)
                    {
                        failures++;
                        var authenticationRefused = message.StartsWith("Autenticação recusada", StringComparison.Ordinal);
                        PostIfCurrent(cts, () => Status = authenticationRefused ? message : $"Sem sinal: {message}");
                        _context.Manager.Connect(device);
                        await Task.Delay(Mosaic.RetryDelay(failures), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        PostIfCurrent(cts, () => { if (Status.Length == 0 || Status == "Conectando…") Status = "Conectando…"; });
                        await Task.Delay(80, ct).ConfigureAwait(false);
                    }
                }
                var password = _context.PasswordProvider(device.Id) ?? throw new InvalidOperationException("Dispositivo não encontrado no cadastro.");
                var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
                var url = RtspUrls.Live(new System.Net.IPEndPoint(ip, _context.RtspPort), device.Config.Username, password, channel, quality.IsMainStream());
                await using var proxy = RtspCountingProxy.Start(url);
                var (maxWidth, maxHeight) = quality.MaxDecodeSize();
                // O RtspVideoPlayer resolve o método (D3D11VA/VAAPI/CUDA/QSV) e tenta CPU de novo em caso de falha.
                var useGpu = gpu;
                await using var player = new RtspVideoPlayer(_context.FfmpegPath(), proxy.Url, useGpu, playback: false, generation: generation, maxWidth: maxWidth, maxHeight: maxHeight);
                _player = player;
                var frames = player.Frames;
                player.Started += info =>
                {
                    PostIfCurrent(cts, () =>
                    {
                        var qualityText = quality.Label();
                        var suffix = fallback ? " (fallback SD)" : "";
                        _codec = info.Codec;
                        _sourceWidth = info.SourceWidth;
                        _sourceHeight = info.SourceHeight;
                        _backend = info.Backend;
                        _qualityLabel = $"{qualityText}{suffix}";
                        IsPlaying = true;
                        Status = $"{info.Codec} · {info.SourceWidth}×{info.SourceHeight} · {qualityText}{suffix} · {info.Backend}";
                        Details = $"{info.SourceWidth}×{info.SourceHeight} · {qualityText}{suffix} · {info.Backend}";
                        RebuildTechnicalDetails();
                    });
                };
                await UiDispatch.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_cts, cts)) return;
                    _currentFrames = frames; _framesRef = null; _lastVersion = -1; _copyBuffer = null; _writeBuffer = null;
                    _proxy = proxy;
                });
                if (!ReferenceEquals(_cts, cts)) return;
                try
                {
                    await player.RunAsync(ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) break;
                    failures++;
                    PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; Status = "Sem sinal · reconectando: O stream de vídeo foi encerrado."; });
                }
                catch (VideoPipelineException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (quality.IsMainStream() && !fallback && ex.SubstreamFallback)
                    {
                        quality = QualityMode.Sd; fallback = true;
                        PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; Status = "HD indisponível; abrindo SD."; });
                        continue;
                    }
                    if (ex.Retryable)
                    {
                        failures++;
                        PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; Status = $"Sem sinal · reconectando: {ex.Message}"; });
                        await Task.Delay(Mosaic.RetryDelay(failures), ct).ConfigureAwait(false);
                        continue;
                    }
                    PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; Status = $"Vídeo indisponível: {ex.Message}"; });
                    break;
                }
                failures++;
                PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; Status = "Sem sinal · reconectando: O stream de vídeo foi encerrado."; });
                await Task.Delay(Mosaic.RetryDelay(failures), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PostIfCurrent(cts, () => { IsPlaying = false; Bitmap = null; Details = ""; Status = $"Vídeo indisponível: {DeviceSessionManager.Friendly(ex)}"; });
        }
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
