using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using DvrNext.Core;
using DvrNext.Server;

namespace DvrNext.Tests;

public partial class AppFlowTests
{
    private sealed class HardeningUpdatesHandler(bool offline, TaskCompletionSource? gate) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (gate is not null) await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (offline) throw new HttpRequestException("sem rede");
            var package = UpdateSource.ServerPackage("9.1.0");
            var body = JsonSerializer.SerializeToUtf8Bytes(new { tag_name = "v9.1.0", assets = new[] { new { name = package }, new { name = package + ".sha256" } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }
    }

    [Fact]
    public void Server_sanitizes_config_from_disk_or_backup()
    {
        var seed = new ServerConfig(); var seedAccess = new AccessControl(seed, () => { });
        seedAccess.Setup("senha-admin");
        seedAccess.SaveUser(null, "Ana", "senha-da-ana", false, false, [new ViewCamera(7, 0)]);
        seed.Users[0] = seed.Users[0] with { Cameras = [new ViewCamera(7, 0), null!, new ViewCamera(99, 0)] };
        var config = new ServerConfig
        {
            PasswordHash = seed.PasswordHash,
            Users = [seed.Users[0], new ServerUser("x", "Bia", "hash-invalido", false, false, []), new ServerUser("y", "admin", seed.Users[0].PasswordHash, true, false, [])],
            Views = [
                new TvView("tela-boa", "Tela\nBoa", 99, false, [new ViewCamera(7, 0), null!, new ViewCamera(99, 0)]),
                new TvView("~todas", "Outra Tela", 0, false, [new ViewCamera(7, 0)]),
                new TvView("vazia", "Vazia", 0, false, [new ViewCamera(99, 0)]),
                null!,
            ],
            Tvs = [new TvAccess("t1", "TV\nSala", new string('a', 64), DateTime.Now), new TvAccess("t2", "Sem Chave", "", DateTime.Now), null!],
            Alerts = new AlertSettings
            {
                DelayMinutes = 0, MotionStart = 5000, MotionEnd = -3, MotionPause = 0, MotionSensitivity = 9, Motion = true,
                MotionCameras = [null!, new ViewCamera(7, 0), new ViewCamera(99, 0)], Telegram = true, TelegramToken = "lixo",
                Email = true, SmtpHost = "m.example", SmtpPort = 465, EmailTo = "a@b.c", PublicUrl = "http://u:p@a",
            },
            Panel = new PanelSettings { Theme = "nao-existe" },
            AppCameras = [new ViewCamera(7, 0), new ViewCamera(99, 0), null],
            Updates = "nao-existe",
            Sessions = [new SavedSession("", "", DateTime.UtcNow.AddDays(1)), null!],
        };
        var devices = new List<Device> { new(7, new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa")] }) };
        ServerConfigSanitizer.Normalize(config, devices, plainSecrets: true);

        Assert.True(AccessControl.IsValidHash(config.PasswordHash));
        Assert.False(AccessControl.IsValidHash("lixo"));
        Assert.False(AccessControl.IsValidHash("999999999." + new string('a', 32) + "." + new string('b', 64)));
        Assert.Single(config.Users);
        Assert.Equal("Ana", config.Users[0].Name);
        Assert.Equal([new ViewCamera(7, 0)], config.Users[0].Cameras);
        Assert.Equal(3, config.Views.Count);
        Assert.Equal(("tela-boa", "Tela Boa", 8), (config.Views[0].Slug, config.Views[0].Name, config.Views[0].Columns));
        Assert.Equal([new ViewCamera(7, 0)], config.Views[0].Cameras);
        Assert.Equal("outra-tela", config.Views[1].Slug);
        Assert.Equal("vazia", config.Views[2].Slug);
        Assert.Empty(config.Views[2].Cameras);
        Assert.Single(config.Tvs);
        Assert.Equal("TV Sala", config.Tvs[0].Name);
        Assert.Equal(1, config.Alerts.DelayMinutes);
        Assert.Equal(1439, config.Alerts.MotionStart);
        Assert.Equal(0, config.Alerts.MotionEnd);
        Assert.Equal(1, config.Alerts.MotionPause);
        Assert.Equal(2, config.Alerts.MotionSensitivity);
        Assert.Equal([new ViewCamera(7, 0)], config.Alerts.MotionCameras);
        Assert.False(config.Alerts.Telegram);
        Assert.False(config.Alerts.Email);
        Assert.Null(config.Alerts.PublicUrl);
        Assert.False(config.Alerts.Motion);
        Assert.Equal("auto", config.Panel.Theme);
        Assert.Equal(UpdateModes.Notify, config.Updates);
        Assert.Equal(3, config.AppCameras.Count);
        Assert.Equal(new ViewCamera(7, 0), config.AppCameras[0]);
        Assert.Null(config.AppCameras[1]);
        Assert.Null(config.AppCameras[2]);
        Assert.Empty(config.Sessions);
    }

    [Fact]
    public void Server_login_with_corrupt_admin_hash_fails_without_internal_error()
    {
        foreach (var stored in new[] { "lixo", "999999999." + new string('a', 32) + "." + new string('b', 64) })
        {
            var access = new AccessControl(new ServerConfig { PasswordHash = stored }, () => { });
            var error = Assert.Throws<ServerException>(() => access.Login("qualquer", "192.0.2.1"));
            Assert.Equal(401, error.Status);
        }
    }

    [Fact]
    public async Task Server_loads_sanitized_config_from_database_without_crashing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-hard-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        try
        {
            var seed = new ServerConfig(); var seedAccess = new AccessControl(seed, () => { });
            seedAccess.Setup("senha-admin");
            seedAccess.SaveUser(null, "Ana", "senha-da-ana", false, false, [new ViewCamera(1, 0)]);
            seed.Users[0] = seed.Users[0] with { Cameras = [new ViewCamera(1, 0), null!, new ViewCamera(99, 0)] };
            var bad = new ServerConfig
            {
                PasswordHash = seed.PasswordHash,
                Users = [seed.Users[0], new ServerUser("x", "Bia", "hash-invalido", false, false, [])],
                Views = [new TvView("tela", "Tela\nRuim", 99, false, [new ViewCamera(1, 0), null!])],
                Tvs = [new TvAccess("t1", "TV\nSala", new string('a', 64), DateTime.Now), new TvAccess("t2", "Sem", "", DateTime.Now)],
                Alerts = new AlertSettings { DelayMinutes = 0, Motion = true, MotionAllDay = true, MotionCameras = [null!] },
                Panel = new PanelSettings { Theme = "nao-existe" },
                AppCameras = [new ViewCamera(1, 0), null],
                Updates = "nao-existe",
            };
            var options = new ServerOptions(folder, Path.Combine(folder, "gravacoes"), "127.0.0.1", FreePort());
            using (var store = DvrNextStore.Open(options.DatabasePath))
            {
                store.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa")] }, "segredo-dvr")]);
                store.SetSetting("server", JsonSerializer.Serialize(bad));
            }
            await using var state = new ServerState(options);
            Assert.Equal(1, state.Alerts.DelayMinutes);
            Assert.False(state.Alerts.Motion);
            Assert.Empty(state.Alerts.MotionCameras);
            Assert.Equal(8, state.Views.Single().Columns);
            Assert.Equal("Tela Ruim", state.Views.Single().Name);
            Assert.Equal([new ViewCamera(1, 0)], state.Views.Single().Cameras);
            Assert.Single(state.Access.Users);
            Assert.Equal("Ana", state.Access.Users[0].Name);
            Assert.Equal([new ViewCamera(1, 0)], state.Access.Users[0].Cameras);
            Assert.Single(state.Access.Tvs);
            Assert.Equal("TV Sala", state.Access.Tvs[0].Name);
            Assert.Equal("auto", state.Panel.Theme);
            Assert.Equal(UpdateModes.Notify, state.UpdateMode);
            Assert.Equal(new ViewCamera(1, 0), state.AppCamera(0));
            Assert.Null(state.AppCamera(1));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Server_restore_sanitizes_backup_and_rejects_unreadable_admin_password()
    {
        await using var server = await RunningServer.StartAsync();
        var seed = new ServerConfig(); var seedAccess = new AccessControl(seed, () => { }); seedAccess.Setup("senha-admin");
        var devices = new List<NumberedDevice> { new(1, new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa")] }, "segredo-dvr") };
        var recording = server.State.Recording.Serialize();
        ServerConfig Config(string hash) => new()
        {
            PasswordHash = hash,
            Alerts = new AlertSettings { DelayMinutes = 9999, Motion = true, MotionAllDay = true, MotionCameras = [null!], PublicUrl = "http://u:p@a" },
            Views = [new TvView("tela", "Tela\nOk", 99, false, [new ViewCamera(1, 0), null!])],
            Users = [new ServerUser("x", "Bia", "hash-invalido", true, false, [])],
            Panel = new PanelSettings { Theme = "nao-existe" },
        };
        string FileOf(string hash) => ServerBackup.Export(new ServerBackupContent(ServerHost.Version, DateTime.Now, devices, JsonSerializer.Serialize(Config(hash)), recording), "senha-do-arquivo");
        var rejected = Assert.Throws<ServerException>(() => server.State.RestoreCopy(FileOf("lixo"), "senha-do-arquivo"));
        Assert.Contains("senha", rejected.Message);
        Assert.Equal(2, server.State.Devices.Count);
        var result = server.State.RestoreCopy(FileOf(seed.PasswordHash), "senha-do-arquivo");
        Assert.Equal(1, result.Devices);
        Assert.Null(result.Question);
        Assert.Equal(1440, server.State.Alerts.DelayMinutes);
        Assert.False(server.State.Alerts.Motion);
        Assert.Empty(server.State.Alerts.MotionCameras);
        Assert.Null(server.State.Alerts.PublicUrl);
        Assert.Single(server.State.Views);
        Assert.Equal("Tela Ok", server.State.Views.Single().Name);
        Assert.Equal([new ViewCamera(1, 0)], server.State.Views.Single().Cameras);
        Assert.Empty(server.State.Access.Users);
        Assert.Equal("auto", server.State.Panel.Theme);
        var token = server.State.Access.Login("senha-admin", "teste-restore");
        Assert.Equal(Role.Admin, server.State.Access.RoleOf(token));
    }

    [Fact]
    public async Task Server_rejects_control_characters_in_view_and_tv_names()
    {
        await using var server = await RunningServer.StartAsync();
        var loja = server.State.Devices.Single(d => d.Config.Name == "Loja").Id;
        foreach (var name in new[] { "Tela\nRuim", "Tela\tRuim", "Tela\rRuim" })
            Assert.Throws<ServerException>(() => server.State.SaveView(null, name, 0, false, [new(loja, 0)]));
        var (secret, code) = server.State.Access.StartPairing("teste");
        foreach (var name in new[] { "TV\nRuim", "TV\tRuim" })
            Assert.Throws<ServerException>(() => server.State.Access.ApprovePairing(code, name));
        server.State.Access.ApprovePairing(code, "TV Sala");
        Assert.NotNull(server.State.Access.ClaimPairing(secret));
    }

    [Fact]
    public async Task Server_update_check_retries_after_failure_and_refuses_second_check()
    {
        var root = Directory.CreateTempSubdirectory("dvrnext-upd-hard-").FullName;
        try
        {
            var updateFolder = Directory.CreateDirectory(Path.Combine(root, "upd")).FullName;
            var requestFolder = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            var options = new ServerOptions(root, root) { UpdateFolder = updateFolder, RequestFolder = requestFolder };
            await using (var failed = new ServerUpdates(options, () => UpdateModes.Notify, new UpdateSource(new HardeningUpdatesHandler(offline: true, gate: null))))
            {
                Assert.True(await failed.CheckAsync());
                var first = JsonSerializer.SerializeToElement(failed.Read());
                Assert.Equal(JsonValueKind.Null, first.GetProperty("procurou").ValueKind);
                Assert.Contains("internet", first.GetProperty("erro").GetString());
            }
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (var updates = new ServerUpdates(options, () => UpdateModes.Notify, new UpdateSource(new HardeningUpdatesHandler(offline: false, gate))))
            {
                var checking = updates.CheckAsync();
                Assert.False(await updates.CheckAsync());
                gate.SetResult();
                Assert.True(await checking);
                var done = JsonSerializer.SerializeToElement(updates.Read());
                Assert.Equal("9.1.0", done.GetProperty("nova").GetString());
                Assert.Equal("", done.GetProperty("erro").GetString());
                Assert.NotEqual(JsonValueKind.Null, done.GetProperty("procurou").ValueKind);
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Server_estado_exposes_server_today_for_the_timeline()
    {
        await using var server = await RunningServer.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.Origin) };
        var state = await client.GetFromJsonAsync<JsonElement>("/api/estado");
        Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), state.GetProperty("hoje").GetString());
    }

    private static ServerOptions HardeningServerOptions(string prefix)
    {
        var folder = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return new ServerOptions(folder, Path.Combine(folder, "gravacoes"), "127.0.0.1", FreePort());
    }

    private static void DeleteHardeningFolder(ServerOptions options)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(options.DataDirectory, true); } catch (IOException) { }
    }

    private static AlertSettings HardeningAlerts() => new()
    {
        Telegram = true, TelegramToken = "123456:" + new string('A', 35), TelegramChat = "-42",
        Email = true, SmtpHost = "smtp.example", SmtpPort = 587, SmtpUser = "u", EmailFrom = "origem@example.com", EmailTo = "dest@example.com",
    };

    [Fact]
    public async Task Server_telegram_failure_does_not_block_email_and_keeps_only_telegram_pending()
    {
        var options = HardeningServerOptions("dvrnext-alert-");
        try
        {
            await using var state = new ServerState(options);
            state.SaveAlerts(HardeningAlerts());
            var emails = new List<string>();
            state.Alerting.UseSendersForTests(
                telegram: (_, _, _, _) => Task.FromException(new ServerException("O Telegram não respondeu.")),
                email: (_, text, _, _) => { lock (emails) emails.Add(text); return Task.CompletedTask; });
            state.Alerting.Announce("Aviso A");
            await state.Alerting.SendPendingAsync();
            var record = state.Alerting.History.Single();
            Assert.True(record.SentEmail);
            Assert.False(record.SentTelegram);
            Assert.StartsWith("Aguardando nova", record.Result);
            Assert.Contains("Aviso A", Assert.Single(emails));
        }
        finally { DeleteHardeningFolder(options); }
    }

    [Fact]
    public async Task Server_email_failure_does_not_block_telegram_or_new_alerts()
    {
        var options = HardeningServerOptions("dvrnext-alert-");
        try
        {
            await using var state = new ServerState(options);
            state.SaveAlerts(HardeningAlerts());
            var messages = new List<string>();
            state.Alerting.UseSendersForTests(
                telegram: (_, text, _, _) => { lock (messages) messages.Add(text); return Task.CompletedTask; },
                email: (_, _, _, _) => Task.FromException(new ServerException("O servidor de e-mail recusou o usuário ou a senha.")));
            state.Alerting.Announce("Primeiro");
            await state.Alerting.SendPendingAsync();
            state.Alerting.Announce("Segundo");
            await state.Alerting.SendPendingAsync();
            Assert.Equal(2, messages.Count);
            Assert.Contains(messages, m => m.Contains("Primeiro", StringComparison.Ordinal));
            Assert.Contains(messages, m => m.Contains("Segundo", StringComparison.Ordinal));
            var history = state.Alerting.History;
            Assert.All(history, r => Assert.True(r.SentTelegram));
            Assert.All(history, r => Assert.False(r.SentEmail));
            Assert.All(history, r => Assert.StartsWith("Aguardando nova", r.Result));
        }
        finally { DeleteHardeningFolder(options); }
    }

    [Fact]
    public async Task Server_alert_sent_in_one_channel_stays_pending_only_for_the_failed_channel_after_restart()
    {
        var options = HardeningServerOptions("dvrnext-alert-");
        try
        {
            var emails = new List<string>(); var telegrams = new List<string>();
            await using (var first = new ServerState(options))
            {
                first.SaveAlerts(HardeningAlerts());
                first.Alerting.UseSendersForTests(
                    telegram: (_, _, _, _) => Task.FromException(new ServerException("O Telegram não respondeu.")),
                    email: (_, text, _, _) => { lock (emails) emails.Add(text); return Task.CompletedTask; });
                first.Alerting.Announce("Aviso persistido");
                await first.Alerting.SendPendingAsync();
                var saved = first.Alerting.History.Single();
                Assert.True(saved.SentEmail);
                Assert.False(saved.SentTelegram);
                Assert.StartsWith("Aguardando nova", saved.Result);
            }
            await using (var second = new ServerState(options))
            {
                second.Alerting.UseSendersForTests(
                    telegram: (_, text, _, _) => { lock (telegrams) telegrams.Add(text); return Task.CompletedTask; },
                    email: (_, text, _, _) => { lock (emails) emails.Add(text); return Task.CompletedTask; });
                await second.Alerting.SendPendingAsync();
                var record = second.Alerting.History.Single();
                Assert.True(record.SentTelegram);
                Assert.True(record.SentEmail);
                Assert.Equal("Enviado", record.Result);
                Assert.Contains("Aviso persistido", Assert.Single(telegrams));
                Assert.Single(emails);
            }
        }
        finally { DeleteHardeningFolder(options); }
    }

    [Fact]
    public async Task Server_trusts_forwarded_headers_only_when_enabled()
    {
        var previous = Environment.GetEnvironmentVariable("DVR_NEXT_TRUST_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("DVR_NEXT_TRUST_PROXY", "1");
            await using (var server = await RunningServer.StartAsync())
            {
                using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(server.Origin) };
                HttpRequestMessage Login(string password, string? forwardedFor)
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, "/api/entrar")
                    {
                        Content = JsonContent.Create(new { usuario = "admin", senha = password }),
                    };
                    request.Headers.TryAddWithoutValidation("Origin", server.Origin);
                    request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                    if (forwardedFor is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
                    return request;
                }
                using (var ok = await client.SendAsync(Login("senha-admin", "203.0.113.7")))
                {
                    Assert.True(ok.IsSuccessStatusCode);
                    Assert.Contains("secure", Assert.Single(ok.Headers.GetValues("Set-Cookie")).ToLowerInvariant());
                }
                // O limite de tentativas usa o IP encaminhado, não o do proxy (loopback).
                for (var i = 0; i < 5; i++)
                    using (var wrong = await client.SendAsync(Login("errada", "203.0.113.7")))
                        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
                using (var blocked = await client.SendAsync(Login("errada", "203.0.113.7")))
                    Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
                using (var other = await client.SendAsync(Login("senha-admin", "203.0.113.8")))
                    Assert.True(other.IsSuccessStatusCode);
            }
            Environment.SetEnvironmentVariable("DVR_NEXT_TRUST_PROXY", "");
            await using (var plain = await RunningServer.StartAsync())
            {
                using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(plain.Origin) };
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/entrar")
                {
                    Content = JsonContent.Create(new { usuario = "admin", senha = "senha-admin" }),
                };
                request.Headers.TryAddWithoutValidation("Origin", plain.Origin);
                request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.7");
                using var response = await client.SendAsync(request);
                Assert.True(response.IsSuccessStatusCode);
                Assert.DoesNotContain("secure", Assert.Single(response.Headers.GetValues("Set-Cookie")).ToLowerInvariant());
            }
        }
        finally { Environment.SetEnvironmentVariable("DVR_NEXT_TRUST_PROXY", previous); }
    }
}
