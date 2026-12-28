using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FakeDvr;

/// <summary>Servidor RTSP mínimo (RTP sobre TCP interleaved) que entrega H.264 sintético por canal/substream.</summary>
public sealed class RtspServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly int _channelCount;
    private readonly string _ffmpegPath;
    private readonly IReadOnlySet<int> _failChannels;
    private readonly List<Task> _handlers = [];
    private readonly object _handlersGate = new();

    public int Port { get; }

    public RtspServer(int port, int channelCount, string ffmpegPath, IReadOnlySet<int>? failChannels = null)
    {
        _channelCount = Math.Max(1, channelCount);
        _ffmpegPath = ffmpegPath;
        _failChannels = failChannels ?? new HashSet<int>();
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
                client.NoDelay = true;
                var task = Task.Run(() => HandleConnectionAsync(client), CancellationToken.None);
                lock (_handlersGate)
                {
                    _handlers.RemoveAll(t => t.IsCompleted);
                    _handlers.Add(task);
                }
            }
        }
        catch { }
    }

    private async Task HandleConnectionAsync(TcpClient client)
    {
        using (client)
        {
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var ct = connCts.Token;
            var stream = client.GetStream();
            var writer = new SemaphoreSlim(1, 1);
            var reader = new RtspRequestReader(stream);
            FakeH264Stream? media = null;
            Task? senderTask = null;
            var sessionId = Random.Shared.Next(100000, 999999).ToString();
            var ssrc = (uint)Random.Shared.Next(1, int.MaxValue);
            ushort sequence = (ushort)Random.Shared.Next(0, 65536);
            uint timestamp = (uint)Random.Shared.Next(0, int.MaxValue);
            var trackPath = "";
            var closing = 0;

            void AbortConnection()
            {
                if (Interlocked.Exchange(ref closing, 1) != 0) return;
                try { connCts.Cancel(); } catch { }
                try { client.Close(); } catch { }
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var request = await reader.ReadRequestAsync(ct).ConfigureAwait(false);
                    if (request is null) break;
                    var method = request.Method.ToUpperInvariant();
                    var cseq = request.CSeq;
                    switch (method)
                    {
                        case "OPTIONS":
                            await WriteResponseAsync(stream, writer, "200 OK", cseq,
                                ["Public: OPTIONS, DESCRIBE, SETUP, PLAY, PAUSE, TEARDOWN, GET_PARAMETER"], null, ct).ConfigureAwait(false);
                            break;
                        case "DESCRIBE":
                        {
                            var (channel, subtype) = ParseStream(request.Url, _channelCount);
                            if (channel < 0 || _failChannels.Contains(channel))
                            {
                                await WriteResponseAsync(stream, writer, "404 Not Found", cseq, [], null, ct).ConfigureAwait(false);
                                break;
                            }
                            media ??= await FakeH264Stream.StartAsync(channel, subtype, _ffmpegPath, ct).ConfigureAwait(false);
                            var host = $"rtsp://127.0.0.1:{Port}";
                            var basePath = $"/cam/ch{channel + 1}/";
                            trackPath = $"{host}{basePath}trackID=0";
                            var profile = media.Sps.Length >= 4 ? Convert.ToHexString(media.Sps, 1, 3).ToLowerInvariant() : "42c01f";
                            var sprop = $"{Convert.ToBase64String(media.Sps)},{Convert.ToBase64String(media.Pps)}";
                            var sdp = string.Join("\r\n",
                                "v=0",
                                $"o=- {sessionId} 1 IN IP4 127.0.0.1",
                                "s=FakeDvr",
                                "c=IN IP4 0.0.0.0",
                                "t=0 0",
                                "m=video 0 RTP/AVP 96",
                                "a=rtpmap:96 H264/90000",
                                $"a=fmtp:96 packetization-mode=1;profile-level-id={profile};sprop-parameter-sets={sprop}",
                                "a=control:trackID=0",
                                "");
                            await WriteResponseAsync(stream, writer, "200 OK", cseq,
                                [$"Content-Base: {host}{basePath}", "Content-Type: application/sdp"], sdp, ct).ConfigureAwait(false);
                            break;
                        }
                        case "SETUP":
                        {
                            if (media is null)
                            {
                                var (channel, subtype) = ParseStream(request.Url, _channelCount);
                                if (channel >= 0 && !_failChannels.Contains(channel))
                                    media = await FakeH264Stream.StartAsync(channel, subtype, _ffmpegPath, ct).ConfigureAwait(false);
                            }
                            if (media is null)
                            {
                                await WriteResponseAsync(stream, writer, "404 Not Found", cseq, [], null, ct).ConfigureAwait(false);
                                break;
                            }
                            if (trackPath.Length == 0)
                            {
                                var match = System.Text.RegularExpressions.Regex.Match(request.Url, @"/cam/ch(\d+)/");
                                var ch = match.Success && int.TryParse(match.Groups[1].Value, out var number) ? Math.Max(0, number - 1) : 0;
                                trackPath = $"rtsp://127.0.0.1:{Port}/cam/ch{ch + 1}/trackID=0";
                            }
                            var (rtpChannel, rtcpChannel) = ParseInterleaved(request.Headers.GetValueOrDefault("transport", ""));
                            await WriteResponseAsync(stream, writer, "200 OK", cseq,
                                [$"Transport: RTP/AVP/TCP;unicast;interleaved={rtpChannel}-{rtcpChannel};ssrc={ssrc:X8}", $"Session: {sessionId}"], null, ct).ConfigureAwait(false);
                            break;
                        }
                        case "PLAY":
                        {
                            if (media is null)
                            {
                                await WriteResponseAsync(stream, writer, "455 Method Not Valid in This State", cseq, [], null, ct).ConfigureAwait(false);
                                break;
                            }
                            var (rtpChannel, _) = ParseInterleaved(request.Headers.GetValueOrDefault("transport", ""));
                            await WriteResponseAsync(stream, writer, "200 OK", cseq,
                                [$"Session: {sessionId}", "Range: npt=0.000-", $"RTP-Info: url={trackPath};seq={sequence};rtptime={timestamp}"], null, ct).ConfigureAwait(false);
                            if (senderTask is null)
                            {
                                // Descarta quadros gerados antes do PLAY para o stream começar em tempo real, sem rajada inicial.
                                while (media.Frames.TryRead(out _)) { }
                                senderTask = Task.Run(() => SendRtpAsync(media, stream, writer, rtpChannel, ssrc, sequence, timestamp, AbortConnection, ct));
                            }
                            break;
                        }
                        case "PAUSE":
                            await WriteResponseAsync(stream, writer, "200 OK", cseq, [$"Session: {sessionId}"], null, ct).ConfigureAwait(false);
                            break;
                        case "GET_PARAMETER":
                        case "SET_PARAMETER":
                            await WriteResponseAsync(stream, writer, "200 OK", cseq, [$"Session: {sessionId}"], null, ct).ConfigureAwait(false);
                            break;
                        case "TEARDOWN":
                            await WriteResponseAsync(stream, writer, "200 OK", cseq, [$"Session: {sessionId}"], null, ct).ConfigureAwait(false);
                            return;
                        default:
                            await WriteResponseAsync(stream, writer, "501 Not Implemented", cseq, [], null, ct).ConfigureAwait(false);
                            break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
            finally
            {
                AbortConnection();
                if (media is not null) await media.DisposeAsync().ConfigureAwait(false);
                if (senderTask is not null)
                {
                    try { await senderTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                }
                writer.Dispose();
            }
        }
    }

    private static async Task SendRtpAsync(FakeH264Stream media, NetworkStream stream, SemaphoreSlim writer, int rtpChannel, uint ssrc, ushort sequence, uint timestamp, Action abort, CancellationToken ct)
    {
        const int mtu = 1100;
        try
        {
            await foreach (var accessUnit in media.Frames.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var lastVcl = -1;
                for (var i = 0; i < accessUnit.Length; i++)
                {
                    var type = accessUnit[i][0] & 0x1F;
                    if (type is 1 or 5) lastVcl = i;
                }
                if (lastVcl < 0) continue;
                using var batch = new MemoryStream(64 * 1024);
                for (var n = 0; n < accessUnit.Length; n++)
                {
                    var nal = accessUnit[n];
                    var type = nal[0] & 0x1F;
                    if (type == 9) continue;
                    var isLast = n == lastVcl;
                    if (nal.Length <= mtu)
                    {
                        AppendPacket(batch, rtpChannel, sequence++, timestamp, ssrc, isLast, nal.AsSpan());
                    }
                    else
                    {
                        var offset = 1;
                        var indicator = (byte)((nal[0] & 0xE0) | 28);
                        var body = new byte[2 + mtu - 2];
                        while (offset < nal.Length)
                        {
                            var chunk = Math.Min(mtu - 2, nal.Length - offset);
                            var end = offset + chunk >= nal.Length;
                            body[0] = indicator;
                            body[1] = (byte)((offset == 1 ? 0x80 : 0) | (end ? 0x40 : 0) | (nal[0] & 0x1F));
                            Buffer.BlockCopy(nal, offset, body, 2, chunk);
                            AppendPacket(batch, rtpChannel, sequence++, timestamp, ssrc, isLast && end, body.AsSpan(0, 2 + chunk));
                            offset += chunk;
                        }
                    }
                }
                if (batch.Length > 0)
                {
                    await writer.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await stream.WriteAsync(batch.GetBuffer().AsMemory(0, (int)batch.Length), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                    }
                    finally { writer.Release(); }
                }
                timestamp += 90000 / FakeH264Stream.FrameRate;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { abort(); }
        catch (ObjectDisposedException) { abort(); }
        catch (SocketException) { abort(); }
        catch { abort(); }
    }

    private static void AppendPacket(MemoryStream output, int channel, ushort sequence, uint timestamp, uint ssrc, bool marker, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[16];
        header[0] = (byte)'$';
        header[1] = (byte)channel;
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], (ushort)(12 + payload.Length));
        header[4] = 0x80;
        header[5] = (byte)((marker ? 0x80 : 0) | 96);
        BinaryPrimitives.WriteUInt16BigEndian(header[6..8], sequence);
        BinaryPrimitives.WriteUInt32BigEndian(header[8..12], timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(header[12..16], ssrc);
        output.Write(header);
        output.Write(payload);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, SemaphoreSlim writer, string status, int cseq, IReadOnlyList<string> headers, string? body, CancellationToken ct)
    {
        var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append("RTSP/1.0 ").Append(status).Append("\r\n");
        sb.Append("CSeq: ").Append(cseq).Append("\r\n");
        sb.Append("Server: FakeDvr\r\n");
        foreach (var header in headers) sb.Append(header).Append("\r\n");
        if (body is not null) sb.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
        sb.Append("\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            if (bytes.Length > 0) await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    private static (int Rtp, int Rtcp) ParseInterleaved(string transport)
    {
        var marker = transport.IndexOf("interleaved=", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0)
        {
            var slice = transport[(marker + 12)..];
            var end = slice.IndexOf(';');
            if (end >= 0) slice = slice[..end];
            var parts = slice.Trim().Split('-');
            if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out var rtp) && int.TryParse(parts[1].Trim(), out var rtcp)
                && rtp is >= 0 and < 256 && rtcp is >= 0 and < 256) return (rtp, rtcp);
        }
        return (0, 1);
    }

    private static (int Channel, int Subtype) ParseStream(string url, int channelCount)
    {
        // Playback sem subtype devolve o vídeo principal, como no DVR; ao vivo sem subtype fica o secundário.
        var channel = 1; var subtype = url.Contains("/playback", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        var q = url.IndexOf('?');
        if (q >= 0)
        {
            foreach (var part in url[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                if (kv[0].Equals("channel", StringComparison.OrdinalIgnoreCase) && int.TryParse(kv[1], out var ch)) channel = ch;
                else if (kv[0].Equals("subtype", StringComparison.OrdinalIgnoreCase) && int.TryParse(kv[1], out var st)) subtype = st;
            }
        }
        channel -= 1;
        if (channel < 0 || channel >= channelCount) return (-1, 0);
        return (channel, subtype == 0 ? 0 : 1);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        Task[] handlers;
        lock (_handlersGate) handlers = [.. _handlers];
        try { await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    private sealed record RtspRequest(string Method, string Url, int CSeq, Dictionary<string, string> Headers);

    private sealed class RtspRequestReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[4096];
        private int _pos;
        private int _length;

        private async ValueTask<int> ReadByteAsync(CancellationToken ct)
        {
            if (_pos >= _length)
            {
                _length = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                _pos = 0;
                if (_length == 0) return -1;
            }
            return _buffer[_pos++];
        }

        private async ValueTask<string?> ReadLineAsync(int first, CancellationToken ct)
        {
            var bytes = new List<byte>(128);
            if (first >= 0) bytes.Add((byte)first);
            while (true)
            {
                var b = await ReadByteAsync(ct).ConfigureAwait(false);
                if (b < 0) return null;
                if (b == '\n') break;
                if (b != '\r') bytes.Add((byte)b);
                if (bytes.Count > 16384) throw new IOException("Linha RTSP muito longa.");
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        public async Task<RtspRequest?> ReadRequestAsync(CancellationToken ct)
        {
            while (true)
            {
                var first = await ReadByteAsync(ct).ConfigureAwait(false);
                if (first < 0) return null;
                if (first == '$')
                {
                    var ch = await ReadByteAsync(ct).ConfigureAwait(false);
                    var lenHigh = await ReadByteAsync(ct).ConfigureAwait(false);
                    var lenLow = await ReadByteAsync(ct).ConfigureAwait(false);
                    if (ch < 0 || lenHigh < 0 || lenLow < 0) return null;
                    var skip = (lenHigh << 8) | lenLow;
                    for (var i = 0; i < skip; i++)
                        if (await ReadByteAsync(ct).ConfigureAwait(false) < 0) return null;
                    continue;
                }
                if (first is '\r' or '\n') continue;
                var requestLine = await ReadLineAsync(first, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine)) return null;
                var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) return null;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    var line = await ReadLineAsync(-1, ct).ConfigureAwait(false);
                    if (line is null) return null;
                    if (line.Length == 0) break;
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
                var cseq = headers.TryGetValue("cseq", out var cseqText) && int.TryParse(cseqText, out var parsed) ? parsed : 0;
                if (headers.TryGetValue("content-length", out var lengthText) && int.TryParse(lengthText, out var contentLength) && contentLength > 0)
                    for (var i = 0; i < contentLength; i++)
                        if (await ReadByteAsync(ct).ConfigureAwait(false) < 0) return null;
                return new RtspRequest(parts[0], parts[1], cseq, headers);
            }
        }
    }
}
