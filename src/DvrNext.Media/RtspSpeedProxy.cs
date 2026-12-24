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
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly object _connectionsGate = new();
    private readonly List<Task> _connections = [];

    public IPEndPoint LocalEndpoint { get; }
    public int Speed => _speed;

    private RtspSpeedProxy(TcpListener listener, IPEndPoint upstream, int speed)
    {
        _listener = listener;
        _upstream = upstream;
        _speed = speed;
        LocalEndpoint = (IPEndPoint)listener.LocalEndpoint;
        _acceptLoop = AcceptLoopAsync();
    }

    public static RtspSpeedProxy Start(IPEndPoint upstream, int speed)
    {
        if (speed is not (2 or 4 or 8 or 16))
            throw new ArgumentOutOfRangeException(nameof(speed), "Velocidade inválida.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new RtspSpeedProxy(listener, upstream, speed);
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
                var up = PumpClientAsync(clientStream, serverStream, linked.Token);
                var down = serverStream.CopyToAsync(clientStream, linked.Token);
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

    private async Task PumpClientAsync(Stream client, Stream server, CancellationToken ct)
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
                var body = new byte[(rtpHead[1] << 8) | rtpHead[2]];
                await client.ReadExactlyAsync(body, ct).ConfigureAwait(false);
                await server.WriteAsync(first, ct).ConfigureAwait(false);
                await server.WriteAsync(rtpHead, ct).ConfigureAwait(false);
                await server.WriteAsync(body, ct).ConfigureAwait(false);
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
            if (text.StartsWith("PLAY ", StringComparison.Ordinal))
            {
                text = text[..^2] + $"Scale: {_speed}.0\r\n\r\n";
                header = Encoding.UTF8.GetBytes(text);
            }
            await server.WriteAsync(header, ct).ConfigureAwait(false);
            if (bodyLength > 0)
            {
                var body = new byte[bodyLength];
                await client.ReadExactlyAsync(body, ct).ConfigureAwait(false);
                await server.WriteAsync(body, ct).ConfigureAwait(false);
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
