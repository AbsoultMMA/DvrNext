using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using DvrNext.Core;
using DvrNext.Media.Live;
using DvrNext.Media.Recording;
using DvrNext.Server;

namespace DvrNext.Tests;

public partial class AppFlowTests
{
    [Fact]
    public async Task Server_sends_pictures_only_of_allowed_cameras_and_stops_converting_when_nobody_watches()
    {
        await using var server = await RunningServer.StartAsync();
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id;
        server.State.SaveUser(null, "Ana", "senha-da-ana", false, false, [new(loja, 0)]);
        var (_, cookie, _) = await server.LoginAsync("Ana", "senha-da-ana");
        async Task<ClientWebSocket> Watch(int channel)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Cookie", cookie); socket.Options.SetRequestHeader("Origin", server.Origin);
            try { await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Options.Port}/api/video?device={loja}&channel={channel}&hd=true&imagens=true"), CancellationToken.None); return socket; }
            catch { socket.Dispose(); throw; }
        }
        await Assert.ThrowsAsync<WebSocketException>(() => Watch(1));

        using var first = await Watch(0); using var second = await Watch(0);
        foreach (var socket in new[] { first, second })
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var buffer = new byte[4096]; WebSocketReceiveResult got;
            do got = await socket.ReceiveAsync(buffer, timeout.Token); while (got.MessageType != WebSocketMessageType.Binary);
            Assert.Equal(new byte[] { 0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9 }, buffer[..got.Count]);
        }
        // Duas telas dividem a mesma conversão, feita do vídeo leve mesmo quando a tela pede HD.
        Assert.Equal(1, server.State.Images.Count);
        Assert.False(Assert.Single(server.State.Hub.Streams).Key.Hd);
        first.Abort(); second.Abort();
        // O conversor fica vivo um instante depois da última tela, para o rodízio/reconexão não recriar o FFmpeg.
        await Task.Delay(300);
        Assert.Equal(1, server.State.Images.Count);
        await WaitUntilAsync(() => server.State.Images.Count == 0);
    }

    [Fact]
    public async Task Server_protects_and_unprotects_recording_ranges()
    {
        await using var server = await RunningServer.StartAsync();
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id;
        var day = new DateTime(2026, 12, 24, 8, 0, 0);
        RecordingTests.AddRecording(server.Options.RecordingsDirectory, day, 60, device: loja);
        var (admin, _, _) = await server.LoginAsync("admin", "senha-admin");
        var range = new { device = loja, channel = 0, inicio = "2026-12-24T08:00:00", fim = "2026-12-24T08:01:00", proteger = true };
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/admin/proteger", range)).StatusCode);
        Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/admin/protegidos")).EnumerateArray());
        Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/admin/protegidos")).EnumerateArray());
        var off = new { device = loja, channel = 0, inicio = "2026-12-24T08:00:00", fim = "2026-12-24T08:01:00", proteger = false };
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/admin/proteger", off)).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("/api/admin/protegidos")).EnumerateArray());
    }

    [Fact]
    public async Task Server_panel_choices_are_checked_saved_and_shown_before_login_only_as_name_and_colors()
    {
        await using var server = await RunningServer.StartAsync();
        var (admin, _, _) = await server.LoginAsync("admin", "senha-admin");
        server.State.SaveUser(null, "Ana", "senha-da-ana", true, true, []);
        var (ana, _, _) = await server.LoginAsync("Ana", "senha-da-ana");
        var choice = new { name = " Loja do Centro ", theme = "escuro", color = "azul", start = "saude", cards = new[] { "cpu", "b-dias", "cpu" }, bar = new[] { "rede" } };
        foreach (var path in new[] { "aparencia", "atualizacao/modo", "atualizacao/procurar", "atualizacao/instalar" }) Assert.Equal(HttpStatusCode.Unauthorized, (await ana.PostAsJsonAsync("/api/admin/" + path, choice)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/admin/aparencia", choice)).StatusCode);
        foreach (var wrong in new object[] { new { theme = "rosa" }, new { color = "url(x)" }, new { start = "acesso" }, new { name = new string('a', 41) }, new { cards = new[] { "<b>" } }, new { bar = Enumerable.Range(0, 61).Select(i => "n" + i) } })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/aparencia", wrong)).StatusCode);

        var panel = await admin.GetFromJsonAsync<JsonElement>("/api/admin/painel");
        Assert.Equal(["cpu", "b-dias"], panel.GetProperty("aparencia").GetProperty("cards").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(ServerStatistics.Days, panel.GetProperty("estatisticas").GetProperty("gravacoes").GetProperty("porDia").GetArrayLength());
        using var visitor = new HttpClient { BaseAddress = new Uri(server.Origin) };
        var open = await visitor.GetStringAsync("/api/estado");
        Assert.Contains("Loja do Centro", open); Assert.Contains("azul", open); Assert.DoesNotContain("b-dias", open);

        // Sem o serviço do sistema, o servidor não finge que consegue se atualizar.
        Assert.False(panel.GetProperty("atualizacao").GetProperty("instala").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/atualizacao/instalar", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/admin/atualizacao/modo", new { modo = "auto" })).StatusCode);
        Assert.Equal(UpdateModes.Auto, server.State.UpdateMode);
    }

    [Fact]
    public void Server_statistics_add_up_recordings_by_day_and_camera_and_read_the_linux_processor()
    {
        var today = new DateOnly(2026, 12, 26); const long gb = 1L << 30;
        RecordingFile File(int day, long device, long bytes) => new("x", device, 0, new DateTime(2026, 12, day, 8, 0, 0), bytes);
        var data = JsonSerializer.SerializeToElement(ServerStatistics.Summarize([File(1, 1, gb), File(26, 1, gb), File(26, 2, 3 * gb)], today));
        Assert.Equal(3, data.GetProperty("arquivos").GetInt32());
        Assert.Equal("01/12/2026", data.GetProperty("maisAntiga").GetString());
        var days = data.GetProperty("porDia").EnumerateArray().ToList();
        Assert.Equal("26/12", days[^1].GetProperty("dia").GetString()); Assert.Equal(4, days[^1].GetProperty("gb").GetDouble()); Assert.Equal(0, days[0].GetProperty("gb").GetDouble());
        Assert.Equal([2, 1], data.GetProperty("porCamera").EnumerateArray().Select(c => c.GetProperty("device").GetInt32()));
        Assert.Equal((60L, 100L), ServerStatistics.ParseProcessor("cpu  30 5 20 35 5 2 3 0 9 9"));
        Assert.Equal(default, ServerStatistics.ParseProcessor("nada"));
        // Telas salvas pela versão anterior continuam em vídeo.
        Assert.False(JsonSerializer.Deserialize<TvView>("""{"Slug":"a","Name":"A","Columns":0,"Hd":true,"Cameras":[]}""")!.Images);
    }

    [Fact]
    public async Task Picture_reader_splits_images_cut_at_any_point()
    {
        byte[] stream = [9, 0xFF, 0xD9, 0xFF, 0xD8, 1, 0xFF, 0x00, 0xFF, 0xD9, 0xFF, 0xD8, 2, 0xFF, 0xD9, 0xFF, 0xD8, 3];
        foreach (var size in new[] { 1, 2, 3, 100 })
        {
            var pictures = new List<byte[]>();
            await foreach (var picture in JpegFrames.ReadAsync(new SlowStream(stream, size))) pictures.Add(picture);
            Assert.Equal([[0xFF, 0xD8, 1, 0xFF, 0x00, 0xFF, 0xD9], [0xFF, 0xD8, 2, 0xFF, 0xD9]], pictures);
        }
    }

    private sealed class SlowStream(byte[] data, int size) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }
}
