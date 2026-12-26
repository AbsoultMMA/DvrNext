using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>
/// Proxy RTSP local que reescreve o endereço do servidor para o proxy e mede os bytes RTP recebidos.
/// Permite mostrar o bitrate real da transmissão (o FFmpeg reporta o bitrate do rawvideo de saída).
/// </summary>
public sealed class RtspCountingProxy : IVideoRelay
{
    private readonly TcpListener _listener;
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly string _localBase;
    private readonly Regex _authorityRewrite;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly List<Task> _connections = [];
    private readonly object _connectionsGate = new();
    private readonly object _sampleGate = new();
    private long _totalBytes;
    private long _sampleBytes;
    private long _sampleTimestamp;
    private double _lastKbps;

    public string Url { get; }
    public int Port { get; }

    private RtspCountingProxy(TcpListener listener, Uri uri, string userInfo, string hostOnly, string pathAndQuery)
    {
        _listener = listener;
        _upstreamHost = uri.Host.Trim('[', ']');
        _upstreamPort = uri.Port > 0 ? uri.Port : 554;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _localBase = $"rtsp://127.0.0.1:{Port}";
        Url = $"rtsp://{userInfo}127.0.0.1:{Port}{pathAndQuery}";
        _authorityRewrite = new Regex(@"rtsp://" + Regex.Escape(hostOnly) + @"(?::\d+)?(?=[/\s;?]|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        _sampleTimestamp = Stopwatch.GetTimestamp();
        _acceptLoop = AcceptLoopAsync();
    }

    public static RtspCountingProxy Start(string upstreamUrl)
    {
        if (!Uri.TryCreate(upstreamUrl, UriKind.Absolute, out var uri) || !uri.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("URL RTSP inválida.", nameof(upstreamUrl));
        var scheme = upstreamUrl.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) throw new ArgumentException("URL RTSP inválida.", nameof(upstreamUrl));
        var authorityStart = scheme + 3;
        var pathStart = upstreamUrl.IndexOf('/', authorityStart);
        var authorityEnd = pathStart < 0 ? upstreamUrl.Length : pathStart;
        var authority = upstreamUrl[authorityStart..authorityEnd];
        var at = authority.LastIndexOf('@');
        var userInfo = at >= 0 ? authority[..(at + 1)] : "";
        var hostPort = at >= 0 ? authority[(at + 1)..] : authority;
        var hostOnly = hostPort;
        if (hostOnly.StartsWith('['))
        {
            var close = hostOnly.IndexOf(']');
            if (close > 0) hostOnly = hostOnly[..(close + 1)];
        }
        else
        {
            var colon = hostOnly.LastIndexOf(':');
            if (colon > 0) hostOnly = hostOnly[..colon];
        }
        var pathAndQuery = pathStart < 0 ? "" : upstreamUrl[pathStart..];
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new RtspCountingProxy(listener, uri, userInfo, hostOnly, pathAndQuery);
    }

    /// <summary>Calcula o bitrate recebido desde a última amostra (kbps).</summary>
    public double SampleKbps()
    {
        var now = Stopwatch.GetTimestamp();
        var bytes = Interlocked.Read(ref _totalBytes);
        lock (_sampleGate)
        {
            var elapsed = (now - _sampleTimestamp) / (double)Stopwatch.Frequency;
            if (elapsed < 0.2) return _lastKbps;
            var delta = Math.Max(0, bytes - _sampleBytes);
            _lastKbps = delta * 8.0 / 1000.0 / elapsed;
            _sampleBytes = bytes;
            _sampleTimestamp = now;
            return _lastKbps;
        }
    }

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (SocketException) { continue; }
            client.NoDelay = true;
            var task = HandleAsync(client, ct);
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
                using var upstream = new TcpClient();
                try { await upstream.ConnectAsync(_upstreamHost, _upstreamPort, ct).ConfigureAwait(false); }
                catch { return; }
                upstream.NoDelay = true;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var clientStream = client.GetStream();
                var upstreamStream = upstream.GetStream();
                var playing = new int[1];
                var up = PumpClientAsync(clientStream, upstreamStream, linked.Token, playing);
                var down = PumpServerAsync(upstreamStream, clientStream, linked.Token, playing);
                _ = await Task.WhenAny(up, down).ConfigureAwait(false);
                linked.Cancel();
                try { await Task.WhenAll(up, down).ConfigureAwait(false); } catch { }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLog.Warn("Falha inesperada no proxy RTSP de medição de bitrate.", ex);
            }
        }
    }

    private static async Task PumpClientAsync(Stream client, Stream server, CancellationToken ct, int[] playing)
    {
        var buffer = new byte[16 * 1024];
        var pattern = "PLAY "u8.ToArray();
        var match = 0;
        while (true)
        {
            int read;
            try { read = await client.ReadAsync(buffer, ct).ConfigureAwait(false); }
            catch { break; }
            if (read <= 0) break;
            if (playing[0] == 0)
            {
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] == pattern[match])
                    {
                        match++;
                        if (match == pattern.Length) { Volatile.Write(ref playing[0], 1); match = 0; break; }
                    }
                    else match = buffer[i] == pattern[0] ? 1 : 0;
                }
            }
            try { await server.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false); }
            catch { break; }
        }
    }

    private async Task PumpServerAsync(Stream server, Stream client, CancellationToken ct, int[] playing)
    {
        // Junta tudo o que já chegou e envia de uma vez, logo antes de esperar mais dados. Enviar pacote por pacote
        // acordava o FFmpeg centenas de vezes por segundo em cada câmera.
        var output = new BatchWriter(client);
        var reader = new BufferedReader(server, output);
        var interleavedHeader = new byte[4];
        while (true)
        {
            int first;
            try { first = await reader.ReadByteAsync(ct).ConfigureAwait(false); }
            catch { break; }
            if (first < 0) break;
            if (first == '$')
            {
                int channel;
                int length;
                try
                {
                    channel = await reader.ReadByteAsync(ct).ConfigureAwait(false);
                    var high = await reader.ReadByteAsync(ct).ConfigureAwait(false);
                    var low = await reader.ReadByteAsync(ct).ConfigureAwait(false);
                    if (channel < 0 || high < 0 || low < 0) break;
                    length = (high << 8) | low;
                }
                catch { break; }
                interleavedHeader[0] = (byte)'$';
                interleavedHeader[1] = (byte)channel;
                interleavedHeader[2] = (byte)(length >> 8);
                interleavedHeader[3] = (byte)(length & 0xFF);
                try
                {
                    await output.WriteAsync(interleavedHeader, ct).ConfigureAwait(false);
                    Count(4, playing);
                    await reader.CopyExactlyAsync(output, length, n => Count(n, playing), ct).ConfigureAwait(false);
                }
                catch { break; }
                continue;
            }
            byte[] headerBytes;
            try { headerBytes = await reader.ReadHeaderAsync(first, ct).ConfigureAwait(false); }
            catch { break; }
            if (headerBytes.Length == 0) break;
            var headerText = Encoding.ASCII.GetString(headerBytes);
            var bodyLength = ParseContentLength(headerText);
            if (bodyLength is < 0 or > 1048576) break;
            var body = bodyLength > 0 ? await reader.ReadBytesAsync(bodyLength, ct).ConfigureAwait(false) : [];
            if (body is null) break;
            var newHeader = _authorityRewrite.Replace(headerText, _localBase);
            var bodyText = body.Length > 0 ? Encoding.UTF8.GetString(body) : "";
            var newBodyText = bodyText.Length > 0 ? _authorityRewrite.Replace(bodyText, _localBase) : bodyText;
            var newBody = newBodyText.Length > 0 ? Encoding.UTF8.GetBytes(newBodyText) : [];
            if (newBody.Length != body.Length && bodyLength > 0)
                newHeader = Regex.Replace(newHeader, @"(?im)^Content-Length:\s*\d+", $"Content-Length: {newBody.Length}");
            try
            {
                await output.WriteAsync(Encoding.ASCII.GetBytes(newHeader), ct).ConfigureAwait(false);
                if (newBody.Length > 0) await output.WriteAsync(newBody, ct).ConfigureAwait(false);
            }
            catch { break; }
            if (playing[0] != 0) Count(headerBytes.Length + body.Length, playing);
        }
    }

    private void Count(int bytes, int[] playing)
    {
        if (playing[0] != 0) Interlocked.Add(ref _totalBytes, bytes);
    }

    private static int ParseContentLength(string header)
    {
        foreach (var line in header.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (!line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length) ? length : -1;
        }
        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        Task[] connections;
        lock (_connectionsGate) connections = [.. _connections];
        try { await Task.WhenAll(connections).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    /// <summary>Acumula o que vai para o FFmpeg até o leitor precisar esperar ou o buffer encher.</summary>
    private sealed class BatchWriter(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _length;

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (data.Length > _buffer.Length - _length) await FlushAsync(ct).ConfigureAwait(false);
            if (data.Length > _buffer.Length) { await stream.WriteAsync(data, ct).ConfigureAwait(false); return; }
            data.CopyTo(_buffer.AsMemory(_length));
            _length += data.Length;
        }

        public async ValueTask FlushAsync(CancellationToken ct)
        {
            if (_length == 0) return;
            var count = _length;
            _length = 0;
            await stream.WriteAsync(_buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }
    }

    private sealed class BufferedReader(Stream stream, BatchWriter output)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _pos;
        private int _length;

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            await output.FlushAsync(ct).ConfigureAwait(false);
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

        public async Task CopyExactlyAsync(BatchWriter destination, int count, Action<int>? onChunk, CancellationToken ct)
        {
            var remaining = count;
            while (remaining > 0)
            {
                if (_pos >= _length && !await FillAsync(ct).ConfigureAwait(false)) return;
                var take = Math.Min(remaining, _length - _pos);
                await destination.WriteAsync(_buffer.AsMemory(_pos, take), ct).ConfigureAwait(false);
                _pos += take;
                remaining -= take;
                onChunk?.Invoke(take);
            }
        }
    }
}
