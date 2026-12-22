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

public sealed record LiveStreamContext(DeviceSessionManager Manager, Func<long, string?> PasswordProvider, Func<string> FfmpegPath, Func<bool> GpuEnabled);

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

    public int Index { get; }
    public string NumberText => (Index + 1).ToString();

    [ObservableProperty] private bool _isAssigned;
    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private WriteableBitmap? _bitmap;
    public bool ShowNumber => !IsAssigned;
    public bool ShowStatus => IsAssigned && !IsPlaying;
    partial void OnIsAssignedChanged(bool value) { OnPropertyChanged(nameof(ShowNumber)); OnPropertyChanged(nameof(ShowStatus)); }
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(ShowStatus));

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
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(() => StreamLoopAsync(device, binding.Channel, mode, generation, cts));
    }

    public void Stop()
    {
        CancelInternal();
        IsAssigned = false; IsPlaying = false; Title = ""; Status = ""; Details = ""; Bitmap = null;
        _writeBuffer = null; _currentFrames = null; _framesRef = null; _lastVersion = -1; _copyBuffer = null;
    }

    public void CancelStreaming() => CancelInternal();

    private void CancelInternal()
    {
        if (_cts is { } cts)
        {
            _cts = null;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void PostIfCurrent(CancellationTokenSource cts, Action action)
    {
        Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_cts, cts)) action(); });
    }

    private async Task StreamLoopAsync(Device device, ushort channel, QualityMode requestedQuality, long generation, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var quality = requestedQuality;
        var fallback = false;
        uint failures = 0;
        var gpu = _context.GpuEnabled();
        var gpuAttempts = 0;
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
                        PostIfCurrent(cts, () => Status = $"Sem sinal: {message}");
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
                var url = RtspUrls.Live(new System.Net.IPEndPoint(ip, 554), device.Config.Username, password, channel, quality == QualityMode.Hd);
                var frames = new VideoFrameBuffer();
                var useGpu = gpu && OperatingSystem.IsWindows();
                var started = false;
                await using var player = new RtspVideoPlayer(_context.FfmpegPath(), url, useGpu, playback: false, generation: generation);
                player.Started += info =>
                {
                    started = true;
                    PostIfCurrent(cts, () =>
                    {
                        var qualityText = quality.Label();
                        var suffix = fallback ? " (HD indisponível)" : "";
                        IsPlaying = true;
                        Status = $"{info.Codec} · {info.SourceWidth}×{info.SourceHeight} · {qualityText}{suffix} · {info.Backend}";
                        Details = $"{info.SourceWidth}×{info.SourceHeight} · {qualityText}";
                    });
                };
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_cts, cts)) return;
                    _currentFrames = frames; _framesRef = null; _lastVersion = -1; _copyBuffer = null; _writeBuffer = null;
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
                    if (useGpu && !started && gpuAttempts++ == 0 && ex.Kind is VideoFailureKind.Other or VideoFailureKind.Unsupported)
                    {
                        PostIfCurrent(cts, () => { Status = "GPU indisponível; abrindo com CPU…"; IsPlaying = false; Bitmap = null; });
                        continue;
                    }
                    if (quality == QualityMode.Hd && !fallback && ex.SubstreamFallback)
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
    }

    public void Dispose() => CancelInternal();
}
