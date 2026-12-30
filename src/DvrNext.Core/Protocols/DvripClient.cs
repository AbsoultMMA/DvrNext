using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DvrNext.Core;

/// <summary>Sessão DVRIP/Sofia para dispositivos Jufeng/Xiongmai: login, canais e keep-alive.</summary>
public sealed class DvripClient : IAsyncDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private uint _session;
    private uint _sequence;
    private bool _usable = true;

    public TimeSpan KeepAliveInterval { get; private set; } = TimeSpan.FromSeconds(20);

    private DvripClient(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    public static async Task<DvripClient> ConnectAsync(IPEndPoint endpoint, string username, string password, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        var client = new TcpClient(endpoint.AddressFamily);
        try
        {
            await client.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
            client.NoDelay = true;
            var session = new DvripClient(client);
            var response = await session.ExchangeAsync(1000, new JsonObject
            {
                ["UserName"] = username,
                ["PassWord"] = SofiaHash(password),
                ["EncryptType"] = "MD5",
                ["LoginType"] = "DVRIP-Web",
            }, ct).ConfigureAwait(false);
            Check(response);
            var idText = Json.Str(response["SessionID"]) ?? throw ProtocolError();
            if (idText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) idText = idText[2..];
            if (!uint.TryParse(idText, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out session._session)) throw ProtocolError();
            var alive = Json.Long(response["AliveInterval"]);
            if (alive is not null) session.KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(alive.Value, 5, 60));
            return session;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new ProtocolException(ProtocolErrorKind.Timeout, "Tempo limite na comunicação DVRIP.");
        }
        catch (ProtocolException) { client.Dispose(); throw; }
        catch (OperationCanceledException) { client.Dispose(); throw; }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            client.Dispose();
            throw new ProtocolException(ProtocolErrorKind.Communication, $"Falha de comunicação DVRIP: {ex.Message}", -1, ex);
        }
    }

    public async Task<List<Channel>> ChannelsAsync(CancellationToken ct = default)
    {
        var response = await ExchangeAsync(1042, new JsonObject { ["Name"] = "ChannelTitle", ["SessionID"] = SessionString() }, ct).ConfigureAwait(false);
        Check(response);
        var names = Json.Array(response["ChannelTitle"]) ?? throw ProtocolError();
        if (names.Count > 1024) throw ProtocolError();
        var channels = new List<Channel>(names.Count);
        for (var number = 0; number < names.Count; number++)
        {
            var name = ChannelNames.Clean(Json.Str(names[number]), (ushort)number);
            channels.Add(new Channel((ushort)number, name));
        }
        return channels;
    }

    public async Task KeepAliveAsync(CancellationToken ct = default)
    {
        var response = await ExchangeAsync(1006, new JsonObject { ["Name"] = "KeepAlive", ["SessionID"] = SessionString() }, ct).ConfigureAwait(false);
        Check(response);
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        var response = await ExchangeAsync(1002, new JsonObject { ["SessionID"] = SessionString() }, ct).ConfigureAwait(false);
        Check(response);
        try { _client.Client.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
    }

    private string SessionString() => $"0x{_session:X8}";

    private async Task<JsonObject> ExchangeAsync(ushort command, JsonNode payload, CancellationToken ct)
    {
        if (!_usable) throw new ProtocolException(ProtocolErrorKind.Closed, "Sessão DVRIP encerrada após erro.");
        _usable = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        try
        {
            var response = await ExchangeInnerAsync(command, payload, deadline.Token).ConfigureAwait(false);
            _usable = true;
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProtocolException(ProtocolErrorKind.Timeout, "Tempo limite na comunicação DVRIP.");
        }
        catch (ProtocolException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new ProtocolException(ProtocolErrorKind.Communication, $"Falha de comunicação DVRIP: {ex.Message}", -1, ex);
        }
    }

    private async Task<JsonObject> ExchangeInnerAsync(ushort command, JsonNode payload, CancellationToken ct)
    {
        var sequence = _sequence;
        _sequence = unchecked(_sequence + 1);
        var body = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var bytes = new byte[body.Length + 2];
        body.CopyTo(bytes, 0);
        bytes[^2] = (byte)'\n';
        bytes[^1] = 0;
        if (bytes.Length > 1024 * 1024) throw ProtocolError();
        var header = new byte[20];
        header[0] = 0xff;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), _session);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), command);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)bytes.Length);
        await _stream.WriteAsync(header, ct).ConfigureAwait(false);
        await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        var replyHeader = new byte[20];
        await _stream.ReadExactlyAsync(replyHeader, ct).ConfigureAwait(false);
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(replyHeader.AsSpan(16));
        var replyCommand = BinaryPrimitives.ReadUInt16LittleEndian(replyHeader.AsSpan(14));
        var replySequence = BinaryPrimitives.ReadUInt32LittleEndian(replyHeader.AsSpan(8));
        if (replyHeader[0] != 0xff || replyHeader[1] > 1 || replyHeader[12] > 1 || replyHeader[13] != 0 ||
            replyCommand != command + 1 || replySequence != sequence || length is < 2 or > 1024 * 1024)
            throw ProtocolError();
        var returnedSession = BinaryPrimitives.ReadUInt32LittleEndian(replyHeader.AsSpan(4));
        if (_session != 0 && returnedSession != _session) throw ProtocolError();
        var replyBody = new byte[length];
        await _stream.ReadExactlyAsync(replyBody, ct).ConfigureAwait(false);
        if (replyBody[^2] != (byte)'\n' || replyBody[^1] != 0) throw ProtocolError();
        try
        {
            return JsonNode.Parse(replyBody.AsSpan(0, length - 2)) as JsonObject ?? throw ProtocolError();
        }
        catch (JsonException) { throw ProtocolError(); }
    }

    private static void Check(JsonObject response)
    {
        var code = Json.Long(response["Ret"]) ?? throw ProtocolError();
        if (code == 100) return;
        throw new ProtocolException(ProtocolErrorKind.Rejected, $"Operação DVRIP recusada (código {code}).", code);
    }

    private static ProtocolException ProtocolError() => new(ProtocolErrorKind.Protocol, "Resposta DVRIP inválida ou não suportada.");

    public static string SofiaHash(string password)
    {
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        var digest = MD5.HashData(Encoding.UTF8.GetBytes(password));
        var builder = new StringBuilder(8);
        for (var i = 0; i < digest.Length; i += 2)
            builder.Append(alphabet[(digest[i] + digest[i + 1]) % 62]);
        return builder.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        _usable = false;
        try { _stream.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
