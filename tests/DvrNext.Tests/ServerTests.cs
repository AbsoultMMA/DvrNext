using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DvrNext.Core;
using DvrNext.App.ViewModels;
using DvrNext.Media;
using DvrNext.Media.Live;
using DvrNext.Media.Recording;
using DvrNext.Server;

namespace DvrNext.Tests;

public partial class AppFlowTests
{
    private static readonly LiveHubPolicy FastHub = new() { Linger = TimeSpan.FromMilliseconds(200), RetryDelays = [TimeSpan.FromMilliseconds(100)] };

    private static LiveHub CreateHub(string ffmpeg) =>
        new(() => ffmpeg, (key, _) => Task.FromResult($"rtsp://u:p@127.0.0.1/cam?channel={key.Channel + 1}&subtype={(key.Hd ? 0 : 1)}"), FastHub);

    private static async Task<LiveMessage> NextChunkAsync(LiveSubscription viewer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true) if (await viewer.Reader.ReadAsync(timeout.Token) is { Chunk: not null } message) return message;
    }

    [Fact]
    public async Task Server_hub_shares_one_connection_and_starts_late_viewers_on_a_keyframe()
    {
        var ffmpeg = CopyFakeFfmpeg("live"); var directory = Path.GetDirectoryName(ffmpeg)!;
        await using var hub = CreateHub(ffmpeg);
        var first = hub.Subscribe(new LiveKey(1, 0, false));
        Assert.True((await NextChunkAsync(first)).Chunk!.IsInit);
        for (var i = 0; i < 8; i++) await NextChunkAsync(first);
        var second = hub.Subscribe(new LiveKey(1, 0, false));
        Assert.True((await NextChunkAsync(second)).Chunk!.IsInit);
        Assert.True((await NextChunkAsync(second)).Chunk!.IsKeyframe);
        Assert.Equal(2, Assert.Single(hub.Streams).Viewers);
        Assert.Single(ReadLiveAttempts(directory));

        first.Dispose();
        await NextChunkAsync(second);
        second.Dispose();
        await WaitUntilAsync(() => hub.Streams.Count == 0);
        using var again = hub.Subscribe(new LiveKey(1, 0, false));
        Assert.True((await NextChunkAsync(again)).Chunk!.IsInit);
        Assert.Equal(2, ReadLiveAttempts(directory).Count);
    }

    [Fact]
    public async Task Server_hub_sends_one_login_for_a_wrong_password_and_recovers_when_the_device_is_saved()
    {
        var ffmpeg = CopyFakeFfmpeg("live"); var directory = Path.GetDirectoryName(ffmpeg)!;
        File.WriteAllText(Path.Combine(directory, "deny-auth"), "");
        await using var hub = CreateHub(ffmpeg);
        var viewers = Enumerable.Range(0, 6).Select(c => hub.Subscribe(new LiveKey(1, (ushort)c, false))).ToList();
        await WaitUntilAsync(() => hub.Streams.All(s => s.Status.Contains("Senha recusada")));
        await Task.Delay(400);
        Assert.Single(ReadLiveAttempts(directory));

        File.Delete(Path.Combine(directory, "deny-auth"));
        hub.ResetDevice(1);
        // As telas antigas são encerradas e a página se inscreve de novo.
        foreach (var viewer in viewers) { while (viewer.Reader.TryRead(out _)) { } await viewer.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(5)); viewer.Dispose(); }
        using var back = hub.Subscribe(new LiveKey(1, 0, false));
        Assert.True((await NextChunkAsync(back)).Chunk!.IsInit);
    }

    [Fact]
    public void Server_access_creates_the_password_once_limits_guesses_and_can_revoke_a_tv()
    {
        var config = new ServerConfig(); var saves = 0;
        var access = new AccessControl(config, () => saves++);
        Assert.True(access.NeedsPassword);
        Assert.Throws<ServerException>(() => access.Setup(""));
        var small = new AccessControl(new ServerConfig(), () => { });
        Assert.Equal(Role.Admin, small.RoleOf(small.Setup("1")));
        Assert.Equal(Role.Admin, access.RoleOf(access.Setup("senha-teste")));
        Assert.False(access.NeedsPassword);
        Assert.DoesNotContain("senha-teste", JsonSerializer.Serialize(config));
        Assert.Throws<ServerException>(() => access.Setup("outra-senha"));

        for (var i = 0; i < 5; i++) Assert.Equal(401, Assert.Throws<ServerException>(() => access.Login("errada", "b")).Status);
        Assert.Equal(429, Assert.Throws<ServerException>(() => access.Login("senha-teste", "b")).Status);
        var session = access.Login("senha-teste", "c");
        access.Logout(session);
        Assert.Equal(Role.None, access.RoleOf(session));

        var (secret, pairing) = access.StartPairing();
        Assert.Null(access.ClaimPairing(secret));
        access.ApprovePairing(pairing, "Sala");
        var tv = access.ClaimPairing(secret)!;
        Assert.Equal(Role.Tv, access.RoleOf(tv));
        Assert.Equal(410, Assert.Throws<ServerException>(() => access.ClaimPairing(secret)).Status);
        Assert.Equal(Role.Tv, new AccessControl(config, () => { }).RoleOf(tv));
        var old = access.Login("senha-teste", "d");
        Assert.Equal(400, Assert.Throws<ServerException>(() => access.ChangePassword("errada", "senha-nova-1", "d")).Status);
        Assert.Throws<ServerException>(() => access.ChangePassword("senha-teste", "", "d"));
        Assert.Equal(Role.Admin, access.RoleOf(access.ChangePassword("senha-teste", "senha-nova-1", "d")));
        Assert.Equal((Role.None, Role.Tv), (access.RoleOf(old), access.RoleOf(tv)));
        Assert.Throws<ServerException>(() => access.Login("senha-teste", "e"));
        access.Login("senha-nova-1", "e");
        access.RevokeTv(access.Tvs.Single().Id);
        Assert.Equal(Role.None, access.RoleOf(tv));
        Assert.Equal(4, saves);
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Server_views_fail_closed_and_are_immutable_for_readers()
    {
        await using var server = await RunningServer.StartAsync();
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id;
        var slug = server.State.SaveView(null, "Tela", 0, false, [new(loja, 0)]);
        Assert.Empty(server.State.ViewsFor(new Visitor(Role.None)));
        Assert.Null(server.State.ViewFor(new Visitor(Role.None), slug));
        Assert.Single(server.State.ViewsFor(new Visitor(Role.Tv)));
        var snapshot = server.State.Views.Single(v => v.Slug == slug);
        snapshot.Cameras.Clear();
        Assert.Single(server.State.Views.Single(v => v.Slug == slug).Cameras);
        server.State.DeleteDevice(loja);
        Assert.Empty(server.State.Views.Single(v => v.Slug == slug).Cameras);
        Assert.Single(server.State.ViewsFor(new Visitor(Role.Tv)));
    }

    [Fact]
    public void Server_pairing_is_rate_limited_and_evicts_oldest_instead_of_blocking_new_tv()
    {
        var access = new AccessControl(new ServerConfig(), () => { });
        var first = access.StartPairing("192.0.2.1");
        for (var i = 1; i < 10; i++) access.StartPairing("192.0.2.1");
        Assert.Equal(429, Assert.Throws<ServerException>(() => access.StartPairing("192.0.2.1")).Status);
        for (var i = 0; i < 12; i++) access.StartPairing("192.0.2." + (i + 2));
        Assert.Equal(410, Assert.Throws<ServerException>(() => access.ClaimPairing(first.Secret)).Status);
        var fresh = access.StartPairing("192.0.2.50");
        Assert.Null(access.ClaimPairing(fresh.Secret));
    }

    [Fact]
    public async Task Server_serves_only_allowed_cameras_to_a_paired_tv()
    {
        using var ffmpeg = new FakeFfmpegEnvironment();
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-srv-" + Guid.NewGuid().ToString("N"));
        var options = new ServerOptions(folder, Path.Combine(folder, "gravacoes"), "127.0.0.1", FreePort());
        Directory.CreateDirectory(folder);
        using (var store = DvrNextStore.Open(options.DatabasePath))
            store.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa"), new(1, "Pátio")] }, "segredo-dvr")]);
        try
        {
            await using var app = ServerHost.Build(options);
            await app.StartAsync();
            var state = (ServerState)app.Services.GetService(typeof(ServerState))!;
            var origin = $"http://127.0.0.1:{options.Port}";
            HttpClient Client() { var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(origin) }; client.DefaultRequestHeaders.Add("Origin", origin); return client; }
            using var admin = Client(); using var tv = Client();

            foreach (var path in new[] { "/admin", "/tv/qualquer", "/tv.js", "/admin.css", "/licenca" }) Assert.Equal(HttpStatusCode.OK, (await tv.GetAsync(path)).StatusCode);
            foreach (var path in new[] { "/api/admin/painel", "/api/tv/telas", "/api/video?device=1&channel=0&hd=false" }) Assert.Equal(HttpStatusCode.Unauthorized, (await tv.GetAsync(path)).StatusCode);
            using (var foreign = new HttpClient { BaseAddress = new Uri(origin) })
            {
                foreign.DefaultRequestHeaders.Add("Origin", "http://outro.example");
                Assert.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsJsonAsync("/api/configurar", new { senha = "senha-teste" })).StatusCode);
            }
            Assert.True((await admin.PostAsJsonAsync("/api/configurar", new { senha = "senha-teste" })).IsSuccessStatusCode);
            var created = await (await admin.PostAsJsonAsync("/api/admin/tela", new { nome = "Loja São João", colunas = 0, hd = false, cameras = new[] { new { device = 1, channel = 0 } } })).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("loja-sao-joao", created.GetProperty("slug").GetString());
            Assert.DoesNotContain("segredo-dvr", await admin.GetStringAsync("/api/admin/painel"));

            var pairing = await (await tv.PostAsJsonAsync("/api/tv/parear", new { })).Content.ReadFromJsonAsync<JsonElement>();
            Assert.True((await admin.PostAsJsonAsync("/api/admin/tv", new { codigo = pairing.GetProperty("codigo").GetString(), nome = "Sala" })).IsSuccessStatusCode);
            var claimed = await tv.PostAsJsonAsync("/api/tv/parear/estado", new { segredo = pairing.GetProperty("segredo").GetString() });
            var cookie = claimed.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("httponly", cookie);
            Assert.Contains("Caixa", await tv.GetStringAsync("/api/tv/tela/loja-sao-joao"));
            Assert.Equal(HttpStatusCode.Unauthorized, (await tv.GetAsync("/api/admin/painel")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await tv.GetAsync("/api/admin/linha?device=1&channel=0&dia=2026-12-24")).StatusCode);
            var range = new { device = 1, channel = 0, inicio = "2026-12-24T08:00:00", fim = "2026-12-24T08:01:00", proteger = true };
            foreach (var path in new[] { "corte", "proteger" })
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await tv.PostAsJsonAsync("/api/admin/" + path, range)).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/" + path, range)).StatusCode);
            }
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/admin/corte/..%2f..%2fdvrnext-server.db")).StatusCode);

            async Task<ClientWebSocket> Watch(int channel, string from)
            {
                var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Cookie", cookie.Split(';')[0]); socket.Options.SetRequestHeader("Origin", from);
                try { await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{options.Port}/api/video?device=1&channel={channel}&hd=false"), CancellationToken.None); return socket; }
                catch { socket.Dispose(); throw; }
            }
            // O canal 1 existe, mas não está em nenhuma tela.
            await Assert.ThrowsAsync<WebSocketException>(() => Watch(1, origin));
            await Assert.ThrowsAsync<WebSocketException>(() => Watch(0, "http://outro.example"));
            using (var video = await Watch(0, origin))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var buffer = new byte[4096]; var sawMime = false; WebSocketReceiveResult part;
                while ((part = await video.ReceiveAsync(buffer, timeout.Token)).MessageType == WebSocketMessageType.Text) sawMime |= Encoding.UTF8.GetString(buffer, 0, part.Count).Contains("mime");
                Assert.True(sawMime);
                Assert.Equal("ftyp", Encoding.ASCII.GetString(buffer, 4, 4));
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/admin/linha?device=1&channel=0&dia=../..")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/admin/arquivo?device=1&channel=0&dia=2026-12-24&hora=../x")).StatusCode);
            Assert.True((await admin.DeleteAsync("/api/admin/dvr/1")).IsSuccessStatusCode);
            Assert.Empty(state.Views.Single().Cameras);
            await app.StopAsync();
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Server_watches_a_recorded_camera_without_a_second_connection()
    {
        var ffmpeg = CopyFakeFfmpeg("live"); var directory = Path.GetDirectoryName(ffmpeg)!;
        var folder = Path.Combine(directory, "gravacoes");
        var device = new Device(1, new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa")] });
        var settings = new RecordingSettings { Folder = folder, Cameras = [new() { Device = 1, Channel = 0, Mode = RecordingMode.Continuous, Hd = true }] };
        await using var recorder = new RecordingService(_ => "p", () => ffmpeg, 554, new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(50), StopGrace = TimeSpan.FromSeconds(2) }, freeBytes: _ => 1L << 50, shareLive: true);
        await using var hub = new LiveHub(() => ffmpeg, (key, _) => Task.FromResult($"rtsp://u:p@127.0.0.1/cam?channel={key.Channel + 1}&subtype={(key.Hd ? 0 : 1)}"), FastHub, (key, connecting) => recorder.Feed(key.Device, key.Channel, key.Hd, connecting));

        // Já assistindo quando a gravação começa: solta a própria conexão e passa para a da gravação.
        using var viewer = hub.Subscribe(new LiveKey(1, 0, true));
        await NextChunkAsync(viewer);
        var own = Assert.Single(ReadLiveAttempts(directory)).Pid;
        recorder.Apply(settings, [device]);
        await WaitUntilAsync(() => ReadLiveAttempts(directory).Count == 2 && !IsAlive(own));
        LiveMessage message;
        do message = await NextChunkAsync(viewer); while (!message.Chunk!.IsInit);
        Assert.True((await NextChunkAsync(viewer)).Chunk!.IsKeyframe);

        // Outra qualidade não pode usar o vídeo da gravação.
        using (var sd = hub.Subscribe(new LiveKey(1, 0, false))) { await NextChunkAsync(sd); Assert.Equal(3, ReadLiveAttempts(directory).Count); }

        // A gravação para: a tela volta a ter conexão própria, sem ficar preta.
        settings.Cameras[0].Mode = RecordingMode.Off;
        recorder.ApplySettings(settings);
        await WaitUntilAsync(() => ReadLiveAttempts(directory).Count == 4);
        do message = await NextChunkAsync(viewer); while (!message.Chunk!.IsInit);
        Assert.Single(Directory.GetFiles(directory, "quit-*.log"));
    }

    private static bool IsAlive(int pid) { try { using var process = System.Diagnostics.Process.GetProcessById(pid); return !process.HasExited; } catch (ArgumentException) { return false; } }

    [Fact]
    public void Server_alerts_wait_ignore_flapping_and_do_not_report_removed_items_as_recovered()
    {
        var tracker = new AlertTracker(); var start = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc); var delay = TimeSpan.FromMinutes(3);
        List<string> Step(double minute, bool? bad) => tracker.Step(start.AddMinutes(minute), new Dictionary<string, AlertCondition> { ["a"] = new(bad, "caiu", "voltou") }, delay);
        Assert.Empty(Step(0, true)); Assert.Empty(Step(2, true)); Assert.Empty(Step(2.5, false)); Assert.Empty(Step(4, true)); Assert.Empty(Step(6, true));
        Assert.Equal(["caiu"], Step(7, true));
        Assert.Empty(Step(60, true));
        Assert.Empty(Step(61, false)); Assert.Empty(Step(62, null)); Assert.Empty(Step(65, false));
        Assert.Equal(["voltou"], Step(68, false));
        Step(70, true); Assert.Equal(["caiu"], Step(73, true));
        Assert.Empty(tracker.Step(start.AddMinutes(90), new Dictionary<string, AlertCondition>(), delay));
        Assert.Empty(Step(91, false)); Assert.Empty(Step(100, false));
    }

    [Fact]
    public async Task Server_alerts_find_the_chat_send_a_test_and_never_expose_the_secrets()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-srv-" + Guid.NewGuid().ToString("N"));
        var port = FreePort(); var received = new List<string>(); var token = "123456:" + new string('A', 35);
        using var telegram = new HttpListener(); telegram.Prefixes.Add($"http://localhost:{port}/"); telegram.Start();
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var call = await telegram.GetContextAsync();
                    using var reader = new StreamReader(call.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync();
                    lock (received) received.Add(call.Request.RawUrl + " " + body);
                    if (!call.Request.RawUrl!.Contains(token)) call.Response.StatusCode = 401;
                    call.Response.OutputStream.Write(Encoding.UTF8.GetBytes("""{"ok":true,"result":[{"message":{"chat":{"id":-42,"title":"Família"}}}]}"""));
                    call.Response.Close();
                }
            }
            catch (Exception) { }
        });
        try
        {
            var options = new ServerOptions(folder, Path.Combine(folder, "g"), TelegramUrl: $"http://localhost:{port}");
            await using var state = new ServerState(options);
            Assert.Throws<ServerException>(() => state.SaveAlerts(new AlertSettings { TelegramToken = "../x" }));
            Assert.Equal([("-42", "Família")], await state.Alerting.FindChatsAsync(state.PrepareAlerts(new AlertSettings { TelegramToken = token }), default));
            Assert.Throws<ServerException>(() => state.SaveAlerts(new AlertSettings { Telegram = true, TelegramToken = token }));
            state.SaveAlerts(new AlertSettings { Telegram = true, TelegramToken = token, TelegramChat = "-42", SmtpHost = "mail.example", SmtpUser = "u", SmtpPassword = "segredo-email" });
            using (var store = DvrNextStore.Open(options.DatabasePath)) { var saved = store.GetSetting("server")!; Assert.DoesNotContain(token, saved); Assert.DoesNotContain("segredo-email", saved); }
            // Campos de senha vazios mantêm o que já foi salvo, mas não para outro servidor de e-mail.
            await state.Alerting.TestAsync(state.PrepareAlerts(new AlertSettings { Telegram = true, TelegramChat = "-42", SmtpHost = "mail.example", SmtpUser = "u" }), default);
            Assert.Contains(received, r => r.Contains("sendMessage") && r.Contains("-42"));
            Assert.Throws<ServerException>(() => state.PrepareAlerts(new AlertSettings { SmtpHost = "outro.example", SmtpUser = "u" }));
            Assert.Throws<ServerException>(() => state.PrepareAlerts(new AlertSettings { Email = true, SmtpHost = "m", SmtpPort = 465, EmailTo = "a@b.c" }));
            var refused = await Assert.ThrowsAsync<ServerException>(() => state.Alerting.TestAsync(state.PrepareAlerts(new AlertSettings { Telegram = true, TelegramChat = "1", TelegramToken = "999999:" + new string('B', 35) }), default));
            Assert.DoesNotContain("999999", refused.Message);
        }
        finally { telegram.Stop(); await serving; Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task App_exports_devices_that_the_server_imports_without_duplicates()
    {
        var db = TempDb(); var file = Path.Combine(Path.GetDirectoryName(db)!, "dvrs.dvrnext");
        using (var store = DvrNextStore.Open(db))
            store.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "10.0.0.5", Channels = [new(0, "Caixa")] }, "senha-do-dvr"), NewDevice.Create(new DeviceDraft { Name = "Nuvem", Connection = ConnectionMode.P2p, Address = "ABC123" }, "x")]);
        var picker = new NullPicker { SaveDevicesPath = file };
        using (new InlineUi())
        {
            await using var vm = new MainWindowViewModel(new DvrNext.App.AppOptions(db, false, null, true), picker, new DvrNext.App.Services.StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)));
            await vm.InitializeAsync();
            vm.OpenExportDevicesCommand.Execute(null);
            vm.ExportDevices.Password = "arquivo-123"; vm.ExportDevices.Repeat = "outra-coisa";
            await vm.ExportDevicesCommand.ExecuteAsync(null);
            Assert.True(vm.ExportDevices.IsOpen); Assert.False(File.Exists(file));
            vm.ExportDevices.Repeat = "arquivo-123";
            await vm.ExportDevicesCommand.ExecuteAsync(null);
            Assert.False(vm.ExportDevices.IsOpen); Assert.Equal("", vm.ExportDevices.Password);
        }
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("senha-do-dvr", text); Assert.DoesNotContain("10.0.0.5", text);
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "servidor");
        await using var state = new ServerState(new ServerOptions(folder, Path.Combine(folder, "g")));
        Assert.Throws<ServerException>(() => state.ImportDevices(text, "errada-123"));
        Assert.Throws<ServerException>(() => state.ImportDevices("{}", "arquivo-123"));
        Assert.Equal((1, 1), state.ImportDevices(text, "arquivo-123"));
        Assert.Equal((0, 2), state.ImportDevices(text, "arquivo-123"));
        Assert.Equal("Caixa", state.Devices.Single().Config.Channels.Single().Name);
        Assert.Equal("senha-do-dvr", DeviceTransfer.Import(text, "arquivo-123")[0].Password);
    }

    [Theory]
    [InlineData("--port 0")]
    [InlineData("--listen casa")]
    [InlineData("--data")]
    [InlineData("--nada")]
    public void Server_rejects_bad_arguments(string arguments) => Assert.Throws<ArgumentException>(() => ServerOptions.Parse(arguments.Split(' ')));
}
