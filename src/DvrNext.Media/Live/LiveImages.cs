using System.Diagnostics;
using System.Threading.Channels;
using DvrNext.Core;

namespace DvrNext.Media.Live;

/// <summary>Uma foto JPEG ou um aviso de estado (Jpeg nulo).</summary>
public sealed record LiveImage(byte[]? Jpeg, string Status = "");

/// <summary>
/// Vídeo ao vivo como sequência de fotos, para a TV que não consegue tocar tantos vídeos juntos ou não abre o formato da
/// câmera. Usa a mesma conexão do <see cref="LiveHub"/> e divide uma conversão entre todas as telas da mesma câmera.
/// </summary>
public sealed class LiveImages(LiveHub hub, Func<string> ffmpegPath, TimeSpan? linger = null) : IAsyncDisposable
{
    /// <summary>Mantém a conversão após a última tela sair, para a troca de tela do rodízio não recriar o FFmpeg.</summary>
    private readonly TimeSpan _linger = linger ?? TimeSpan.FromSeconds(3);
    private readonly object _gate = new();
    private readonly Dictionary<LiveKey, ImageStream> _streams = [];
    private bool _disposed;

    /// <summary>Câmeras convertidas agora.</summary>
    public int Count { get { lock (_gate) return _streams.Count; } }

    public LiveImageSubscription Subscribe(LiveKey key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_streams.TryGetValue(key, out var stream))
            {
                ImageStream? created = null;
                created = new ImageStream(hub.Subscribe(key), ffmpegPath, _linger, () => Expire(key, created!));
                stream = created;
                _streams[key] = stream;
                // O DVR foi alterado ou o servidor está fechando: quem chegar depois começa uma conversão nova.
                // A continuação é registrada uma vez por conversão, e não a cada tela que chega.
                var started = stream;
                _ = started.Completion.ContinueWith(_ => Expire(key, started), TaskScheduler.Default);
            }
            var viewer = new LiveImageSubscription(this, key, stream);
            stream.Add(viewer);
            return viewer;
        }
    }

    internal void Remove(LiveImageSubscription viewer, LiveKey key, ImageStream stream)
    {
        lock (_gate) stream.Remove(viewer);
    }

    /// <summary>Remove a conversão só se ainda for a atual e ninguém tiver entrado durante a espera.</summary>
    private void Expire(LiveKey key, ImageStream stream)
    {
        var stop = false;
        lock (_gate)
        {
            if (_streams.TryGetValue(key, out var current) && ReferenceEquals(current, stream) && stream.ViewerCount == 0)
            {
                _streams.Remove(key); stop = true;
            }
        }
        if (stop) stream.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        ImageStream[] all;
        lock (_gate) { if (_disposed) return; _disposed = true; all = [.. _streams.Values]; _streams.Clear(); }
        foreach (var stream in all) stream.Stop();
        await Task.WhenAll(all.Select(s => s.Completion)).ConfigureAwait(false);
    }
}

/// <summary>Fila de uma tela: guarda só as fotos mais novas, para uma TV lenta ver o agora, e não o atraso.</summary>
public sealed class LiveImageSubscription : IDisposable
{
    private readonly Channel<LiveImage> _queue = System.Threading.Channels.Channel.CreateBounded<LiveImage>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly LiveImages _owner;
    private readonly LiveKey _key;
    private readonly ImageStream _stream;

    internal LiveImageSubscription(LiveImages owner, LiveKey key, ImageStream stream) { _owner = owner; _key = key; _stream = stream; }
    public ChannelReader<LiveImage> Reader => _queue.Reader;
    internal void Push(LiveImage image) => _queue.Writer.TryWrite(image);
    internal void Complete() => _queue.Writer.TryComplete();
    public void Dispose() { Complete(); _owner.Remove(this, _key, _stream); }
}

internal sealed class ImageStream
{
    private readonly object _gate = new();
    private readonly List<LiveImageSubscription> _viewers = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly LiveSubscription _source;
    private readonly Func<string> _ffmpegPath;
    private readonly TimeSpan _linger;
    private readonly Action _expire;
    private CancellationTokenSource? _lingerCts;
    private LiveImage _last = new(null, "Conectando…");
    private bool _ended;

    public ImageStream(LiveSubscription source, Func<string> ffmpegPath, TimeSpan linger, Action expire)
    {
        _source = source; _ffmpegPath = ffmpegPath; _linger = linger; _expire = expire; Completion = Task.Run(RunAsync);
    }
    public Task Completion { get; }
    public int ViewerCount { get { lock (_gate) return _viewers.Count; } }

    public void Add(LiveImageSubscription viewer) { lock (_gate) { _viewers.Add(viewer); CancelLinger(); viewer.Push(_last); if (_ended) viewer.Complete(); } }
    /// <summary>Ao sair a última tela, espera um pouco antes de encerrar, como o vídeo ao vivo faz.</summary>
    public void Remove(LiveImageSubscription viewer)
    {
        lock (_gate)
        {
            if (!_viewers.Remove(viewer) || _viewers.Count > 0) return;
            CancelLinger();
            var linger = _lingerCts = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(_linger, linger.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                lock (_gate) { if (_viewers.Count > 0) return; _lingerCts = null; }
                linger.Dispose();
                _expire();
            });
        }
    }
    public void Stop() { lock (_gate) CancelLinger(); _cts.Cancel(); }
    private void CancelLinger()
    {
        if (_lingerCts is not { } linger) return;
        _lingerCts = null;
        try { linger.Cancel(); } catch (ObjectDisposedException) { }
        linger.Dispose();
    }
    private void Publish(LiveImage image) { lock (_gate) { _last = image; foreach (var viewer in _viewers) viewer.Push(image); } }

    private async Task RunAsync()
    {
        LiveConverter? converter = null;
        try
        {
            await foreach (var message in _source.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                if (message.Chunk is not { } chunk) { Publish(new(null, message.Status)); continue; }
                if (chunk.IsInit)
                {
                    if (converter is not null) await converter.DisposeAsync().ConfigureAwait(false);
                    converter = new LiveConverter(_ffmpegPath(), FfmpegCommands.LiveImages(), async output => { await foreach (var jpeg in JpegFrames.ReadAsync(output).ConfigureAwait(false)) Publish(new(jpeg)); }, ProcessPriorityClass.BelowNormal);
                }
                if (converter is null) continue;
                // Se a conversão morreu, encerra: a página se conecta de novo e começa outra.
                try { await converter.WriteAsync(chunk.Data, _cts.Token).ConfigureAwait(false); }
                catch (IOException) { AppLog.Warn("A conversão de vídeo em imagens parou. " + converter.Error); break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn("Não foi possível converter o vídeo em imagens.", ex); }
        finally
        {
            _source.Dispose();
            if (converter is not null) await converter.DisposeAsync().ConfigureAwait(false);
            lock (_gate) { _ended = true; foreach (var viewer in _viewers) viewer.Complete(); }
        }
    }
}

/// <summary>Um FFmpeg que recebe o vídeo ao vivo do <see cref="LiveHub"/> e devolve outra coisa: fotos ou quadros para análise.</summary>
internal sealed class LiveConverter : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task _reading, _errors;
    private volatile string _error = "";

    public LiveConverter(string ffmpeg, IEnumerable<string> arguments, Func<Stream, Task> read, ProcessPriorityClass? priority = null)
    {
        var info = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        _process = FfmpegProcess.Start(info);
        if (priority is { } nice)
        {
            try { _process.PriorityClass = nice; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
        _reading = Task.Run(async () =>
        {
            try { await read(_process.StandardOutput.BaseStream).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException) { Kill(); }
        });
        _errors = Task.Run(async () => { try { while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line) _error = line.Length > 300 ? line[..300] : line; } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } });
    }

    public string Error => _error;

    public async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        var input = _process.StandardInput.BaseStream;
        await input.WriteAsync(data, ct).ConfigureAwait(false);
        await input.FlushAsync(ct).ConfigureAwait(false);
    }

    private void Kill() { try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } }

    public async ValueTask DisposeAsync()
    {
        Kill();
        await _process.WaitForExitAsync().ConfigureAwait(false);
        await Task.WhenAll(_reading, _errors).ConfigureAwait(false);
        _process.Dispose();
    }
}

/// <summary>Separa as fotos JPEG que chegam emendadas na saída do FFmpeg.</summary>
internal static class JpegFrames
{
    private const int MaxBytes = 8 * 1024 * 1024;

    public static async IAsyncEnumerable<byte[]> ReadAsync(Stream stream)
    {
        var buffer = new byte[256 * 1024]; var used = 0; var searched = 0;
        while (true)
        {
            if (used == buffer.Length) { if (used >= MaxBytes) throw new InvalidDataException("Imagem grande demais."); Array.Resize(ref buffer, used * 2); }
            var read = await stream.ReadAsync(buffer.AsMemory(used)).ConfigureAwait(false);
            if (read == 0) yield break;
            used += read;
            // Dentro da imagem, FF é sempre seguido de 00 ou de um marcador de reinício: FF D9 só aparece no fim.
            while (buffer.AsSpan(searched, used - searched).IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]) is >= 0 and var at)
            {
                var end = searched + at + 2;
                if (buffer[0] == 0xFF && buffer[1] == 0xD8) yield return buffer[..end];
                Buffer.BlockCopy(buffer, end, buffer, 0, used - end);
                used -= end; searched = 0;
            }
            searched = Math.Max(0, used - 1);
        }
    }
}
