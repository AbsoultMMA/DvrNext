using System.Net;
using System.Net.Sockets;
using System.Text;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>
/// Proxy RTSP local que acrescenta "Scale" ao PLAY, como o rtsp_speed.rs do SIMNeo.
/// Permite que o DVR entregue gravações em 2×, 4×, 8× e 16× sem alterar o RTP nem a autenticação.
/// </summary>
public sealed class RtspSpeedProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _upstream;
    private readonly int _speed;
    private readonly RtspCredentials? _credentials;
    private readonly string _localBase;
    private readonly string _upstreamBase;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly object _connectionsGate = new();
    private readonly List<Task> _connections = [];

    public IPEndPoint LocalEndpoint { get; }
    public int Speed => _speed;

    private RtspSpeedProxy(TcpListener listener, IPEndPoint upstream, int speed, RtspCredentials? credentials)
    {
        _listener = listener;
        _upstream = upstream;
        _speed = speed;
        _credentials = credentials;
        LocalEndpoint = (IPEndPoint)listener.LocalEndpoint;
        _localBase = $"rtsp://{LocalEndpoint}";
        _upstreamBase = $"rtsp://{_upstream}";
        _acceptLoop = AcceptLoopAsync();
    }

    public static RtspSpeedProxy Start(IPEndPoint upstream, int speed, string? username = null, string? password = null)
    {
        // 1 = sem Scale; serve para autenticar o DVR sem a senha na URL local do FFmpeg.
        if (speed is not (1 or 2 or 4 or 8 or 16))
            throw new ArgumentOutOfRangeException(nameof(speed), "Velocidade inválida.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new RtspSpeedProxy(listener, upstream, speed, RtspCredentials.From(username, password));
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) { continue; }
            var task = HandleAsync(client, _cts.Token);
            lock (_connectionsGate)
            {
                _connections.RemoveAll(t => t.IsCompleted);
                _connections.Add(task);
            }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var server = new TcpClient(_upstream.AddressFamily);
                try { await server.ConnectAsync(_upstream, ct).ConfigureAwait(false); }
                catch { return; }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var clientStream = client.GetStream();
                var serverStream = server.GetStream();
                var auth = new RtspAuthSession(_credentials);
                using var upstreamGate = new SemaphoreSlim(1, 1);
                var up = PumpClientAsync(clientStream, serverStream, linked.Token, auth, upstreamGate);
                var down = PumpServerAsync(serverStream, clientStream, linked.Token, auth, upstreamGate);
                _ = await Task.WhenAny(up, down).ConfigureAwait(false);
                linked.Cancel();
                try { await Task.WhenAll(up, down).ConfigureAwait(false); } catch { }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLog.Warn("Falha inesperada no proxy RTSP de velocidade da reprodução.", ex);
            }
        }
    }

    private async Task PumpClientAsync(Stream client, Stream server, CancellationToken ct, RtspAuthSession auth, SemaphoreSlim upstreamGate)
    {
        var first = new byte[1];
        var one = new byte[1];
        while (true)
        {
            await client.ReadExactlyAsync(first, ct).ConfigureAwait(false);
            if (first[0] == (byte)'$')
            {
                var rtpHead = new byte[3];
                await client.ReadExactlyAsync(rtpHead, ct).ConfigureAwait(false);
                var rtcpBody = new byte[(rtpHead[1] << 8) | rtpHead[2]];
                await client.ReadExactlyAsync(rtcpBody, ct).ConfigureAwait(false);
                await upstreamGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await server.WriteAsync(first, ct).ConfigureAwait(false);
                    await server.WriteAsync(rtpHead, ct).ConfigureAwait(false);
                    await server.WriteAsync(rtcpBody, ct).ConfigureAwait(false);
                }
                finally { upstreamGate.Release(); }
                continue;
            }
            using var buffer = new MemoryStream();
            buffer.WriteByte(first[0]);
            while (!EndsWithHeaderTerminator(buffer))
            {
                if (buffer.Length >= 65536) throw new IOException("Cabeçalho RTSP muito grande.");
                await client.ReadExactlyAsync(one, ct).ConfigureAwait(false);
                buffer.WriteByte(one[0]);
            }
            var header = buffer.ToArray();
            var text = Encoding.UTF8.GetString(header);
            var bodyLength = 0;
            foreach (var line in text.Split("\r\n"))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(line[(colon + 1)..].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out bodyLength) || bodyLength < 0)
                        throw new IOException("Cabeçalho RTSP inválido.");
                }
            }
            if (bodyLength > 1048576) throw new IOException("Corpo RTSP muito grande.");
            var body = bodyLength > 0 ? new byte[bodyLength] : [];
            if (bodyLength > 0) await client.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            if (text.StartsWith("PLAY ", StringComparison.OrdinalIgnoreCase))
            {
                if (_speed > 1) text = text[..^2] + $"Scale: {_speed}.0\r\n\r\n";
            }
            text = RewriteRequestTarget(text);
            auth.Track(text, body);
            header = Encoding.UTF8.GetBytes(text);
            await upstreamGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await server.WriteAsync(header, ct).ConfigureAwait(false);
                if (body.Length > 0) await server.WriteAsync(body, ct).ConfigureAwait(false);
            }
            finally { upstreamGate.Release(); }
        }
    }

    /// <summary>Troca a URI local da requisição pela do DVR, preservando o restante da linha.</summary>
    private string RewriteRequestTarget(string headerText)
    {
        var lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        if (lineEnd <= 0) return headerText;
        var line = headerText[..lineEnd];
        var space = line.IndexOf(' ');
        if (space < 0) return headerText;
        var start = space + 1;
        while (start < line.Length && line[start] == ' ') start++;
        if (start >= line.Length || !line.AsSpan(start).StartsWith(_localBase, StringComparison.OrdinalIgnoreCase)) return headerText;
        return line[..start] + _upstreamBase + line[(start + _localBase.Length)..] + headerText[lineEnd..];
    }

    private async Task PumpServerAsync(Stream server, Stream client, CancellationToken ct, RtspAuthSession auth, SemaphoreSlim upstreamGate)
    {
        var reader = new ServerReader(server);
        while (true)
        {
            int first;
            try { first = await reader.ReadByteAsync(ct).ConfigureAwait(false); }
            catch { break; }
            if (first < 0) break;
            if (first == (byte)'$')
            {
                try
                {
                    var head = await reader.ReadBytesAsync(3, ct).ConfigureAwait(false);
                    if (head is null) break;
                    var header = new byte[4];
                    header[0] = (byte)'$'; header[1] = head[0]; header[2] = head[1]; header[3] = head[2];
                    var length = (head[1] << 8) | head[2];
                    await client.WriteAsync(header, ct).ConfigureAwait(false);
                    await reader.CopyExactlyAsync(client, length, ct).ConfigureAwait(false);
                }
                catch { break; }
                continue;
            }
            byte[] headerBytes;
            try { headerBytes = await reader.ReadHeaderAsync(first, ct).ConfigureAwait(false); }
            catch { break; }
            if (headerBytes.Length == 0) break;
            var headerText = Encoding.UTF8.GetString(headerBytes);
            var bodyLength = RtspProxyProtocol.ContentLength(headerText);
            if (bodyLength is < 0 or > 1048576) break;
            var body = bodyLength > 0 ? await reader.ReadBytesAsync(bodyLength, ct).ConfigureAwait(false) : [];
            if (body is null) break;
            if (RtspProxyProtocol.StatusCode(headerText) == 401 && auth.TryAuthorize(headerText) is { } retry)
            {
                try
                {
                    await upstreamGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await server.WriteAsync(retry.Header, ct).ConfigureAwait(false);
                        if (retry.Body.Length > 0) await server.WriteAsync(retry.Body, ct).ConfigureAwait(false);
                    }
                    finally { upstreamGate.Release(); }
                }
                catch { break; }
                continue;
            }
            try
            {
                await client.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                if (body.Length > 0) await client.WriteAsync(body, ct).ConfigureAwait(false);
            }
            catch { break; }
            auth.Forget(headerText);
        }
    }

    private sealed class ServerReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _pos;
        private int _length;

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            _pos = 0;
            _length = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
            return _length > 0;
        }

        public async ValueTask<int> ReadByteAsync(CancellationToken ct)
        {
            if (_pos >= _length && !await FillAsync(ct).ConfigureAwait(false)) return -1;
            return _buffer[_pos++];
        }

        public async Task<byte[]> ReadHeaderAsync(int first, CancellationToken ct)
        {
            var header = new MemoryStream(256);
            header.WriteByte((byte)first);
            byte b0 = 0, b1 = 0, b2 = 0, b3 = (byte)first;
            var count = 1;
            while (true)
            {
                var b = await ReadByteAsync(ct).ConfigureAwait(false);
                if (b < 0) return [];
                header.WriteByte((byte)b);
                b0 = b1; b1 = b2; b2 = b3; b3 = (byte)b;
                count++;
                if (count < 4) continue;
                if (b0 == '\r' && b1 == '\n' && b2 == '\r' && b3 == '\n') break;
                if (header.Length > 65536) throw new IOException("Cabeçalho RTSP muito grande.");
            }
            return header.ToArray();
        }

        public async Task<byte[]?> ReadBytesAsync(int count, CancellationToken ct)
        {
            var bytes = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                if (_pos >= _length && !await FillAsync(ct).ConfigureAwait(false)) return null;
                var take = Math.Min(count - offset, _length - _pos);
                Buffer.BlockCopy(_buffer, _pos, bytes, offset, take);
                _pos += take;
                offset += take;
            }
            return bytes;
        }

        public async Task CopyExactlyAsync(Stream destination, int count, CancellationToken ct)
        {
            var remaining = count;
            while (remaining > 0)
            {
                if (_pos >= _length && !await FillAsync(ct).ConfigureAwait(false)) return;
                var take = Math.Min(remaining, _length - _pos);
                await destination.WriteAsync(_buffer.AsMemory(_pos, take), ct).ConfigureAwait(false);
                _pos += take;
                remaining -= take;
            }
        }
    }

    private static bool EndsWithHeaderTerminator(MemoryStream buffer)
    {
        if (buffer.Length < 4) return false;
        var bytes = buffer.GetBuffer();
        var length = (int)buffer.Length;
        return bytes[length - 4] == (byte)'\r' && bytes[length - 3] == (byte)'\n' &&
               bytes[length - 2] == (byte)'\r' && bytes[length - 1] == (byte)'\n';
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        Task[] connections;
        lock (_connectionsGate) connections = _connections.ToArray();
        try { await Task.WhenAll(connections).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
