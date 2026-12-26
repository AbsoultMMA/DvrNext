using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace FakeDvr;

/// <summary>Executa o FFmpeg lendo quadros BGRA sintéticos e entrega unidades de acesso H.264 Annex B.</summary>
public sealed class FakeH264Stream : IAsyncDisposable
{
    public const int FrameRate = 15;
    /// <summary>Tamanho do vídeo principal; com --full-hd, a imagem sintética é ampliada antes de codificar.</summary>
    public static (int Width, int Height)? MainSize { get; set; }
    private readonly Process _process;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<byte[][]> _frames = Channel.CreateBounded<byte[][]>(new BoundedChannelOptions(6)
    {
        SingleWriter = true,
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
    });
    private readonly TaskCompletionSource _headersReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _feedTask;
    private readonly Task _readTask;
    private readonly Task _errorTask;
    private readonly object _errorGate = new();
    private readonly StringBuilder _errors = new();
    private byte[] _sps = [];
    private byte[] _pps = [];

    public byte[] Sps => _sps;
    public byte[] Pps => _pps;
    public ChannelReader<byte[][]> Frames => _frames.Reader;

    private FakeH264Stream(Process process, int channel, int width, int height)
    {
        _process = process;
        _feedTask = Task.Run(() => FeedAsync(channel, width, height));
        _readTask = Task.Run(ReadAsync);
        _errorTask = Task.Run(DrainErrorsAsync);
    }

    /// <summary>Codificador H.264 disponível no FFmpeg: libx264 ou, no build LGPL que acompanha o projeto, libopenh264.</summary>
    public static async Task<string?> FindEncoderAsync(string ffmpegPath, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo { FileName = ffmpegPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        info.ArgumentList.Add("-hide_banner"); info.ArgumentList.Add("-encoders");
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        if (started is null) return null;
        using var process = started;
        var errors = process.StandardError.ReadToEndAsync(ct);
        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await errors.ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return new[] { "libx264", "libopenh264" }.FirstOrDefault(name => output.Contains($" {name} ", StringComparison.Ordinal));
    }

    private static string? _encoder;

    private static async Task<string[]> EncoderArgumentsAsync(string ffmpegPath, CancellationToken ct)
    {
        _encoder ??= await FindEncoderAsync(ffmpegPath, ct).ConfigureAwait(false);
        return _encoder switch
        {
            "libx264" => ["-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-profile:v", "baseline", "-keyint_min", (FrameRate * 2).ToString(), "-sc_threshold", "0"],
            "libopenh264" => ["-c:v", "libopenh264"],
            _ => throw new InvalidOperationException("O FFmpeg do FakeDvr não foi encontrado ou não tem libx264 nem libopenh264."),
        };
    }

    public static async Task<FakeH264Stream> StartAsync(int channel, int subtype, string ffmpegPath, CancellationToken ct)
    {
        var width = subtype == 0 ? 640 : 320;
        var height = subtype == 0 ? 360 : 180;
        var enlarged = subtype == 0 ? MainSize : null;
        var bitrate = enlarged is not null ? 4000 : subtype == 0 ? 900 : 350;
        var start = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        string[] arguments =
        [
            "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{width}x{height}", "-r", FrameRate.ToString(),
            "-i", "pipe:0",
            "-an", .. enlarged is { } big ? new[] { "-vf", $"scale={big.Width}:{big.Height}:flags=fast_bilinear" } : [], .. await EncoderArgumentsAsync(ffmpegPath, ct).ConfigureAwait(false),
            "-pix_fmt", "yuv420p", "-g", (FrameRate * 2).ToString(),
            "-b:v", $"{bitrate}k", "-maxrate", $"{bitrate}k", "-bufsize", $"{bitrate * 2}k",
            "-bsf:v", "h264_metadata=aud=insert",
            "-f", "h264", "pipe:1",
        ];
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("Não foi possível iniciar o FFmpeg do FakeDvr.");
        var result = new FakeH264Stream(process, channel, width, height);
        try
        {
            await result._headersReady.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task FeedAsync(int channel, int width, int height)
    {
        var ct = _cts.Token;
        var video = new SyntheticVideo(channel, width, height, FrameRate, Environment.TickCount ^ (channel * 73856093));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var stdin = _process.StandardInput.BaseStream;
            var frame = 0;
            while (!ct.IsCancellationRequested)
            {
                var due = frame * 1000.0 / FrameRate;
                var wait = due - stopwatch.Elapsed.TotalMilliseconds;
                if (wait > 1) await Task.Delay((int)wait, ct).ConfigureAwait(false);
                if (_process.HasExited) break;
                var buffer = video.Render(frame);
                await stdin.WriteAsync(buffer, ct).ConfigureAwait(false);
                await stdin.FlushAsync(ct).ConfigureAwait(false);
                frame++;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            try { _process.StandardInput.Close(); } catch { }
        }
    }

    private async Task ReadAsync()
    {
        var ct = _cts.Token;
        var current = new List<byte[]>();
        try
        {
            var stdout = _process.StandardOutput.BaseStream;
            var readBuffer = new byte[64 * 1024];
            var nal = new List<byte>(4096);
            var zeros = 0;
            var inNal = false;
            int count;
            while ((count = await stdout.ReadAsync(readBuffer, ct).ConfigureAwait(false)) > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    var b = readBuffer[i];
                    if (b == 0) { zeros++; continue; }
                    if (b == 1 && zeros >= 2)
                    {
                        if (inNal && nal.Count > 0) HandleNal(nal.ToArray(), current);
                        nal.Clear(); inNal = true; zeros = 0; continue;
                    }
                    if (inNal)
                    {
                        if (zeros > 0) { for (var z = 0; z < zeros; z++) nal.Add(0); zeros = 0; }
                        nal.Add(b);
                    }
                    else zeros = 0;
                }
            }
            if (inNal && nal.Count > 0) HandleNal(nal.ToArray(), current);
            if (current.Count > 0) Emit(current);
            _headersReady.TrySetException(new InvalidOperationException("O FFmpeg do FakeDvr encerrou antes de gerar SPS/PPS."));
        }
        catch (OperationCanceledException) { _headersReady.TrySetCanceled(); }
        catch (Exception ex) { _headersReady.TrySetException(ex); }
        finally
        {
            if (current.Count > 0) Emit(current);
            _frames.Writer.TryComplete();
        }
    }

    private void HandleNal(byte[] nal, List<byte[]> current)
    {
        var type = nal[0] & 0x1F;
        if (type == 9)
        {
            if (current.Count > 0) Emit(current);
            return;
        }
        if (type == 7) _sps = nal;
        else if (type == 8) _pps = nal;
        if (type is 6 or 7 or 8 or 1 or 5) current.Add(nal);
        if (_sps.Length > 0 && _pps.Length > 0) _headersReady.TrySetResult();
    }

    private void Emit(List<byte[]> current)
    {
        var accessUnit = current.ToArray();
        current.Clear();
        _frames.Writer.TryWrite(accessUnit);
    }

    private async Task DrainErrorsAsync()
    {
        try
        {
            string? line;
            while ((line = await _process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (line.Length == 0) continue;
                lock (_errorGate)
                {
                    if (_errors.Length < 4000) _errors.AppendLine(line);
                }
            }
        }
        catch { }
    }

    public string ErrorText
    {
        get { lock (_errorGate) return _errors.ToString(); }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
        try { await Task.WhenAll(_feedTask, _readTask, _errorTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        _process.Dispose();
        _cts.Dispose();
    }
}
