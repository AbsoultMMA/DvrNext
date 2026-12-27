using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DvrNext.App.ViewModels;
using DvrNext.Core;
using DvrNext.Media.Recording;
using DvrNext.Server;

namespace DvrNext.Tests;

public class MotionLogTests
{
    private static readonly ViewCamera Camera = new(1, 0);

    [Fact]
    public void Movement_is_joined_kept_on_disk_and_cleaned_with_the_recordings()
    {
        var root = Path.Combine(Path.GetTempPath(), "dvrnext-mov-" + Guid.NewGuid().ToString("N")); var usable = true;
        try
        {
            var log = new MotionLog(root, () => usable); var day = new DateTime(2026, 3, 10, 8, 0, 0); var date = DateOnly.FromDateTime(day);
            // Sem a pasta das gravações, nada é criado no disco do sistema.
            log.Add(Camera, day); log.Close(day, all: true); Assert.False(Directory.Exists(root));
            Directory.CreateDirectory(root);
            for (var i = 0; i < 150; i++) log.Add(Camera, day.AddSeconds(i)); // Passa de um minuto: vai ao disco aos pedaços e volta inteiro.
            log.Add(Camera, day.AddMinutes(10)); log.Add(Camera, day.AddMinutes(10).AddSeconds(3));
            MotionSpan[] expected = [new(day.AddSeconds(-1), day.AddSeconds(149)), new(day.AddMinutes(10).AddSeconds(-1), day.AddMinutes(10).AddSeconds(3))];
            Assert.Equal(expected, log.Read(Camera, date));
            log.Close(day.AddMinutes(10).AddSeconds(4)); Assert.Equal(expected, log.Read(Camera, date));
            log.Close(day.AddMinutes(11)); Assert.Equal(expected, log.Read(Camera, date));
            Assert.Equal(expected, new MotionLog(root, () => true).Read(Camera, date));
            Assert.Empty(log.Read(new(1, 1), date)); Assert.Empty(log.Read(Camera, date.AddDays(1)));

            // Meia-noite separa os dias, e uma linha cortada não atrapalha as outras.
            var midnight = day.Date.AddDays(1);
            log.Add(Camera, midnight.AddSeconds(-2)); log.Add(Camera, midnight); log.Add(Camera, midnight.AddSeconds(2)); log.Close(midnight, all: true);
            Assert.Equal(midnight.AddSeconds(-2), log.Read(Camera, date)[^1].End); Assert.Equal(new MotionSpan(midnight, midnight.AddSeconds(2)), Assert.Single(log.Read(Camera, date.AddDays(1))));
            var file = Directory.GetFiles(root, "2026-03-10.txt", SearchOption.AllDirectories).Single();
            File.AppendAllText(file, "09:1"); Assert.Equal(3, log.Read(Camera, date).Count);

            usable = false; log.Clean(day.AddDays(30), _ => []); Assert.True(File.Exists(file));
            usable = true; log.Clean(day.AddDays(30), _ => [date]); Assert.True(File.Exists(file)); Assert.Empty(log.Read(Camera, date.AddDays(1)));
            log.Clean(day.AddDays(30), _ => []); Assert.False(File.Exists(file));
            Assert.Empty(RecordingLibrary.Scan(root));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Limits_changed_during_a_disk_check_are_applied_right_after_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "dvrnext-mov-" + Guid.NewGuid().ToString("N"));
        try
        {
            var old = RecordingTests.AddRecording(root, DateTime.Today.AddDays(-10).AddHours(8), 20, device: 1);
            RecordingTests.AddRecording(root, DateTime.Now.AddMinutes(-30), 20, device: 1);
            using var checking = new ManualResetEventSlim(); using var go = new ManualResetEventSlim();
            // A primeira verificação fica parada no meio até os limites mudarem.
            await using var service = new RecordingService(_ => null, () => "ffmpeg", policy: new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(50) },
                freeBytes: _ => { checking.Set(); go.Wait(10000); return 500L << 30; });
            service.Apply(new RecordingSettings { Folder = root, RetentionDays = 30, MinFreeGb = 2 }, []);
            Assert.True(await Task.Run(() => checking.Wait(10000)));
            service.ApplySettings(new RecordingSettings { Folder = root, RetentionDays = 3, MinFreeGb = 2 });
            go.Set();
            for (var i = 0; i < 400 && File.Exists(old); i++) await Task.Delay(25);
            Assert.False(File.Exists(old));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void First_settings_do_not_delete_recordings_that_were_already_there()
    {
        var root = Path.Combine(Path.GetTempPath(), "dvrnext-mov-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal(15, RecordingLibrary.FirstSettings(null, root).RetentionDays);
            RecordingTests.AddRecording(root, DateTime.Today.AddDays(-40).AddHours(8), 20, device: 1);
            var settings = RecordingLibrary.FirstSettings(null, root);
            Assert.Equal((0, 0, RecordingSettings.MinimumFreeGbFloor, 0), (settings.RetentionDays, settings.MaxGb, settings.MinFreeGb, settings.CompactAfterDays));
            Assert.Equal(15, RecordingLibrary.FirstSettings(new RecordingSettings().Serialize(), root).RetentionDays);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}

public partial class AppFlowTests
{
    [Fact]
    public async Task Server_restore_asks_before_limits_that_would_delete_recordings()
    {
        await using var server = await RunningServer.StartAsync();
        var root = server.Options.RecordingsDirectory; var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id;
        void Limits(int days) => server.State.SaveRecording(days, 0, 2, 0, false, server.State.Recording.Cameras);
        Limits(3); var copy = server.State.ExportCopy("arquivo-123"); Limits(30);
        var old = RecordingTests.AddRecording(root, DateTime.Today.AddDays(-10).AddHours(8), 20, device: loja);
        RecordingTests.AddRecording(root, DateTime.Now.AddMinutes(-30), 20, device: loja);
        async Task<JsonElement> Restore(string? limits)
        {
            var (admin, _, _) = await server.LoginAsync("admin", "senha-admin"); using var _client = admin;
            var response = await admin.PostAsJsonAsync("/api/admin/restaurar", new { arquivo = copy, senha = "arquivo-123", limites = limits });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        var asked = await Restore(null);
        Assert.Contains("apagariam para sempre 1 arquivo", asked.GetProperty("pergunta").GetString()); Assert.Equal(30, server.State.Recording.RetentionDays);
        Assert.Empty(Directory.GetFiles(server.Options.DataDirectory, "*antes-de-restaurar*", SearchOption.AllDirectories));

        Assert.Equal(JsonValueKind.Null, (await Restore("atuais")).GetProperty("pergunta").ValueKind);
        Assert.Equal(30, server.State.Recording.RetentionDays); await Task.Delay(1500); Assert.True(File.Exists(old));
        await Restore("copia");
        Assert.Equal(3, server.State.Recording.RetentionDays); await WaitUntilAsync(() => !File.Exists(old), 15000);
        // Já com os mesmos limites não há o que perguntar.
        Assert.Equal(JsonValueKind.Null, (await Restore(null)).GetProperty("pergunta").ValueKind);
    }

    [Fact]
    public async Task Server_remembers_the_device_that_asked_to_stay_connected()
    {
        var json = JsonSerializer.Serialize(new ServerConfig()); ServerConfig config = new(); var saves = 0;
        AccessControl Restart() { config = JsonSerializer.Deserialize<ServerConfig>(json)!; return new AccessControl(config, () => { json = JsonSerializer.Serialize(config); saves++; }); }
        var access = Restart(); access.Setup("senha-admin");
        var shortLogin = access.Login("senha-admin", "a"); var kept = access.Login("senha-admin", "a", keep: true);
        Assert.DoesNotContain(kept, json);
        access = Restart();
        Assert.Equal(Role.None, access.RoleOf(shortLogin)); Assert.Equal(Role.Admin, access.RoleOf(kept)); Assert.True(access.IsKept(kept));
        // O prazo conta do último uso, com no máximo uma gravação por dia.
        var before = saves; access.RoleOf(kept); Assert.Equal(before, saves);
        config.Sessions[0] = config.Sessions[0] with { Until = DateTime.UtcNow.AddDays(5) }; access.RoleOf(kept); access.RoleOf(kept);
        Assert.Equal(before + 1, saves); Assert.True(config.Sessions[0].Until > DateTime.UtcNow.AddDays(29));
        config.Sessions[0] = config.Sessions[0] with { Until = DateTime.UtcNow.AddSeconds(-1) }; Assert.Equal(Role.None, access.RoleOf(kept));

        var phone = access.Login("senha-admin", "a", keep: true); var pc = access.Login("senha-admin", "a", keep: true); var tablet = access.Login("senha-admin", "a");
        Assert.Equal(2, access.EndOthers(pc)); Assert.Equal((Role.None, Role.Admin, Role.None), (access.RoleOf(phone), access.RoleOf(pc), access.RoleOf(tablet)));
        phone = access.Login("senha-admin", "a", keep: true); access.Logout(phone); Assert.Equal(Role.None, Restart().RoleOf(phone));
        access = Restart(); var next = access.ChangePassword("senha-admin", "senha-nova", "a", keep: true);
        Assert.Equal(Role.None, access.RoleOf(pc)); Assert.Equal(Role.Admin, Restart().RoleOf(next));

        await using var server = await RunningServer.StartAsync(); var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id;
        server.State.SaveUser(null, "Ana", "senha-da-ana", false, true, [new(loja, 0)]);
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(server.Origin) }; client.DefaultRequestHeaders.Add("Origin", server.Origin);
        async Task<string> Cookie(bool stay) => (await client.PostAsJsonAsync("/api/entrar", new { usuario = "Ana", senha = "senha-da-ana", manter = stay })).Headers.GetValues("Set-Cookie").Single();
        Assert.DoesNotContain("max-age", await Cookie(false), StringComparison.OrdinalIgnoreCase);
        var cookie = await Cookie(true); Assert.Contains("max-age", cookie, StringComparison.OrdinalIgnoreCase); Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        using (var store = DvrNextStore.Open(server.Options.DatabasePath)) Assert.Contains("\"Sessions\":[{", store.GetSetting("server"));
        // A cópia não leva os aparelhos conectados, e restaurar desconecta todos.
        server.State.RestoreCopy(server.State.ExportCopy("arquivo-123"), "arquivo-123");
        using (var store = DvrNextStore.Open(server.Options.DatabasePath)) Assert.Contains("\"Sessions\":[]", store.GetSetting("server"));
        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/admin/desconectar", new { })).StatusCode);
    }

    [Fact]
    public async Task Server_alerts_survive_a_restart_and_are_sent_once()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-srv-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var port = FreePort(); var received = new List<string>(); var online = false; var token = "123456:" + new string('A', 35);
        using var telegram = new HttpListener(); telegram.Prefixes.Add($"http://localhost:{port}/"); telegram.Start();
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var call = await telegram.GetContextAsync(); using var body = new MemoryStream(); await call.Request.InputStream.CopyToAsync(body);
                    if (online) lock (received) received.Add(Encoding.UTF8.GetString(body.ToArray())); else call.Response.StatusCode = 500;
                    call.Response.OutputStream.Write("""{"ok":true,"result":{}}"""u8); call.Response.Close();
                }
            }
            catch (Exception) { }
        });
        try
        {
            var options = new ServerOptions(folder, Path.Combine(folder, "g"), TelegramUrl: $"http://localhost:{port}");
            await using (var first = new ServerState(options))
            {
                first.SaveAlerts(new AlertSettings { Telegram = true, TelegramToken = token, TelegramChat = "-42" });
                first.Alerting.Announce("O DVR da Loja caiu.");
                await WaitUntilAsync(() => first.Alerting.History[0].Result.StartsWith("Aguardando nova", StringComparison.Ordinal), 15000);
            }
            online = true;
            await using (var second = new ServerState(options))
            {
                Assert.Equal("O DVR da Loja caiu.", second.Alerting.History.Single().Text);
                await WaitUntilAsync(() => second.Alerting.History[0].Result == "Enviado", 15000);
            }
            await using (var third = new ServerState(options)) { Assert.Equal("Enviado", third.Alerting.History.Single().Result); await Task.Delay(6000); }
            Assert.Contains("DVR da Loja caiu", Uri.UnescapeDataString(Assert.Single(received).Replace('+', ' ')));
        }
        finally { telegram.Stop(); await serving; Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Server_movement_reaches_the_web_and_app_timelines_with_the_same_permissions()
    {
        await using var server = await RunningServer.StartAsync();
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id; var day = DateTime.Today.AddDays(-1).AddHours(8); var date = DateOnly.FromDateTime(day);
        RecordingTests.AddRecording(server.Options.RecordingsDirectory, day, 20, device: loja);
        // O segundo passa do fim do vídeo, e o terceiro é de quando a câmera não gravava.
        foreach (var second in new[] { 5, 6, 7, 17, 20, 23, 600 }) server.State.Motion.Add(new(loja, 0), day.AddSeconds(second));
        server.State.SaveUser(null, "Ana", "senha-da-ana", false, true, [new(loja, 0)]);
        var (admin, _, _) = await server.LoginAsync("admin", "senha-admin");
        var line = await admin.GetFromJsonAsync<JsonElement>($"/api/admin/linha?device={loja}&channel=0&dia={date:yyyy-MM-dd}");
        Assert.Equal([28804, 28807], line.GetProperty("movimento")[0].EnumerateArray().Select(v => v.GetDouble())); Assert.Equal(3, line.GetProperty("movimento").GetArrayLength());

        var numbers = server.State.AppCameras(new Visitor(Role.Admin)); var caixa = numbers.Single(c => c.Name == "Loja · Caixa").Number; var patio = numbers.Single(c => c.Name == "Loja · Pátio").Number;
        var draft = new DeviceDraft { Name = "Servidor", Address = "127.0.0.1", Port = server.Options.Port, Username = "Ana", Serial = DeviceDraft.ServerMark, Channels = [new(caixa, "Loja · Caixa")] };
        var ana = ServerClient.For(draft, "senha-da-ana");
        Assert.Equal((day.AddSeconds(4), day.AddSeconds(7)), (await ana.MovementAsync(caixa, date))[0]);
        // Sem permissão, ou num servidor antigo sem esse endereço, a busca segue sem as marcas.
        Assert.Empty(await ana.MovementAsync(patio, date));

        var db = TempDb(); using (var store = DvrNextStore.Open(db)) store.InsertBatch([NewDevice.Create(draft, "senha-da-ana")]);
        using var ui = new InlineUi(); await using var vm = FilesViewModel(db); await vm.InitializeAsync(); var page = vm.Playback;
        await page.OpenRecordingAsync(vm.Devices.Single().Device, caixa, day.AddMinutes(5));
        await WaitUntilAsync(() => page.Segments.Count > 0);
        double At(int second) => (day.AddSeconds(second).TimeOfDay.TotalSeconds) / 86399;
        var marks = page.Segments.Where(s => s.Kind == 2).ToList(); Assert.Equal(2, marks.Count);
        Assert.Equal(At(4), marks[0].Start, 6); Assert.Equal(At(7), marks[0].End, 6); Assert.Equal(At(20), marks[1].End, 6);
        admin.Dispose();
    }

    [Fact]
    public async Task Server_marks_movement_all_day_without_a_destination_and_links_only_what_is_recorded()
    {
        await using var server = await RunningServer.StartAsync(); var state = server.State; var loja = state.Devices.Single(d => d.Config.Name == "Loja").Id;
        Directory.CreateDirectory(server.Options.RecordingsDirectory);
        AlertSettings Settings() => new() { Motion = true, MotionPhoto = false, MotionAllDay = true, MotionCameras = [new(loja, 0)] };
        foreach (var bad in new[] { "servidor", "ftp://a", "http://a/admin", "http://u:p@a" }) { var wrong = Settings(); wrong.PublicUrl = bad; Assert.Throws<ServerException>(() => state.PrepareAlerts(wrong)); }
        var good = Settings(); good.PublicUrl = " http://192.168.0.10:8080/ "; Assert.Equal("http://192.168.0.10:8080", state.PrepareAlerts(good).PublicUrl);
        state.SaveAlerts(Settings());
        await WaitUntilAsync(() => state.Motion.Read(new(loja, 0), DateOnly.FromDateTime(DateTime.Now)).Count > 0, 30000);
        // Sem Telegram nem e-mail, só marca: nenhum aviso é criado.
        Assert.DoesNotContain(state.Alerting.History, a => a.Motion);
        Assert.Equal("#ver=3-1-2026-03-10T08-05-09", AlertService.Anchor(new(3, 1), new DateTime(2026, 3, 10, 8, 5, 9)));
    }
}
