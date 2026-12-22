using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

// DVR sintético para testes locais: login binário legado, canais e keep-alive (sem RTSP).
var port = 37777; var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length) int.TryParse(args[++i], out port);
    else if (args[i] == "--channels" && i + 1 < args.Length) names = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
var listener = new TcpListener(IPAddress.Loopback, port);
listener.Start();
Console.WriteLine($"FakeDvr ouvindo em 127.0.0.1:{port} com {names.Length} canais. Ctrl+C para encerrar.");
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); listener.Stop(); };
var handlers = new List<Task>();
try
{
    while (!shutdown.IsCancellationRequested)
    {
        TcpClient client;
        try { client = await listener.AcceptTcpClientAsync(shutdown.Token); } catch { break; }
        handlers.Add(Task.Run(() => HandleAsync(client, names)));
    }
}
catch (OperationCanceledException) { }
Console.WriteLine("FakeDvr encerrado.");

static void WriteUInt(byte[] buffer, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);

static async Task HandleAsync(TcpClient client, string[] names)
{
    using (client)
    {
        try
        {
            var stream = client.GetStream(); var head = new byte[32]; var ct = CancellationToken.None;
            await stream.ReadExactlyAsync(head, ct);
            if (head[0] != 0xa0 || head[1] != 1) return;
            var challengeBody = Encoding.ASCII.GetBytes("Realm:fixture\r\nRandom:1234\r\n");
            var challenge = new byte[32]; challenge[0] = 0xb0; challenge[1] = 1; WriteUInt(challenge, 4, (uint)challengeBody.Length);
            await stream.WriteAsync(challenge, ct); await stream.WriteAsync(challengeBody, ct);
            await stream.ReadExactlyAsync(head, ct);
            if (head[0] != 0xa0 || head[1] != 5) return;
            var auth = new byte[(int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4))]; await stream.ReadExactlyAsync(auth, ct);
            var accepted = new byte[32]; accepted[0] = 0xb0; accepted[8] = 0; accepted[9] = 8; WriteUInt(accepted, 16, 7);
            await stream.WriteAsync(accepted, ct);
            Console.WriteLine("Login binário aceito.");
            while (true)
            {
                await stream.ReadExactlyAsync(head, ct);
                if (head[0] != 0xf6) return;
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
                var body = new byte[length]; await stream.ReadExactlyAsync(body, ct);
                var request = (JsonObject)JsonNode.Parse(body)!;
                var id = request["id"]!.GetValue<long>();
                var method = (string?)request["method"];
                Console.WriteLine($"Pedido: {method}");
                var response = new JsonObject { ["id"] = id, ["session"] = 7, ["result"] = true };
                if (method == "configManager.getConfig")
                {
                    var table = new JsonArray();
                    foreach (var name in names) table.Add(new JsonObject { ["Name"] = name });
                    response["params"] = new JsonObject { ["table"] = table };
                }
                else if (method is "global.keepAlive" or "mediaFileFind.close" or "mediaFileFind.destroy") { }
                else if (method == "mediaFileFind.factory.create") response["result"] = 42;
                else if (method == "mediaFileFind.findFile") { }
                else if (method == "mediaFileFind.findNextFile") response["params"] = new JsonObject { ["found"] = 0 };
                else { response["result"] = false; response["error"] = new JsonObject { ["code"] = 123 }; }
                var payload = Encoding.UTF8.GetBytes(response.ToJsonString());
                var reply = new byte[32]; reply[0] = 0xf6;
                WriteUInt(reply, 4, (uint)payload.Length); WriteUInt(reply, 8, (uint)id); WriteUInt(reply, 16, (uint)payload.Length); WriteUInt(reply, 24, 7);
                await stream.WriteAsync(reply, ct); await stream.WriteAsync(payload, ct);
            }
        }
        catch (Exception) { }
    }
}
