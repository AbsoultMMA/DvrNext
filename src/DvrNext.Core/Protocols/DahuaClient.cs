using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DvrNext.Core;

public enum DahuaWireMode { Dhip, Legacy }

/// <summary>Sessão Dahua/Intelbras: login binário legado ou DHIP, consulta de canais, keep-alive e gravações.</summary>
public sealed class DahuaClient : IAsyncDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);
    private const int MaxPayload = 1024 * 1024;
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly DahuaWireMode _mode;
    private uint _session;
    private uint _id = 1;
    private bool _usable = true;

    public TimeSpan KeepAliveInterval { get; private set; } = TimeSpan.FromSeconds(20);
    public DahuaWireMode Mode => _mode;

    private DahuaClient(TcpClient client, DahuaWireMode mode)
    {
        _client = client;
        _stream = client.GetStream();
        _mode = mode;
    }

    public static async Task<DahuaClient> ConnectAsync(IPEndPoint endpoint, string username, string password, DahuaWireMode mode, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        var client = new TcpClient(endpoint.AddressFamily);
        try
        {
            await client.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
            client.NoDelay = true;
            var session = new DahuaClient(client, mode);
            if (mode == DahuaWireMode.Dhip) await session.LoginDhipAsync(username, password, deadline.Token).ConfigureAwait(false);
            else await session.LoginLegacyAsync(username, password, deadline.Token).ConfigureAwait(false);
            return session;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new ProtocolException(ProtocolErrorKind.Timeout, "Tempo limite na comunicação com o DVR.");
        }
        catch (ProtocolException) { client.Dispose(); throw; }
        catch (OperationCanceledException) { client.Dispose(); throw; }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            client.Dispose();
            throw new ProtocolException(ProtocolErrorKind.Communication, $"Falha de comunicação com o DVR: {ex.Message}", -1, ex);
        }
    }

    public static async Task<DahuaClient> ConnectAsync(IPAddress address, int port, string username, string password, DahuaWireMode mode, CancellationToken ct = default) =>
        await ConnectAsync(new IPEndPoint(address, port), username, password, mode, ct).ConfigureAwait(false);

    private async Task LoginDhipAsync(string username, string password, CancellationToken ct)
    {
        var challenge = await ExchangeAsync("global.login", new JsonObject
        {
            ["userName"] = username, ["password"] = "", ["clientType"] = "Web3.0", ["loginType"] = "Direct",
        }, null, ct).ConfigureAwait(false);
        var parameters = Json.Child(challenge, "params");
        var realmNode = parameters["realm"];
        var realm = Json.Str(realmNode) ?? throw new ProtocolException(ProtocolErrorKind.Authentication, $"Autenticação recusada pelo DVR (código {Code(challenge)}).", Code(challenge));
        var random = Json.Str(parameters["random"]) ?? throw new ProtocolException(ProtocolErrorKind.Protocol, "Resposta de protocolo inválida ou não suportada.");
        var encryption = Json.Str(parameters["encryption"]);
        if (encryption is not null && encryption != "Default") throw new ProtocolException(ProtocolErrorKind.Protocol, "Resposta de protocolo inválida ou não suportada.");
        var challengeSession = Json.Long(challenge["session"]);
        if (challengeSession is null or < 0 or > uint.MaxValue) throw new ProtocolException(ProtocolErrorKind.Protocol, "Resposta de protocolo inválida ou não suportada.");
        _session = (uint)challengeSession.Value;
        var result = await ExchangeAsync("global.login", new JsonObject
        {
            ["userName"] = username,
            ["password"] = DigestPassword(username, password, realm, random),
            ["clientType"] = "Web3.0",
            ["loginType"] = "Direct",
            ["authorityType"] = "Default",
            ["passwordType"] = "Default",
        }, null, ct).ConfigureAwait(false);
        if (!Json.IsTrue(result["result"]))
        {
            var code = Code(result);
            throw new ProtocolException(ProtocolErrorKind.Authentication, $"Autenticação recusada pelo DVR (código {code}).", code);
        }
        var returnedSession = Json.Long(result["session"]);
        if (returnedSession is not null)
        {
            if (returnedSession is < 0 or > uint.MaxValue) throw new ProtocolException(ProtocolErrorKind.Protocol, "Resposta de protocolo inválida ou não suportada.");
            _session = (uint)returnedSession.Value;
        }
        var keepAlive = Json.Long(Json.Child(result, "params")["keepAliveInterval"]);
        if (keepAlive is not null) KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(keepAlive.Value, 5, 60));
    }

    private async Task LoginLegacyAsync(string username, string password, CancellationToken ct)
    {
        var challenge = new byte[32];
        challenge[0] = 0xa0; challenge[1] = 1;
        new byte[] { 5, 2, 1, 1, 0, 0, 0xa1, 0xaa }.CopyTo(challenge, 24);
        await WriteAsync(challenge, ct).ConfigureAwait(false);
        var (head, body) = await ReadFrameAsync(ct).ConfigureAwait(false);
        if (head[0] != 0xb0) throw ProtocolError();
        string text;
        try { text = new UTF8Encoding(false, true).GetString(body); } catch (DecoderFallbackException) { throw ProtocolError(); }
        string? realm = null, random = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("Realm:", StringComparison.Ordinal)) realm = line[6..].Trim();
            else if (line.StartsWith("Random:", StringComparison.Ordinal)) random = line[7..].Trim();
        }
        if (realm is null || random is null) throw ProtocolError();
        var gen1 = LegacyHash(password);
        var old = Md5Hex($"{username}:{random}:{gen1}");
        var auth = $"{username}&&{DigestPassword(username, password, realm, random)}{old}";
        var header = new byte[32];
        header[0] = 0xa0; header[1] = 5;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)Encoding.UTF8.GetByteCount(auth));
        new byte[] { 5, 2, 0, 8, 0, 0, 0xa1, 0xaa }.CopyTo(header, 24);
        await WriteAsync(header, ct).ConfigureAwait(false);
        await WriteAsync(Encoding.UTF8.GetBytes(auth), ct).ConfigureAwait(false);
        var (reply, _) = await ReadFrameAsync(ct).ConfigureAwait(false);
        if (reply[8] != 0 || reply[9] != 8)
        {
            var code = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(8));
            throw new ProtocolException(ProtocolErrorKind.Authentication, $"Autenticação recusada pelo DVR (código {code}).", code);
        }
        _session = BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(16));
    }

    public async Task<List<Channel>> ChannelsAsync(CancellationToken ct = default)
    {
        var response = await ExchangeAsync("configManager.getConfig", new JsonObject { ["name"] = "ChannelTitle" }, null, ct).ConfigureAwait(false);
        Check(response);
        var table = Json.Array(Json.Child(response, "params")["table"]) ?? throw ProtocolError();
        if (table.Count > 1024) throw ProtocolError();
        var channels = new List<Channel>(table.Count);
        for (var index = 0; index < table.Count; index++)
        {
            var name = ChannelNames.Clean(Json.Str(Json.Object(table[index])?["Name"]), (ushort)index);
            channels.Add(new Channel((ushort)index, name));
        }
        return channels;
    }

    /// <summary>Relógio do DVR, sem fuso.</summary>
    public async Task<DateTime> CurrentTimeAsync(CancellationToken ct = default)
    {
        var response = await ExchangeAsync("global.getCurrentTime", null, null, ct).ConfigureAwait(false);
        Check(response);
        return DateTime.TryParseExact(Json.Str(Json.Child(response, "params")["time"]), "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time) ? time : throw ProtocolError();
    }

    public async Task KeepAliveAsync(CancellationToken ct = default)
    {
        var response = await ExchangeAsync("global.keepAlive", new JsonObject
        {
            ["timeout"] = (long)KeepAliveInterval.TotalSeconds, ["active"] = true,
        }, null, ct).ConfigureAwait(false);
        Check(response);
    }

    public async Task<List<Recording>> RecordingsAsync(ushort channel, Stamp start, Stamp end, byte subtype, CancellationToken ct = default)
    {
        const int NoRecordFound = 0x11030004;
        var created = await ExchangeAsync("mediaFileFind.factory.create", new JsonObject(), null, ct).ConfigureAwait(false);
        if (Json.IsFalse(created["result"])) Check(created);
        var objectId = Json.Long(created["result"]) ?? throw new ProtocolException(ProtocolErrorKind.RecordingProtocol, "O DVR retornou uma resposta de gravações incompatível: identificador da busca.");
        List<Recording>? records = null;
        Exception? failure = null;
        try
        {
            var response = await ExchangeObjectAsync(objectId, "mediaFileFind.findFile", new JsonObject
            {
                ["condition"] = new JsonObject
                {
                    ["Channel"] = channel,
                    ["StartTime"] = start.Value,
                    ["EndTime"] = end.Value,
                    ["Types"] = new JsonArray("dav"),
                    ["Flags"] = new JsonArray("*"),
                    ["VideoStream"] = subtype == 0 ? "Main" : "Extra1",
                },
            }, ct).ConfigureAwait(false);
            if (Json.IsFalse(response["result"]) && Code(response) == NoRecordFound)
            {
                records = [];
            }
            else
            {
                Check(response);
                records = [];
                var pages = 0;
                while (true)
                {
                    if (++pages > 100) throw ProtocolError();
                    var page = await ExchangeObjectAsync(objectId, "mediaFileFind.findNextFile", new JsonObject { ["count"] = 100 }, ct).ConfigureAwait(false);
                    Check(page);
                    var parameters = Json.Child(page, "params");
                    var found = Json.Long(parameters["found"]) ?? throw new ProtocolException(ProtocolErrorKind.RecordingProtocol, "O DVR retornou uma resposta de gravações incompatível: quantidade de intervalos.");
                    if (found == 0 && parameters["infos"] is null) break;
                    var items = Json.Array(parameters["infos"]) ?? throw new ProtocolException(ProtocolErrorKind.RecordingProtocol, "O DVR retornou uma resposta de gravações incompatível: lista de intervalos.");
                    if (found > 100 || items.Count != found) throw ProtocolError();
                    foreach (var itemNode in items)
                    {
                        var item = Json.Object(itemNode) ?? throw new ProtocolException(ProtocolErrorKind.RecordingProtocol, "O DVR retornou uma resposta de gravações incompatível: intervalo.");
                        var a = ParseStamp(Json.Str(item["StartTime"]), "data inicial ausente", "formato da data inicial");
                        var b = ParseStamp(Json.Str(item["EndTime"]), "data final ausente", "formato da data final");
                        if (b > a && b > start && a < end)
                        {
                            var kind = "Gravação";
                            if (item["Flags"] is JsonArray flags)
                                kind = string.Join(",", flags.Select(Json.Str).Where(s => s is not null));
                            records.Add(new Recording(channel, a, b, kind));
                        }
                        if (records.Count > 10000) throw ProtocolError();
                    }
                    if (found == 0) break;
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        JsonObject? closed = null, destroyed = null;
        Exception? cleanupFailure = null;
        try { closed = await ExchangeObjectAsync(objectId, "mediaFileFind.close", new JsonObject(), ct).ConfigureAwait(false); }
        catch (Exception ex) { cleanupFailure ??= ex; }
        // Sempre tenta destroy, mesmo que close tenha falhado, para não deixar o identificador aberto no DVR.
        try { destroyed = await ExchangeObjectAsync(objectId, "mediaFileFind.destroy", new JsonObject(), ct).ConfigureAwait(false); }
        catch (Exception ex) { cleanupFailure ??= ex; }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (cleanupFailure is not null) ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        Check(closed!);
        Check(destroyed!);
        return records!;
    }

    private static Stamp ParseStamp(string? value, string missing, string format)
    {
        if (value is null) throw new ProtocolException(ProtocolErrorKind.RecordingProtocol, $"O DVR retornou uma resposta de gravações incompatível: {missing}.");
        try { return Stamp.Parse(value); }
        catch (RecordingFormatException) { throw new ProtocolException(ProtocolErrorKind.RecordingProtocol, $"O DVR retornou uma resposta de gravações incompatível: {format}."); }
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (_mode == DahuaWireMode.Dhip)
        {
            var response = await ExchangeAsync("global.logout", null, null, ct).ConfigureAwait(false);
            Check(response);
        }
        try { _client.Client.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
    }

    private Task<JsonObject> ExchangeAsync(string method, JsonNode? parameters, long? objectId, CancellationToken ct) =>
        ExchangeWithObjectAsync(method, parameters, objectId, ct);

    private Task<JsonObject> ExchangeObjectAsync(long objectId, string method, JsonNode? parameters, CancellationToken ct) =>
        ExchangeWithObjectAsync(method, parameters, objectId, ct);

    private async Task<JsonObject> ExchangeWithObjectAsync(string method, JsonNode? parameters, long? objectId, CancellationToken ct)
    {
        if (!_usable) throw new ProtocolException(ProtocolErrorKind.Closed, "Sessão encerrada após erro de comunicação.");
        _usable = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        try
        {
            var response = await ExchangeInnerAsync(method, parameters, objectId, deadline.Token).ConfigureAwait(false);
            _usable = true;
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProtocolException(ProtocolErrorKind.Timeout, "Tempo limite na comunicação com o DVR.");
        }
        catch (ProtocolException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            throw new ProtocolException(ProtocolErrorKind.Communication, $"Falha de comunicação com o DVR: {ex.Message}", -1, ex);
        }
    }

    private async Task<JsonObject> ExchangeInnerAsync(string method, JsonNode? parameters, long? objectId, CancellationToken ct)
    {
        var id = _id;
        _id = unchecked(_id + 1);
        var message = new JsonObject { ["id"] = id, ["session"] = _session, ["method"] = method, ["params"] = parameters?.DeepClone() };
        if (objectId is not null) message["object"] = objectId.Value;
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        if (bytes.Length > MaxPayload) throw ProtocolError();
        var head = new byte[32];
        var length = (uint)bytes.Length;
        if (_mode == DahuaWireMode.Dhip)
        {
            head[0] = 0x20; Encoding.ASCII.GetBytes("DHIP").CopyTo(head, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), _session);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), id);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), length);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(24), length);
        }
        else
        {
            head[0] = 0xf6;
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4), length);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), id);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), length);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(24), _session);
        }
        await WriteAsync(head, ct).ConfigureAwait(false);
        await WriteAsync(bytes, ct).ConfigureAwait(false);
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var (_, body) = await ReadFrameAsync(ct).ConfigureAwait(false);
            var end = body.Length;
            while (end > 0 && (body[end - 1] == 0 || body[end - 1] == (byte)'\n' || body[end - 1] == (byte)'\r')) end--;
            JsonObject response;
            try { response = JsonNode.Parse(body.AsSpan(0, end)) as JsonObject ?? throw ProtocolError(); }
            catch (JsonException) { throw ProtocolError(); }
            if (Json.Long(response["id"]) == id) return response;
            if (response["method"] is null) throw ProtocolError();
        }
        throw ProtocolError();
    }

    private async Task<(byte[] Header, byte[] Body)> ReadFrameAsync(CancellationToken ct)
    {
        var header = new byte[32];
        await _stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        uint length;
        if (_mode == DahuaWireMode.Dhip && header[0] == 0x20 && header[1] == 0 && header[2] == 0 && header[3] == 0 && header[4] == (byte)'D' && header[5] == (byte)'H' && header[6] == (byte)'I' && header[7] == (byte)'P')
        {
            length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24)) != length || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28)) != 0) throw ProtocolError();
        }
        else if (_mode == DahuaWireMode.Legacy && header[0] == 0xb0)
        {
            length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        }
        else if (_mode == DahuaWireMode.Legacy && header[0] == 0xf6)
        {
            length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16)) != length) throw ProtocolError();
        }
        else throw ProtocolError();
        if (length > MaxPayload) throw ProtocolError();
        var body = new byte[length];
        await _stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return (header, body);
    }

    private async Task WriteAsync(byte[] bytes, CancellationToken ct)
    {
        await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static void Check(JsonObject response)
    {
        if (Json.IsTrue(response["result"])) return;
        var code = Code(response);
        throw new ProtocolException(ProtocolErrorKind.Rejected, $"Método recusado pelo DVR (código {code}).", code);
    }

    private static long Code(JsonObject response) => Json.Long(Json.Object(response["error"])?["code"]) ?? -1;
    private static ProtocolException ProtocolError() => new(ProtocolErrorKind.Protocol, "Resposta de protocolo inválida ou não suportada.");

    public static string DigestPassword(string username, string password, string realm, string random)
    {
        var first = Md5Hex($"{username}:{realm}:{password}");
        return Md5Hex($"{username}:{random}:{first}");
    }

    private static string LegacyHash(string password)
    {
        var digest = MD5.HashData(Encoding.UTF8.GetBytes(password));
        var builder = new StringBuilder(8);
        for (var i = 0; i < digest.Length; i += 2)
        {
            var n = (digest[i] + digest[i + 1]) % 62;
            builder.Append((char)(n <= 9 ? n + '0' : n <= 35 ? n + 55 : n + 61));
        }
        return builder.ToString();
    }

    private static string Md5Hex(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text)));

    public async ValueTask DisposeAsync()
    {
        _usable = false;
        try { _stream.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
        await Task.CompletedTask.ConfigureAwait(false);
    }
}
