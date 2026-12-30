using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DvrNext.Core;

namespace DvrNext.Tests;

public class DahuaProtocolTests
{
    private static async Task<JsonObject> ReadDhip(NetworkStream stream)
    {
        var head = new byte[32];
        await stream.ReadExactlyAsync(head);
        Assert.Equal("DHIP", Encoding.ASCII.GetString(head, 4, 4));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16));
        var body = new byte[length];
        await stream.ReadExactlyAsync(body);
        return (JsonObject)JsonNode.Parse(body)!;
    }

    private static async Task WriteAllChunked(NetworkStream stream, byte[] bytes, int chunkSize)
    {
        for (var i = 0; i < bytes.Length; i += chunkSize)
            await stream.WriteAsync(bytes.AsMemory(i, Math.Min(chunkSize, bytes.Length - i)));
    }

    private static async Task ReplyDhip(NetworkStream stream, JsonNode payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var head = new byte[32];
        head[0] = 0x20; Encoding.ASCII.GetBytes("DHIP").CopyTo(head, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(24), (uint)bytes.Length);
        // Fragmentação deliberada: TCP não preserva mensagens.
        await WriteAllChunked(stream, head, 3);
        await WriteAllChunked(stream, bytes, 5);
    }

    private static async Task<(TcpListener Listener, Task Server)> StartServer(Func<NetworkStream, Task> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            await handler(stream);
        });
        await Task.Yield();
        return (listener, server);
    }

    private static NetworkStream Connect(TcpListener listener)
    {
        var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        return client.GetStream();
    }

    [Fact]
    public async Task Dhip_login_channels_keepalive_and_logout()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var login = await ReadDhip(stream);
            Assert.Equal("global.login", (string?)login["method"]);
            Assert.Equal("", (string?)login["params"]!["password"]);
            await ReplyDhip(stream, new JsonObject { ["id"] = login["id"]!.DeepClone(), ["session"] = 7, ["result"] = false, ["params"] = new JsonObject { ["realm"] = "fixture", ["random"] = "1234", ["encryption"] = "Default" } });
            var auth = await ReadDhip(stream);
            Assert.Equal("527F3F989AD9832FD14968DFC7208D70", (string?)auth["params"]!["password"]);
            await ReplyDhip(stream, new JsonObject { ["id"] = auth["id"]!.DeepClone(), ["session"] = 7, ["result"] = true, ["params"] = new JsonObject { ["keepAliveInterval"] = 20 } });
            var query = await ReadDhip(stream);
            Assert.Equal("configManager.getConfig", (string?)query["method"]);
            await ReplyDhip(stream, new JsonObject { ["id"] = query["id"]!.DeepClone(), ["result"] = true, ["params"] = new JsonObject { ["table"] = new JsonArray(new JsonObject(), new JsonObject { ["Name"] = "  Garagem  " }) } });
            var keep = await ReadDhip(stream);
            Assert.Equal("global.keepAlive", (string?)keep["method"]);
            await ReplyDhip(stream, new JsonObject { ["id"] = keep["id"]!.DeepClone(), ["result"] = true });
            var logout = await ReadDhip(stream);
            Assert.Equal("global.logout", (string?)logout["method"]);
            Assert.Null(logout["params"]);
            await ReplyDhip(stream, new JsonObject { ["id"] = logout["id"]!.DeepClone(), ["result"] = true });
        });
        await using var session = await DahuaClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, "admin", "test-only", DahuaWireMode.Dhip);
        var channels = await session.ChannelsAsync();
        Assert.Equal(2, channels.Count); Assert.Equal("Canal 01", channels[0].Name); Assert.Equal("Garagem", channels[1].Name);
        Assert.Equal(TimeSpan.FromSeconds(20), session.KeepAliveInterval);
        await session.KeepAliveAsync();
        await session.LogoutAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(10));
        listener.Stop();
    }

    [Fact]
    public async Task Dhip_finds_recording_intervals_and_cleans_up_on_success_and_rejection()
    {
        for (var testCase = 0; testCase < 7; testCase++)
        {
            var current = testCase;
            var rejected = current is 1 or 5;
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var login = await ReadDhip(stream);
                await ReplyDhip(stream, new JsonObject { ["id"] = login["id"]!.DeepClone(), ["session"] = 7, ["result"] = false, ["params"] = new JsonObject { ["realm"] = "fixture", ["random"] = "1234", ["encryption"] = "Default" } });
                var auth = await ReadDhip(stream);
                await ReplyDhip(stream, new JsonObject { ["id"] = auth["id"]!.DeepClone(), ["session"] = 7, ["result"] = true });
                var create = await ReadDhip(stream);
                Assert.Equal("mediaFileFind.factory.create", (string?)create["method"]);
                if (current == 6)
                {
                    await ReplyDhip(stream, new JsonObject { ["id"] = create["id"]!.DeepClone(), ["result"] = false, ["error"] = new JsonObject { ["code"] = 285409284 } });
                    return;
                }
                await ReplyDhip(stream, new JsonObject { ["id"] = create["id"]!.DeepClone(), ["result"] = 42 });
                var find = await ReadDhip(stream);
                Assert.Equal(42, (int?)find["object"]);
                Assert.Equal(1, (int?)find["params"]!["condition"]!["Channel"]);
                Assert.Equal("Main", (string?)find["params"]!["condition"]!["VideoStream"]);
                Assert.Equal("*", (string?)find["params"]!["condition"]!["Flags"]![0]);
                Assert.Equal("dav", (string?)find["params"]!["condition"]!["Types"]![0]);
                Assert.Null(find["params"]!["condition"]!["Stream"]);
                await ReplyDhip(stream, new JsonObject { ["id"] = find["id"]!.DeepClone(), ["result"] = !rejected, ["error"] = new JsonObject { ["code"] = current == 5 ? 285409284 : 123 } });
                if (!rejected)
                {
                    var next = await ReadDhip(stream);
                    Assert.Equal("mediaFileFind.findNextFile", (string?)next["method"]);
                    JsonObject parameters = current switch
                    {
                        2 => new JsonObject { ["found"] = 0 },
                        3 => new JsonObject { ["found"] = 0, ["infos"] = null },
                        4 => new JsonObject { ["found"] = 1, ["infos"] = null },
                        _ => new JsonObject { ["found"] = 1, ["infos"] = new JsonArray(new JsonObject { ["StartTime"] = "2026-10-26 10:00:00", ["EndTime"] = "2026-10-26 10:30:00", ["Flags"] = new JsonArray("Timing") }) },
                    };
                    await ReplyDhip(stream, new JsonObject { ["id"] = next["id"]!.DeepClone(), ["result"] = true, ["params"] = parameters });
                    if (current == 0)
                    {
                        var secondPage = await ReadDhip(stream);
                        Assert.Equal("mediaFileFind.findNextFile", (string?)secondPage["method"]);
                        await ReplyDhip(stream, new JsonObject { ["id"] = secondPage["id"]!.DeepClone(), ["result"] = true, ["params"] = new JsonObject { ["found"] = 0 } });
                    }
                }
                foreach (var method in new[] { "mediaFileFind.close", "mediaFileFind.destroy" })
                {
                    var close = await ReadDhip(stream);
                    Assert.Equal(method, (string?)close["method"]); Assert.Equal(42, (int?)close["object"]);
                    await ReplyDhip(stream, new JsonObject { ["id"] = close["id"]!.DeepClone(), ["result"] = true });
                }
            });
            await using var session = await DahuaClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, "admin", "test-only", DahuaWireMode.Dhip);
            var (start, end) = RecordingPeriod.Parse("2026-10-26 00:00:00", "2026-10-26 23:59:59");
            if (current == 6)
            {
                var ex = await Assert.ThrowsAsync<ProtocolException>(() => session.RecordingsAsync(1, start, end, 0));
                Assert.Equal(ProtocolErrorKind.Rejected, ex.Kind); Assert.Equal(285409284, ex.Code);
            }
            else if (current == 5) Assert.Empty(await session.RecordingsAsync(1, start, end, 0));
            else if (rejected)
            {
                var ex = await Assert.ThrowsAsync<ProtocolException>(() => session.RecordingsAsync(1, start, end, 0));
                Assert.Equal(ProtocolErrorKind.Rejected, ex.Kind); Assert.Equal(123, ex.Code);
            }
            else if (current == 4) Assert.Equal(ProtocolErrorKind.RecordingProtocol, (await Assert.ThrowsAsync<ProtocolException>(() => session.RecordingsAsync(1, start, end, 0))).Kind);
            else if (current is 2 or 3) Assert.Empty(await session.RecordingsAsync(1, start, end, 0));
            else
            {
                var items = await session.RecordingsAsync(1, start, end, 0);
                var item = Assert.Single(items); Assert.Equal("Timing", item.Kind); Assert.Equal(1, item.Channel);
                Assert.Equal("2026-10-26 10:30:00", item.End.Value);
            }
            await server.WaitAsync(TimeSpan.FromSeconds(10));
            listener.Stop();
        }
    }

    [Fact]
    public async Task Legacy_binary_login_uses_both_digests_and_closes_tcp_without_json_logout()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var head = new byte[32];
            await stream.ReadExactlyAsync(head);
            Assert.Equal(new byte[] { 0xa0, 1 }, head[..2]);
            var body = Encoding.ASCII.GetBytes("Realm:fixture\r\nRandom:1234\r\n");
            var reply = new byte[32]; reply[0] = 0xb0; reply[1] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4), (uint)body.Length);
            await stream.WriteAsync(reply); await stream.WriteAsync(body);
            await stream.ReadExactlyAsync(head);
            Assert.Equal(new byte[] { 0xa0, 5 }, head[..2]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
            var auth = new byte[length]; await stream.ReadExactlyAsync(auth);
            Assert.StartsWith("admin&&527F3F989AD9832FD14968DFC7208D70", Encoding.ASCII.GetString(auth));
            Assert.Equal(71, auth.Length);
            var ok = new byte[32]; ok[0] = 0xb0; ok[8] = 0; ok[9] = 8; BinaryPrimitives.WriteUInt32LittleEndian(ok.AsSpan(16), 7);
            await stream.WriteAsync(ok);
            var buffer = new byte[1];
            Assert.Equal(0, await stream.ReadAsync(buffer));
        });
        var session = await DahuaClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, "admin", "test-only", DahuaWireMode.Legacy);
        await session.LogoutAsync();
        await session.DisposeAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(10));
        listener.Stop();
    }

    [Fact]
    public async Task Binary_login_refusal_oversize_response_and_hash_vectors_are_rejected_safely()
    {
        Assert.Equal("527F3F989AD9832FD14968DFC7208D70", DahuaClient.DigestPassword("admin", "test-only", "fixture", "1234"));
        Assert.Equal("6QNMIQGe", DvripClient.SofiaHash("admin"));

        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream(); var head = new byte[32]; await stream.ReadExactlyAsync(head);
            Assert.Equal(new byte[] { 0xa0, 1 }, head[..2]);
            var challengeText = Encoding.ASCII.GetBytes("Realm:fixture\r\nRandom:1234\r\n");
            var challenge = new byte[32]; challenge[0] = 0xb0; challenge[1] = 1;
            BinaryPrimitives.WriteUInt32LittleEndian(challenge.AsSpan(4), (uint)challengeText.Length);
            await stream.WriteAsync(challenge); await stream.WriteAsync(challengeText);
            await stream.ReadExactlyAsync(head);
            Assert.Equal(new byte[] { 0xa0, 5 }, head[..2]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
            var auth = new byte[length]; await stream.ReadExactlyAsync(auth);
            var refusal = new byte[32]; refusal[0] = 0xb0; refusal[8] = 1; refusal[9] = 4; await stream.WriteAsync(refusal);
        });
        var error = await Assert.ThrowsAsync<ProtocolException>(() => DahuaClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, "admin", "invalid", DahuaWireMode.Legacy));
        Assert.Equal(ProtocolErrorKind.Authentication, error.Kind);
        await server.WaitAsync(TimeSpan.FromSeconds(10)); listener.Stop();

        var second = new TcpListener(IPAddress.Loopback, 0); second.Start();
        var hostile = Task.Run(async () =>
        {
            using var client = await second.AcceptTcpClientAsync();
            var stream = client.GetStream(); await ReadDhip(stream);
            var head = new byte[32]; head[0] = 0x20; Encoding.ASCII.GetBytes("DHIP").CopyTo(head, 4);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), uint.MaxValue);
            await stream.WriteAsync(head);
            try { await Task.Delay(200); } catch { }
        });
        var oversize = await Assert.ThrowsAnyAsync<ProtocolException>(() => DahuaClient.ConnectAsync((IPEndPoint)second.LocalEndpoint, "admin", "test-only", DahuaWireMode.Dhip));
        Assert.NotEqual(ProtocolErrorKind.Communication, oversize.Kind);
        await hostile.WaitAsync(TimeSpan.FromSeconds(10)); second.Stop();
    }
}
