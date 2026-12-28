using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>
/// Entrega ao FFmpeg uma gravação que está num DvrNext Server, com busca dentro do arquivo. Como no ao vivo, a chave de
/// acesso fica no app e o FFmpeg só conhece um endereço local de uso único.
/// </summary>
public sealed partial class ServerFileRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string?, CancellationToken, Task<HttpResponseMessage>> _open;
    private readonly string _path = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + ".mp4";
    private readonly Task _loop;
    private volatile ProtocolException? _failure;
    private long _attempt;

    public string Url { get; }
    /// <summary>Motivo dado pelo servidor quando o arquivo não abriu.</summary>
    public ProtocolException? Failure => _failure;

    [GeneratedRegex(@"\r\nRange: *(bytes=\d{1,18}-\d{0,18})\r\n", RegexOptions.IgnoreCase)] private static partial Regex RangeHeader();

    public ServerFileRelay(DeviceDraft config, string password, ushort camera, DateTime start)
    {
        var client = ServerClient.For(config, password);
        _open = (range, ct) => client.OpenRecordingAsync(camera, start, range, ct);
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_path}";
        _loop = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        var serving = new List<Task>();
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                serving.RemoveAll(t => t.IsCompleted);
                // Ao mudar de posição, o FFmpeg abre a conexão nova antes de fechar a antiga.
                serving.Add(Task.Run(async () =>
                {
                    using (client)
                        try { await ServeAsync(client).ConfigureAwait(false); }
                        catch (ProtocolException) { }
                        catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or OperationCanceledException) { }
                }));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or SocketException) { }
        await Task.WhenAll(serving).ConfigureAwait(false);
    }

    private async Task ServeAsync(TcpClient client)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        var buffer = new byte[64 * 1024]; var length = 0; var request = "";
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            while (!request.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                if (length >= 8192) return;
                var read = await stream.ReadAsync(buffer.AsMemory(length, 8192 - length), limit.Token).ConfigureAwait(false);
                if (read == 0) return;
                length += read;
                request = Encoding.ASCII.GetString(buffer, 0, length);
            }
        }
        if (!request.StartsWith($"GET {_path} ", StringComparison.Ordinal)) return;
        var range = RangeHeader().Match(request) is { Success: true } match ? match.Groups[1].Value : null;
        using var source = await OpenAsync(range).ConfigureAwait(false);
        var head = new StringBuilder(source.StatusCode == HttpStatusCode.PartialContent ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        head.Append("Content-Type: video/mp4\r\nAccept-Ranges: bytes\r\nConnection: close\r\n");
        if (source.Content.Headers.ContentLength is { } size) head.Append(CultureInfo.InvariantCulture, $"Content-Length: {size}\r\n");
        if (source.Content.Headers.ContentRange is { } part) head.Append(CultureInfo.InvariantCulture, $"Content-Range: {part}\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.Append("\r\n").ToString()), _cts.Token).ConfigureAwait(false);
        await using var video = await source.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
        await video.CopyToAsync(stream, _cts.Token).ConfigureAwait(false);
    }

    /// <summary>Abre a gravação e guarda o motivo da recusa só enquanto esta for a tentativa mais recente.</summary>
    private async Task<HttpResponseMessage> OpenAsync(string? range)
    {
        var attempt = Interlocked.Increment(ref _attempt);
        try
        {
            var source = await _open(range, _cts.Token).ConfigureAwait(false);
            if (attempt == Volatile.Read(ref _attempt)) _failure = null;
            return source;
        }
        catch (ProtocolException ex)
        {
            if (attempt == Volatile.Read(ref _attempt)) _failure = ex;
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        await _loop.ConfigureAwait(false);
        _cts.Dispose();
    }
}
