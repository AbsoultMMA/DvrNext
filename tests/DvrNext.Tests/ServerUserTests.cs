using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DvrNext.App.ViewModels;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Live;
using DvrNext.Server;
using Microsoft.AspNetCore.Builder;

namespace DvrNext.Tests;

public partial class AppFlowTests
{
    private sealed class RunningServer : IAsyncDisposable
    {
        private readonly FakeFfmpegEnvironment _ffmpeg = new();
        private readonly WebApplication _app;
        public ServerOptions Options { get; }
        public ServerState State { get; }
        public string Origin => $"http://127.0.0.1:{Options.Port}";

        private RunningServer(ServerOptions options) { Options = options; _app = ServerHost.Build(options); State = (ServerState)_app.Services.GetService(typeof(ServerState))!; }

        public static async Task<RunningServer> StartAsync()
        {
            var folder = Path.Combine(Path.GetTempPath(), "dvrnext-srv-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var options = new ServerOptions(folder, Path.Combine(folder, "gravacoes"), "127.0.0.1", FreePort());
            using (var store = DvrNextStore.Open(options.DatabasePath))
                store.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa"), new(1, "Pátio")] }, "segredo-dvr"),
                    NewDevice.Create(new DeviceDraft { Name = "Sítio", Address = "127.0.0.2", Channels = [new(0, "Portão")] }, "segredo-dvr")]);
            var server = new RunningServer(options);
            await server._app.StartAsync();
            server.State.Access.Setup(server.State.SetupCode!, "senha-admin", "teste");
            return server;
        }

        public async Task<(HttpClient Client, string Cookie, HttpStatusCode Status)> LoginAsync(string user, string password)
        {
            var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(Origin) };
            client.DefaultRequestHeaders.Add("Origin", Origin);
            var response = await client.PostAsJsonAsync("/api/entrar", new { usuario = user, senha = password });
            var cookie = response.IsSuccessStatusCode ? response.Headers.GetValues("Set-Cookie").Single().Split(';')[0] : "";
            client.DefaultRequestHeaders.Add("Cookie", cookie.Length > 0 ? cookie : "x=y");
            return (client, cookie, response.StatusCode);
        }

        public async ValueTask DisposeAsync()
        {
            var failure = State.LastFailure;
            await _app.StopAsync(); await _app.DisposeAsync(); _ffmpeg.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Options.DataDirectory, true); } catch (IOException) { }
            if (failure is not null) throw new InvalidOperationException("O servidor teve um erro interno.", failure);
        }
    }

    [Fact]
    public async Task Server_user_reaches_only_the_allowed_cameras_and_loses_access_at_once()
    {
        await using var server = await RunningServer.StartAsync();
        var (admin, _, _) = await server.LoginAsync("admin", "senha-admin");
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id; var sitio = server.State.Devices.Single(d => d.Config.Name == "Sítio").Id;
        object User(string nome, string senha, bool gravacoes, string? id = null) => new { id, nome, senha, todas = false, gravacoes, cameras = new[] { new { device = loja, channel = 0 } } };
        async Task<string> Save(object body, HttpStatusCode expected = HttpStatusCode.OK) { var r = await admin.PostAsJsonAsync("/api/admin/usuario", body); Assert.Equal(expected, r.StatusCode); return await r.Content.ReadAsStringAsync(); }
        await Save(User("Ana", "senha-da-ana", false));
        await Save(User("ana", "outra-senha", false), HttpStatusCode.BadRequest);
        await Save(User("Admin", "outra-senha", false), HttpStatusCode.BadRequest);
        await Save(User("Beto", "curta", false), HttpStatusCode.BadRequest);
        await Save(new { nome = "Beto", senha = "senha-do-beto", cameras = new[] { new { device = 99, channel = 0 } } }, HttpStatusCode.BadRequest);
        var panel = await admin.GetStringAsync("/api/admin/painel");
        Assert.Contains("Ana", panel); Assert.DoesNotContain("senha-da-ana", panel); Assert.DoesNotContain(server.State.Access.Users.Single().PasswordHash, panel);
        var id = server.State.Access.Users.Single().Id;

        var (ana, cookie, status) = await server.LoginAsync("ANA", "senha-da-ana");
        Assert.Equal(HttpStatusCode.OK, status);
        foreach (var path in new[] { "/api/admin/painel", "/api/admin/protegidos" }) Assert.Equal(HttpStatusCode.Unauthorized, (await ana.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ana.PostAsJsonAsync("/api/admin/usuario", User("Ana", "", true, id))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ana.DeleteAsync($"/api/admin/dvr/{loja}")).StatusCode);
        var range = new { device = loja, channel = 0, inicio = "2026-12-24T08:00:00", fim = "2026-12-24T08:01:00", proteger = true };
        Assert.Equal(HttpStatusCode.Unauthorized, (await ana.PostAsJsonAsync("/api/admin/proteger", range)).StatusCode);
        var person = await ana.GetStringAsync("/api/pessoa");
        Assert.Contains("Caixa", person);
        foreach (var hidden in new[] { "Pátio", "P\\u00E1tio", "Portão", "Port\\u00E3o", "127.0.0" }) Assert.DoesNotContain(hidden, person);

        // Telas: só a parte dela, mais uma com todas as dela; a câmera avulsa também respeita a lista.
        server.State.SaveView(null, "Tudo", 0, true, [new(loja, 0), new(loja, 1), new(sitio, 0)]);
        server.State.SaveView(null, "Só sítio", 0, true, [new(sitio, 0)]);
        Assert.DoesNotContain("tio", await ana.GetStringAsync("/api/tv/telas"));
        Assert.Single((await ana.GetFromJsonAsync<JsonElement>("/api/tv/tela/tudo")).GetProperty("cameras").EnumerateArray());
        Assert.Single((await ana.GetFromJsonAsync<JsonElement>("/api/tv/tela/~todas")).GetProperty("cameras").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await ana.GetAsync($"/api/tv/tela/~{loja}-0")).StatusCode);
        foreach (var slug in new[] { "so-sitio", $"~{loja}-1", $"~{sitio}-0" }) Assert.Equal(HttpStatusCode.NotFound, (await ana.GetAsync("/api/tv/tela/" + slug)).StatusCode);

        async Task<ClientWebSocket> Watch(long device, int channel)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Cookie", cookie); socket.Options.SetRequestHeader("Origin", server.Origin);
            try { await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Options.Port}/api/video?device={device}&channel={channel}&hd=true"), CancellationToken.None); return socket; }
            catch { socket.Dispose(); throw; }
        }
        await Assert.ThrowsAsync<WebSocketException>(() => Watch(loja, 1));
        await Assert.ThrowsAsync<WebSocketException>(() => Watch(sitio, 0));
        using (await Watch(loja, 0)) { }

        // Gravações: fechadas por padrão; quando liberadas, só as da câmera dela.
        string Line(long device, int channel) => $"/api/admin/linha?device={device}&channel={channel}&dia=2026-12-24";
        Assert.Equal(HttpStatusCode.NotFound, (await ana.GetAsync(Line(loja, 0))).StatusCode);
        await Save(User("Ana", "", true, id));
        Assert.Equal(HttpStatusCode.OK, (await ana.GetAsync(Line(loja, 0))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ana.GetAsync(Line(loja, 1))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ana.GetAsync($"/api/admin/arquivo?device={sitio}&channel=0&dia=2026-12-24&hora=08:00:00")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ana.PostAsJsonAsync("/api/admin/corte", new { device = loja, channel = 1, range.inicio, range.fim })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ana.PostAsJsonAsync("/api/admin/corte", range)).StatusCode);

        // Senha nova encerra o acesso aberto; excluir também.
        await Save(User("Ana", "senha-nova-ana", true, id));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ana.GetAsync("/api/pessoa")).StatusCode);
        var (back, _, _) = await server.LoginAsync("Ana", "senha-nova-ana");
        Assert.True((await admin.DeleteAsync("/api/admin/usuario/" + id)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await back.GetAsync("/api/pessoa")).StatusCode);
        admin.Dispose(); ana.Dispose(); back.Dispose();
    }

    [Fact]
    public async Task Server_rejects_null_camera_entries_with_bad_request()
    {
        await using var server = await RunningServer.StartAsync();
        var (admin, _, _) = await server.LoginAsync("admin", "senha-admin");
        var view = await admin.PostAsJsonAsync("/api/admin/tela", new { nome = "Nula", colunas = 0, hd = false, cameras = new object?[] { null } });
        Assert.Equal(HttpStatusCode.BadRequest, view.StatusCode);
        var user = await admin.PostAsJsonAsync("/api/admin/usuario", new { nome = "Nula", senha = "senha-nula-123", todas = false, gravacoes = false, cameras = new object?[] { null } });
        Assert.Equal(HttpStatusCode.BadRequest, user.StatusCode);
        var recording = await admin.PostAsJsonAsync("/api/admin/gravacao", new { confirmado = true, dias = 15, maximoGb = 0, livreGb = 20, compactarDias = 0, compactarAnalisar = false, cameras = new object?[] { null } });
        Assert.Equal(HttpStatusCode.BadRequest, recording.StatusCode);
        Assert.Null(server.State.LastFailure);
        admin.Dispose();
    }

    [Fact]
    public void Server_user_cannot_use_the_own_login_to_keep_guessing_the_admin_password()
    {
        var access = new AccessControl(new ServerConfig(), () => { });
        access.Setup(access.SetupCode!, "senha-admin", "a");
        access.SaveUser(null, "Ana", "senha-da-ana", true, false, []);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(401, Assert.Throws<ServerException>(() => access.Login("admin", "chute-errado", "b")).Status);
            Assert.Equal(Role.User, access.RoleOf(access.Login("Ana", "senha-da-ana", "b")));
        }
        Assert.Equal(429, Assert.Throws<ServerException>(() => access.Login("", "chute-errado", "b")).Status);
        Assert.Equal(Assert.Throws<ServerException>(() => access.Login("Ana", "errada", "c")).Message, Assert.Throws<ServerException>(() => access.Login("Ninguém", "errada", "c")).Message);
    }

    [Fact]
    public async Task App_treats_server_login_rate_limit_as_authentication_refusal()
    {
        await using var server = await RunningServer.StartAsync();
        DeviceDraft Draft() => new() { Name = "Servidor", Address = "127.0.0.1", Port = server.Options.Port, Username = "admin", Serial = DeviceDraft.ServerMark };
        for (var i = 0; i < 5; i++)
        {
            var wrong = await Assert.ThrowsAsync<ProtocolException>(() => DeviceProbe.ProbeAsync(Draft(), "errada-" + i));
            Assert.Equal(ProtocolErrorKind.Authentication, wrong.Kind);
        }
        var limited = await Assert.ThrowsAsync<ProtocolException>(() => DeviceProbe.ProbeAsync(Draft(), "errada-final"));
        Assert.Equal(ProtocolErrorKind.Authentication, limited.Kind);
        Assert.StartsWith("Autenticação recusada", limited.Message);
        var relay = await Assert.ThrowsAsync<ProtocolException>(() => ServerVideoRelay.StartAsync(Draft(), "errada-final", 0, false, default));
        Assert.Equal(VideoFailureKind.Authentication, ServerVideoRelay.AsVideoFailure(relay).Kind);
    }

    [Fact]
    public async Task App_watches_through_the_server_with_one_login_and_follows_the_permissions()
    {
        await using var server = await RunningServer.StartAsync();
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id; var sitio = server.State.Devices.Single(d => d.Config.Name == "Sítio").Id;
        server.State.SaveUser(null, "Ana", "senha-da-ana", false, false, [new(loja, 1), new(sitio, 0)]);
        var user = server.State.Access.Users.Single();
        DeviceDraft Draft(string name = "Ana") => new() { Name = "Servidor", Address = "127.0.0.1", Port = server.Options.Port, Username = name, Serial = DeviceDraft.ServerMark };

        await Assert.ThrowsAsync<ProtocolException>(() => DeviceProbe.ProbeAsync(Draft(), "senha-errada"));
        var refused = await Assert.ThrowsAsync<ProtocolException>(() => DeviceProbe.ProbeAsync(Draft(), "senha-errada"));
        Assert.Equal(ProtocolErrorKind.Authentication, refused.Kind); Assert.StartsWith("Autenticação recusada", refused.Message);
        var (channels, _) = await DeviceProbe.ProbeAsync(Draft(), "senha-da-ana");
        Assert.Equal(["Loja · Pátio", "Sítio · Portão"], channels.Select(c => c.Name));

        // A ponte entrega o MP4 do servidor num endereço local, sem a chave de acesso.
        await using (var relay = await ServerVideoRelay.StartAsync(Draft(), "senha-da-ana", channels[0].Number, false, default))
        {
            Assert.StartsWith("http://127.0.0.1:", relay.Url);
            using var http = new HttpClient();
            for (var round = 0; round < 2; round++)
            {
                await using var video = await http.GetStreamAsync(relay.Url);
                var head = new byte[4096]; await video.ReadExactlyAsync(head);
                Assert.Equal("ftyp", Encoding.ASCII.GetString(head, 4, 4));
            }
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync(new Uri(new Uri(relay.Url), "/outro")));
        }
        var hidden = server.State.AppCameras(new Visitor(Role.Admin)).Single(c => c.Name == "Loja · Caixa").Number;
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => ServerVideoRelay.StartAsync(Draft(), "senha-da-ana", hidden, false, default));
        Assert.Equal(VideoFailureKind.NotFound, ServerVideoRelay.AsVideoFailure(denied).Kind);
        Assert.Equal(VideoFailureKind.Authentication, ServerVideoRelay.AsVideoFailure(refused).Kind);
        // Servidor fora do ar é queda comum: não pode cair na espera lenta, de minutos.
        var off = Draft(); off.Port = FreePort();
        Assert.False(ServerVideoRelay.AsVideoFailure(await Assert.ThrowsAsync<ProtocolException>(() => ServerVideoRelay.StartAsync(off, "x", 0, false, default))).SlowRetry);

        var db = TempDb();
        using (new InlineUi())
        {
            await using var vm = new MainWindowViewModel(new DvrNext.App.AppOptions(db, false, null, true), new NullPicker(), new DvrNext.App.Services.StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)));
            await vm.InitializeAsync();
            var form = vm.DeviceDialog;
            form.OpenNew(); form.ManufacturerIndex = 2;
            Assert.Equal("8080", form.Port); Assert.True(form.ShowIpField); Assert.False(form.ShowSerialField);
            form.Name = "Servidor"; form.Address = "127.0.0.1"; form.Port = server.Options.Port.ToString(); form.Username = "Ana"; form.Password = "senha-da-ana";
            await form.TestCommand.ExecuteAsync(null);
            Assert.Contains("servidor DvrNext", form.ProbeMessage);
            await form.SaveCommand.ExecuteAsync(null);
            var device = vm.Devices.Single().Device;
            Assert.True(device.Config.IsServer); Assert.Equal(channels, device.Config.Channels);
            Assert.Empty(vm.LocalRecording.Rows);
            form.OpenEdit(device); Assert.Equal(2, form.ManufacturerIndex); Assert.Equal(server.Options.Port.ToString(), form.Port); form.Cancel();

            vm.AssignSlot(device, channels[0].Number, 0);
            await WaitUntilAsync(() => vm.Slots[0].IsPlaying);
            var gone = await Assert.ThrowsAsync<ProtocolException>(() => ArchiveGateway.SearchAsync(device, "x", 0, default!, default!));
            Assert.Contains("/admin", gone.Message);

            // O servidor deixa de liberar uma câmera: ela sai do cadastro na próxima leitura.
            server.State.SaveUser(user.Id, "Ana", "", false, false, [new(sitio, 0)]);
            await vm.HandleChannelsDiscoveredAsync(device.Id, await ServerClient.For(Draft(), "senha-da-ana").CamerasAsync());
            Assert.Equal("Sítio · Portão", vm.Devices.Single().Device.Config.Channels.Single().Name);
        }

        // Excluir um DVR nunca entrega o número dele a outra câmera.
        var before = server.State.AppCameras(new Visitor(Role.Admin)).Single(c => c.Name.StartsWith("Sítio")).Number;
        server.State.DeleteDevice(loja);
        Assert.DoesNotContain(server.State.Access.Users.Single().Cameras, c => c.Device == loja);
        Assert.Null(server.State.AppCamera(hidden));
        Assert.Equal(before, server.State.AppCameras(new Visitor(Role.Admin)).Single().Number);
    }
}
