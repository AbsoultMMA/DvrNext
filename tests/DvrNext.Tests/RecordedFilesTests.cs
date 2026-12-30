using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Live;
using DvrNext.Media.Recording;
using DvrNext.Server;

namespace DvrNext.Tests;

/// <summary>Gravações em arquivos na página Gravações: deste computador e do servidor.</summary>
public partial class AppFlowTests
{
    private static MainWindowViewModel FilesViewModel(string db) =>
        new(new DvrNext.App.AppOptions(db, false, null, true), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)));

    [Fact]
    public async Task Playback_plays_and_saves_what_this_computer_recorded()
    {
        using var ffmpeg = new FakeFfmpegEnvironment("file");
        var root = CompactionFolder(); var day = DateTime.Today.AddDays(-1).AddHours(8);
        var first = RecordingTests.AddRecording(root, day, 20); var broken = RecordingTests.AddRecording(root, day.AddSeconds(20), 20); var third = RecordingTests.AddRecording(root, day.AddMinutes(10), 20);
        File.WriteAllBytes(broken, []); File.SetLastWriteTime(broken, day.AddSeconds(40));
        var db = TempDb();
        using (var store = DvrNextStore.Open(db))
        {
            store.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Port = FreePort(), Username = "u", Channels = [new(0, "Entrada")] }, "p")]);
            // Pasta temporária pode ter menos de 20 GB livres (ex.: tmpfs): o mínimo de 2 GB evita a limpeza real apagar o cenário do teste.
            store.SetSetting(RecordingSettings.StoreKey, new RecordingSettings { Folder = root, RetentionDays = 0, CompactAfterDays = 0, MinFreeGb = RecordingSettings.MinimumFreeGbFloor }.Serialize());
        }
        using var ui = new InlineUi();
        await using var vm = FilesViewModel(db);
        await vm.InitializeAsync();
        var page = vm.Playback; var device = vm.Devices.Single().Device;
        Assert.True(page.CanChooseSource);
        page.SelectedDeviceIndex = 0; page.Channels[0].IsChecked = true; page.SourceIndex = 1;
        page.Date = day.ToString("yyyy-MM-dd");
        await page.SearchCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => page.Message.StartsWith("Fim do período", StringComparison.Ordinal), 20000);
        // Os dois primeiros arquivos se emendam; o de dez minutos depois é outro trecho. O arquivo vazio não interrompe.
        Assert.Equal(2, page.Segments.Count);
        var played = File.ReadAllLines(Path.Combine(ffmpeg.Directory, "files.log"));
        Assert.Equal([first, broken, third], played.Select(l => l.Split('|')[3]).Distinct());
        Assert.StartsWith("0|0|False|", played[0]);

        // Buscar às 08:00:05, em 8×: pula 5 s dentro do primeiro arquivo e só decodifica quadros completos.
        File.Delete(Path.Combine(ffmpeg.Directory, "files.log"));
        page.SpeedIndex = 3; page.SearchFrom = "08:00:05"; page.SearchTo = "08:00:15";
        await page.SearchCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => page.Message.StartsWith("Fim do período", StringComparison.Ordinal), 20000);
        Assert.Equal([$"5|10|True|{first}"], File.ReadAllLines(Path.Combine(ffmpeg.Directory, "files.log")));

        // Salvar: não oferece HD/SD e nunca passa por cima de outro vídeo.
        page.PrepareExportCommand.Execute(null);
        Assert.False(page.Export.HasQuality);
        page.Export.From = "08:00:05"; page.Export.To = "08:00:10";
        var target = Path.Combine(root, "trecho.mp4"); page.Export.ExportPath = target;
        await page.StartExportAsync(page.Export);
        Assert.Equal($"MP4 salvo: {target}", page.Export.Message);
        Assert.Contains(Path.GetFileName(first), File.ReadAllText(target));
        File.WriteAllText(target, "meu vídeo");
        await page.StartExportAsync(page.Export);
        Assert.Contains("já existe", page.Export.Message); Assert.Equal("meu vídeo", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(root, "*.partial-*"));

        page.Date = day.AddDays(-3).ToString("yyyy-MM-dd"); page.SearchFrom = "00:00:00"; page.SearchTo = "23:59:59";
        await page.SearchCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => page.Message.Contains("não gravou esta câmera", StringComparison.Ordinal));
        Assert.Equal(device.Id, vm.Devices.Single().Device.Id);
    }

    [Fact]
    public async Task Server_recordings_play_and_save_in_the_app_with_the_same_permissions()
    {
        await using var server = await RunningServer.StartAsync();
        // O servidor de teste nasce com o padrão de 20 GB livres; em /tmp (tmpfs de poucos GB) a limpeza apagaria a gravação sintética no meio do teste.
        server.State.SaveRecording(0, 0, RecordingSettings.MinimumFreeGbFloor, 0, false, []);
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id;
        var day = DateTime.Today.AddDays(-1).AddHours(8); var file = RecordingTests.AddRecording(server.Options.RecordingsDirectory, day, 20, device: loja); var bytes = File.ReadAllBytes(file);
        server.State.SaveUser(null, "Ana", "senha-da-ana", false, true, [new(loja, 0)]);
        server.State.SaveUser(null, "Beto", "senha-do-beto", false, false, [new(loja, 0)]);
        DeviceDraft Draft(string name) => new() { Name = "Servidor", Address = "127.0.0.1", Port = server.Options.Port, Username = name, Serial = DeviceDraft.ServerMark };
        var numbers = server.State.AppCameras(new Visitor(Role.Admin)); var caixa = numbers.Single(c => c.Name == "Loja · Caixa").Number; var patio = numbers.Single(c => c.Name == "Loja · Pátio").Number;
        var date = DateOnly.FromDateTime(day);

        var ana = ServerClient.For(Draft("Ana"), "senha-da-ana");
        Assert.Equal([(day, day.AddSeconds(20))], await ana.RecordingsAsync(caixa, date));
        using (var part = await ana.OpenRecordingAsync(caixa, day, "bytes=10-19"))
        {
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal(bytes[10..20], await part.Content.ReadAsByteArrayAsync());
        }
        using (var clip = await ana.OpenClipAsync(caixa, day.AddSeconds(2), day.AddSeconds(8))) Assert.Contains(Path.GetFileName(file), await clip.Content.ReadAsStringAsync());
        await Assert.ThrowsAsync<ProtocolException>(() => ana.RecordingsAsync(patio, date));
        await Assert.ThrowsAsync<ProtocolException>(() => ana.OpenRecordingAsync(caixa, day.AddSeconds(1), null));
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => ServerClient.For(Draft("Beto"), "senha-do-beto").RecordingsAsync(caixa, date));
        Assert.Contains("não pode ver gravações", denied.Message);

        // A ponte local repassa a busca dentro do arquivo e não atende outro endereço.
        await using (var relay = new ServerFileRelay(Draft("Ana"), "senha-da-ana", caixa, day))
        {
            using var http = new HttpClient();
            Assert.Equal(bytes, await http.GetByteArrayAsync(relay.Url));
            using var request = new HttpRequestMessage(HttpMethod.Get, relay.Url) { Headers = { Range = new RangeHeaderValue(100, null) } };
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode); Assert.Equal(bytes.Length, response.Content.Headers.ContentRange!.Length);
            Assert.Equal(bytes[100..], await response.Content.ReadAsByteArrayAsync());
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync(new Uri(new Uri(relay.Url), "/outro.mp4")));
            Assert.Null(relay.Failure);
        }
        await using (var relay = new ServerFileRelay(Draft("Beto"), "senha-do-beto", caixa, day))
        {
            using var http = new HttpClient();
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync(relay.Url));
            Assert.NotNull(relay.Failure);
        }

        // No programa, a mesma página serve ao servidor e não pergunta onde foi gravado.
        var db = TempDb();
        using (var store = DvrNextStore.Open(db))
        {
            var draft = Draft("Ana"); draft.Channels = [new((ushort)caixa, "Loja · Caixa")];
            store.InsertBatch([NewDevice.Create(draft, "senha-da-ana")]);
        }
        using var ui = new InlineUi();
        await using var vm = FilesViewModel(db);
        await vm.InitializeAsync();
        var page = vm.Playback;
        await page.OpenRecordingAsync(vm.Devices.Single().Device, (ushort)caixa, day.AddMinutes(5));
        await WaitUntilAsync(() => page.IsRunning || page.TileStatus.StartsWith("Não foi", StringComparison.Ordinal));
        Assert.True(page.IsRunning, page.Message); Assert.False(page.CanChooseSource); Assert.Single(page.Segments);
        page.StopCommand.Execute(null);
        page.PrepareExportCommand.Execute(null); page.Export.From = "08:00:00"; page.Export.To = "08:00:10";
        var target = Path.Combine(Path.GetDirectoryName(db)!, "do-servidor.mp4"); page.Export.ExportPath = target;
        await page.StartExportAsync(page.Export);
        Assert.Equal($"MP4 salvo: {target}", page.Export.Message); Assert.Contains(Path.GetFileName(file), File.ReadAllText(target));
    }

    [Fact]
    public async Task Server_warns_of_movement_with_a_photo_and_falls_back_to_text()
    {
        using var ffmpeg = new FakeFfmpegEnvironment();
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-srv-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var port = FreePort(); var received = new List<string>(); var token = "123456:" + new string('A', 35); var refusePhoto = true;
        using var telegram = new HttpListener(); telegram.Prefixes.Add($"http://localhost:{port}/"); telegram.Start();
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var call = await telegram.GetContextAsync();
                    using var body = new MemoryStream(); await call.Request.InputStream.CopyToAsync(body);
                    lock (received) received.Add(call.Request.RawUrl!.Split('/')[^1] + " " + Encoding.UTF8.GetString(body.ToArray()));
                    if (call.Request.RawUrl.EndsWith("sendPhoto", StringComparison.Ordinal) && refusePhoto) call.Response.StatusCode = 400;
                    call.Response.OutputStream.Write("""{"ok":true,"result":{}}"""u8); call.Response.Close();
                }
            }
            catch (Exception) { }
        });
        List<string> Calls() { lock (received) return [.. received]; }
        try
        {
            var options = new ServerOptions(folder, Path.Combine(folder, "g"), TelegramUrl: $"http://localhost:{port}");
            using (var store = DvrNextStore.Open(options.DatabasePath))
                store.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa"), new(1, "Pátio")] }, "p")]);
            await using var state = new ServerState(options);
            AlertSettings Settings(params ViewCamera[] cameras) => new() { Telegram = true, TelegramToken = token, TelegramChat = "-42", Motion = true, MotionCameras = [.. cameras] };
            Assert.Throws<ServerException>(() => state.PrepareAlerts(Settings()));
            Assert.Throws<ServerException>(() => state.SaveAlerts(new AlertSettings { Motion = true, MotionCameras = [new(1, 0)] }));
            Assert.Equal([new ViewCamera(1, 0)], state.PrepareAlerts(Settings(new(1, 0), new(1, 0), new(7, 0))).MotionCameras);

            // O teste manda uma foto da câmera; recusada, o texto vai do mesmo jeito.
            await state.Alerting.TestAsync(state.PrepareAlerts(Settings(new ViewCamera(1, 0))), default);
            Assert.Contains(Calls(), c => c.StartsWith("sendPhoto", StringComparison.Ordinal)); Assert.Contains(Calls(), c => c.StartsWith("sendMessage", StringComparison.Ordinal));
            refusePhoto = false; lock (received) received.Clear();

            state.SaveAlerts(Settings(new ViewCamera(1, 0)));
            Assert.Equal([new LiveKey(1, 0, false)], state.Alerting.Watched);
            await WaitUntilAsync(() => state.Alerting.History.Any(a => a.Motion && a.Result.StartsWith("Enviado", StringComparison.Ordinal)), 30000);
            var photo = Assert.Single(Calls()); Assert.StartsWith("sendPhoto", photo); Assert.Contains("Movimento em Loja · Caixa.", photo); Assert.Contains("image/jpeg", photo);
            // A mesma câmera espera antes de avisar de novo, e a foto enviada sai da memória.
            await Task.Delay(1500);
            Assert.Null(Assert.Single(state.Alerting.History, a => a.Motion).Photo);

            // Sem o DVR, a vigia acaba e a opção se desliga.
            state.DeleteDevice(1);
            Assert.Empty(state.Alerting.Watched); Assert.False(state.Alerts.Motion);
        }
        finally { telegram.Stop(); await serving; Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Server_copy_restores_everything_on_another_server_with_the_same_numbers()
    {
        await using var old = await RunningServer.StartAsync();
        var (admin, _, _) = await old.LoginAsync("admin", "senha-admin");
        var loja = old.State.Devices.Single(d => d.Config.Name == "Loja").Id; var sitio = old.State.Devices.Single(d => d.Config.Name == "Sítio").Id;
        old.State.DeleteDevice(loja); // O número que sobra é o 2: precisa voltar como 2.
        old.State.SaveUser(null, "Ana", "senha-da-ana", false, true, [new(sitio, 0)]);
        old.State.SaveView(null, "Sala", 0, true, [new(sitio, 0)]);
        var token = "123456:" + new string('A', 35);
        old.State.SaveAlerts(new AlertSettings { Telegram = false, TelegramToken = token, TelegramChat = "-42", SmtpHost = "m.example", SmtpUser = "u", SmtpPassword = "segredo-email" });
        var number = old.State.AppCameras(new Visitor(Role.Admin)).Single().Number;

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/copia", new { atual = "errada", senha = "arquivo-123" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/copia", new { atual = "senha-admin", senha = "curta" })).StatusCode);
        var text = (await (await admin.PostAsJsonAsync("/api/admin/copia", new { atual = "senha-admin", senha = "arquivo-123" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("arquivo").GetString()!;
        foreach (var secret in new[] { "segredo-dvr", token, "segredo-email", "127.0.0.2" }) Assert.DoesNotContain(secret, text);
        Assert.NotNull(old.State.CopyTaken);

        await using var fresh = await RunningServer.StartAsync();
        var (other, _, _) = await fresh.LoginAsync("admin", "senha-admin");
        var (ana, _, refused) = await fresh.LoginAsync("Ana", "senha-da-ana"); Assert.NotEqual(HttpStatusCode.OK, refused);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ana.PostAsJsonAsync("/api/admin/restaurar", new { arquivo = text, senha = "arquivo-123" })).StatusCode);
        foreach (var (file, password) in new[] { (text, "errada-123"), ("{}", "arquivo-123"), (DeviceTransfer.Export([], "arquivo-123"), "arquivo-123") })
            Assert.Equal(HttpStatusCode.BadRequest, (await other.PostAsJsonAsync("/api/admin/restaurar", new { arquivo = file, senha = password })).StatusCode);
        Assert.Equal(2, fresh.State.Devices.Count);

        Assert.Equal(HttpStatusCode.OK, (await other.PostAsJsonAsync("/api/admin/restaurar", new { arquivo = text, senha = "arquivo-123" })).StatusCode);
        var device = Assert.Single(fresh.State.Devices); Assert.Equal(sitio, device.Id); Assert.Equal("Sítio", device.Config.Name);
        Assert.Equal(number, fresh.State.AppCameras(new Visitor(Role.Admin)).Single().Number);
        Assert.Equal("Sala", fresh.State.Views.Single().Name); Assert.Equal(fresh.Options.RecordingsDirectory, fresh.State.Recording.Folder);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/admin/painel")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fresh.LoginAsync("Ana", "senha-da-ana")).Status);
        Assert.Single(Directory.GetFiles(Path.Combine(fresh.Options.DataDirectory), "*antes-de-restaurar*", SearchOption.AllDirectories));
        using (var store = DvrNextStore.Open(fresh.Options.DatabasePath))
        {
            Assert.Equal("segredo-dvr", store.Password(sitio));
            Assert.DoesNotContain(token, store.GetSetting("server")!);
        }
        // Os segredos foram protegidos de novo pela chave deste servidor e continuam abrindo.
        var kept = fresh.State.PrepareAlerts(new AlertSettings { TelegramChat = "-42", SmtpHost = "m.example", SmtpUser = "u" });
        Assert.Equal(token, fresh.State.Alerting.RevealOrEmpty(kept.TelegramToken)); Assert.Equal("segredo-email", fresh.State.Alerting.RevealOrEmpty(kept.SmtpPassword));
        admin.Dispose(); other.Dispose(); ana.Dispose();
    }

    [Fact]
    public async Task Importing_a_saved_copy_keeps_what_is_already_here_and_brings_back_the_rest()
    {
        var db = TempDb(); var file = Path.Combine(Path.GetDirectoryName(db)!, "copia.dvrnext");
        var here = NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "10.0.0.5", Channels = [new(0, "Caixa")] }, "a");
        File.WriteAllText(file, DeviceTransfer.Export([here, NewDevice.Create(new DeviceDraft { Name = "Sítio", Address = "10.0.0.6", Channels = [new(0, "Portão")] }, "b")], "arquivo-123"));
        using (var store = DvrNextStore.Open(db)) store.InsertBatch([here]);
        using var ui = new InlineUi();
        await using var vm = FilesViewModel(db);
        await vm.InitializeAsync();
        vm.ImportDialog.Open(file); vm.ImportDialog.Password = "errada-123";
        await vm.ImportCommand.ExecuteAsync(null);
        Assert.Equal("Senha errada ou arquivo danificado.", vm.Status); Assert.True(vm.ImportDialog.IsOpen);
        vm.ImportDialog.Password = "arquivo-123";
        await vm.ImportCommand.ExecuteAsync(null);
        Assert.Equal("1 equipamento salvo. 1 já estava(m) no cadastro.", vm.Status); Assert.Equal(["Loja", "Sítio"], vm.Devices.Select(d => d.Device.Config.Name).Order());
    }
}

public sealed class RecordedArchiveTests
{
    [Fact]
    public void Timeline_joins_files_in_sequence_and_cuts_at_the_searched_period()
    {
        var day = new DateTime(2026, 12, 24); Stamp At(string time) => Stamp.Parse("2026-12-24 " + time);
        ArchivePiece Piece(double from, double to) => new(day.AddSeconds(Math.Round(from * 60)), day.AddSeconds(Math.Round(to * 60)));
        var result = RecordedArchive.Timeline(3, [Piece(30, 40), Piece(-5, 10), Piece(10.03, 20), Piece(20.2, 25)], At("00:00:00"), At("00:35:00"));
        Assert.Equal([("00:00:00", "00:20:00"), ("00:20:12", "00:25:00"), ("00:30:00", "00:35:00")], result.Select(r => (r.Start.Value[11..], r.End.Value[11..])));
        Assert.All(result, r => Assert.Equal(3, r.Channel));
    }

    [Fact]
    public void File_arguments_seek_before_opening_and_live_from_a_server_stays_without_seeking()
    {
        var args = FfmpegCommands.Video("http://127.0.0.1:1/a.mp4", false, true, rtspInput: false, file: new FileWindow(12.5, 30, 8));
        var input = args.IndexOf("-i");
        foreach (var (name, value) in new[] { ("-ss", "12.5"), ("-t", "30"), ("-skip_frame", "nokey") }) { var at = args.IndexOf(name); Assert.InRange(at, 0, input); Assert.Equal(value, args[at + 1]); }
        Assert.DoesNotContain("-seekable", args);
        Assert.Contains("-seekable", FfmpegCommands.Video("http://127.0.0.1:1/x", false, false, rtspInput: false));
        Assert.DoesNotContain("-skip_frame", FfmpegCommands.Video("a.mp4", false, true, rtspInput: false, file: new FileWindow(0, 0, 4)));
    }
}

public sealed class LiveMotionTests
{
    private static byte[] Scene(byte light = 60) { var frame = new byte[MotionDetector.Width * MotionDetector.Height]; Array.Fill(frame, light); return frame; }
    private static void Paint(byte[] frame, int x, int y, int width, int height, byte value) { for (var row = y; row < y + height; row++) Array.Fill(frame, value, row * MotionDetector.Width + x, width); }

    [Fact]
    public void Someone_crossing_warns_but_only_after_learning_the_scene()
    {
        var motion = new LiveMotion(5);
        byte[] Person(int step) { var frame = Scene(); Paint(frame, 10 + step * 4 % 120, 30, 20, 40, 220); return frame; }
        for (var i = 0; i < 40; i++) Assert.False(motion.Add(Person(i)));
        motion = new LiveMotion(5);
        for (var i = 0; i < 100; i++) Assert.False(motion.Add(Scene()));
        Assert.Contains(true, Enumerable.Range(0, 15).Select(i => motion.Add(Person(i))));
    }

    [Fact]
    public void Clock_flicker_light_switch_and_a_single_odd_frame_do_not_warn()
    {
        var motion = new LiveMotion(5); var night = false;
        for (var i = 0; i < 1500; i++)
        {
            if (i % 400 == 399) night = !night;
            var frame = Scene(night ? (byte)20 : (byte)120);
            // Relógio no alto, que muda todo segundo, e uma árvore que balança sem parar.
            Paint(frame, 100, 0, 50, 8, (byte)(i / 5 % 2 == 0 ? 250 : 0));
            Paint(frame, 0, 40, 40, 30, (byte)(i % 7 < 3 ? 200 : 60));
            if (i % 211 == 210) Paint(frame, 60, 40, 60, 40, 255);
            Assert.False(motion.Add(frame), $"quadro {i}");
        }
    }

    [Fact]
    public void Schedule_can_cross_midnight_and_equal_times_mean_all_day()
    {
        var settings = new AlertSettings { Motion = true, Telegram = true, MotionStart = 22 * 60, MotionEnd = 6 * 60 };
        bool At(int hour) => settings.WatchesMotionAt(new DateTime(2026, 12, 24, hour, 0, 0));
        Assert.True(At(23)); Assert.True(At(5)); Assert.False(At(6)); Assert.False(At(12));
        settings.MotionEnd = settings.MotionStart; Assert.True(At(12));
        settings.Telegram = false; Assert.False(At(12));
    }
}
