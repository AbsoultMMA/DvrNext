using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>Ponte local entre a origem do vídeo e o FFmpeg, que também mede quanto chega.</summary>
public interface IVideoRelay : IAsyncDisposable
{
    string Url { get; }
    double SampleKbps();
}

/// <summary>
/// Entrega ao FFmpeg o vídeo de um DvrNext Server. A chave de acesso fica no app: o FFmpeg só recebe um endereço local,
/// que muda a cada abertura e não serve para nada fora deste computador.
/// </summary>
public sealed class ServerVideoRelay : IVideoRelay
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<CancellationToken, Task<HttpResponseMessage>> _open;
    private readonly string _path = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + ".mp4";
    private readonly Task _loop;
    private readonly object _sampleGate = new();
    private HttpResponseMessage? _ready;
    private long _bytes, _sampleBytes, _sampleAt = Stopwatch.GetTimestamp();
    private double _kbps;

    public string Url { get; }

    private ServerVideoRelay(Func<CancellationToken, Task<HttpResponseMessage>> open, HttpResponseMessage first)
    {
        _open = open; _ready = first;
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_path}";
        _loop = Task.Run(AcceptAsync);
    }

    /// <summary>Só volta depois de o servidor começar a enviar; assim o motivo de uma recusa chega à tela.</summary>
    public static async Task<ServerVideoRelay> StartAsync(DeviceDraft config, string password, ushort camera, bool hd, CancellationToken ct)
    {
        var client = ServerClient.For(config, password);
        Task<HttpResponseMessage> Open(CancellationToken token) => client.OpenVideoAsync(camera, hd, token);
        return new ServerVideoRelay(Open, await Open(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Traduz a recusa para o ao vivo: servidor fora do ar ou câmera caída tentam de novo logo, como uma queda do DVR;
    /// câmera não liberada espera mais; senha errada para até alguém corrigir.
    /// </summary>
    public static VideoPipelineException AsVideoFailure(ProtocolException error) => new(error switch
    {
        { Kind: ProtocolErrorKind.Authentication } => VideoFailureKind.Authentication,
        { Kind: ProtocolErrorKind.Timeout } => VideoFailureKind.Timeout,
        { Code: 404 } or { Kind: ProtocolErrorKind.Protocol } => VideoFailureKind.NotFound,
        _ => VideoFailureKind.Connection,
    }, error.Message, inner: error);

    public double SampleKbps()
    {
        lock (_sampleGate)
        {
            var elapsed = Stopwatch.GetElapsedTime(_sampleAt).TotalSeconds;
            if (elapsed < 0.2) return _kbps;
            var bytes = Interlocked.Read(ref _bytes);
            _kbps = (bytes - _sampleBytes) * 8 / 1000d / elapsed;
            _sampleBytes = bytes; _sampleAt = Stopwatch.GetTimestamp();
            return _kbps;
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            // Um por vez: o FFmpeg só volta aqui se a GPU recusar e o app tentar de novo pela CPU.
            while (true)
                using (var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false))
                    try { await ServeAsync(client).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or ProtocolException) { }
        }
        // InvalidOperationException: a ponte foi fechada antes de começar a escutar.
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or SocketException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[64 * 1024]; var length = 0;
        try
        {
            while (!Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                if (length >= 8192) return;
                var read = await stream.ReadAsync(buffer.AsMemory(length, 8192 - length), stop.Token).ConfigureAwait(false);
                if (read == 0) return;
                length += read;
            }
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { return; }
        if (!Encoding.ASCII.GetString(buffer, 0, length).StartsWith($"GET {_path} ", StringComparison.Ordinal)) return;
        stop.CancelAfter(Timeout.InfiniteTimeSpan);
        using var source = Interlocked.Exchange(ref _ready, null) ?? await _open(stop.Token).ConfigureAwait(false);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token).ConfigureAwait(false);
        await using var video = await source.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
        int count;
        while ((count = await video.ReadAsync(buffer, stop.Token).ConfigureAwait(false)) > 0)
        {
            Interlocked.Add(ref _bytes, count);
            await stream.WriteAsync(buffer.AsMemory(0, count), stop.Token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        await _loop.ConfigureAwait(false);
        Interlocked.Exchange(ref _ready, null)?.Dispose();
        _cts.Dispose();
    }
}
