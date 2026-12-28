using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using FakeDvr;

// DVR sintético para testes locais: login binário legado, canais, keep-alive e RTSP com imagens aleatórias.
var port = 37777; var rtspPort = 8554; var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
var failChannels = new HashSet<int>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length) int.TryParse(args[++i], out port);
    else if (args[i] == "--rtsp-port" && i + 1 < args.Length) int.TryParse(args[++i], out rtspPort);
    else if (args[i] == "--full-hd") FakeH264Stream.MainSize = (1920, 1080);
    else if (args[i] == "--channels" && i + 1 < args.Length) names = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    else if (args[i] == "--fail-channels" && i + 1 < args.Length)
    {
        foreach (var item in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(item, out var number) && number >= 1) failChannels.Add(number - 1);
    }
}
if (names.Length == 0) names = ["Entrada", "Garagem", "Pátio", "Recepção"];

RtspServer? rtsp = null;
if (rtspPort > 0)
{
    var ffmpeg = Environment.GetEnvironmentVariable("DVRNEXT_FFMPEG") ?? Environment.GetEnvironmentVariable("FFMPEG") ?? "ffmpeg";
    try
    {
        var encoder = await FakeH264Stream.FindEncoderAsync(ffmpeg);
        if (encoder is null) Console.Error.WriteLine("FakeDvr: o FFmpeg não foi encontrado ou não tem libx264 nem libopenh264; os canais ficarão sem vídeo. Aponte DVRNEXT_FFMPEG para outro FFmpeg.");
        rtsp = new RtspServer(rtspPort, names.Length, ffmpeg, failChannels);
        var failing = failChannels.Count > 0 ? $", canais sem vídeo: {string.Join(",", failChannels.Select(n => n + 1).Order())}" : "";
        Console.WriteLine($"FakeDvr RTSP ouvindo em rtsp://127.0.0.1:{rtsp.Port}/cam/realmonitor?channel=1&subtype=0 (H.264 sintético, {names.Length} canais{failing}, FFmpeg: {ffmpeg}).");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"FakeDvr: não foi possível abrir o RTSP na porta {rtspPort}: {ex.Message}");
    }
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
if (rtsp is not null) await rtsp.DisposeAsync();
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
            var recordingSent = false;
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
                else if (method == "global.getCurrentTime") response["params"] = new JsonObject { ["time"] = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}" };
                else if (method == "mediaFileFind.factory.create") response["result"] = 42;
                else if (method == "mediaFileFind.findFile") recordingSent = false;
                else if (method == "mediaFileFind.findNextFile" && !recordingSent)
                {
                    // Uma gravação simulada, do começo do dia até agora.
                    recordingSent = true;
                    var now = DateTime.Now;
                    response["params"] = new JsonObject { ["found"] = 1, ["infos"] = new JsonArray(new JsonObject { ["StartTime"] = $"{now:yyyy-MM-dd} 00:00:00", ["EndTime"] = $"{now:yyyy-MM-dd HH:mm:ss}", ["Flags"] = new JsonArray("Timing") }) };
                }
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
