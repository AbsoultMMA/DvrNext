using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DvrNext.Core;

namespace DvrNext.Tests;

public class DvripProtocolTests
{
    private static async Task<(ushort Command, uint Sequence, JsonObject Payload)> ReadRequest(NetworkStream stream)
    {
        var head = new byte[20]; await stream.ReadExactlyAsync(head);
        Assert.Equal(0xff, head[0]);
        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16));
        var body = new byte[length]; await stream.ReadExactlyAsync(body);
        Assert.Equal((byte)'\n', body[^2]); Assert.Equal(0, body[^1]);
        return (BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(14)), BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8)), (JsonObject)JsonNode.Parse(body.AsSpan(0, length - 2))!);
    }

    private static async Task Reply(NetworkStream stream, ushort command, uint sequence, JsonNode value)
    {
        var payload = Encoding.UTF8.GetBytes(value.ToJsonString());
        var bytes = new byte[payload.Length + 2]; payload.CopyTo(bytes, 0); bytes[^2] = (byte)'\n'; bytes[^1] = 0;
        var head = new byte[20]; head[0] = 0xff;
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(14), (ushort)(command + 1));
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), (uint)bytes.Length);
        for (var i = 0; i < head.Length; i += 3) await stream.WriteAsync(head.AsMemory(i, Math.Min(3, head.Length - i)));
        await stream.WriteAsync(bytes);
    }

    [Fact]
    public async Task Dvrip_login_discovers_channels_keeps_alive_and_logs_out()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var (command, sequence, payload) = await ReadRequest(stream);
            Assert.Equal(1000, command); Assert.Equal("6QNMIQGe", (string?)payload["PassWord"]); Assert.Equal("DVRIP-Web", (string?)payload["LoginType"]);
            await Reply(stream, command, sequence, new JsonObject { ["Ret"] = 100, ["SessionID"] = "0x00000007", ["AliveInterval"] = 20, ["ChannelNum"] = 2 });
            (command, sequence, payload) = await ReadRequest(stream);
            Assert.Equal(1042, command); Assert.Equal("0x00000007", (string?)payload["SessionID"]);
            await Reply(stream, command, sequence, new JsonObject { ["Ret"] = 100, ["ChannelTitle"] = new JsonArray("  Entrada  ", "") });
            (command, sequence, payload) = await ReadRequest(stream); Assert.Equal(1006, command); Assert.Equal("KeepAlive", (string?)payload["Name"]);
            await Reply(stream, command, sequence, new JsonObject { ["Ret"] = 100 });
            (command, sequence, payload) = await ReadRequest(stream); Assert.Equal(1002, command);
            await Reply(stream, command, sequence, new JsonObject { ["Ret"] = 100 });
        });
        await using var session = await DvripClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, "admin", "admin");
        var channels = await session.ChannelsAsync();
        Assert.Equal("Entrada", channels[0].Name); Assert.Equal("Canal 02", channels[1].Name);
        Assert.Equal(TimeSpan.FromSeconds(20), session.KeepAliveInterval);
        await session.KeepAliveAsync();
        await session.LogoutAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(10)); listener.Stop();
    }

    [Fact]
    public async Task Dvrip_authentication_failure_is_not_reported_as_online()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var (command, sequence, _) = await ReadRequest(stream);
            await Reply(stream, command, sequence, new JsonObject { ["Ret"] = 203 });
        });
        var error = await Assert.ThrowsAsync<ProtocolException>(() => DvripClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, "admin", "invalid"));
        Assert.Equal(ProtocolErrorKind.Rejected, error.Kind); Assert.Equal(203, error.Code);
        await server.WaitAsync(TimeSpan.FromSeconds(10)); listener.Stop();
    }
}
