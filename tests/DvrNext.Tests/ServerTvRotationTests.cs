using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DvrNext.Core;
using DvrNext.Server;

namespace DvrNext.Tests;

/// <summary>Rodízio automático de telas na TV (página /tv sem tela fixa).</summary>
public partial class AppFlowTests
{
    [Fact]
    public async Task Server_tv_rotation_saves_persists_sanitizes_and_rejects_invalid()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-rot-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        try
        {
            var options = new ServerOptions(folder, Path.Combine(folder, "gravacoes"), "127.0.0.1", FreePort());
            using (var store = DvrNextStore.Open(options.DatabasePath))
                store.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Channels = [new(0, "Caixa")] }, "segredo-dvr")]);
            await using (var state = new ServerState(options))
            {
                Assert.Equal((false, 30), state.Rotation);
                Assert.Throws<ServerException>(() => state.SaveRotation(true, 2));
                state.SaveRotation(true, 15);
                Assert.Equal((true, 15), state.Rotation);
            }
            await using (var reloaded = new ServerState(options)) Assert.Equal((true, 15), reloaded.Rotation);
            using (var store = DvrNextStore.Open(options.DatabasePath))
            {
                var config = JsonSerializer.Deserialize<ServerConfig>(store.GetSetting("server")!)!;
                config.RotateSeconds = 1;
                store.SetSetting("server", JsonSerializer.Serialize(config));
            }
            await using (var sanitized = new ServerState(options)) Assert.Equal((true, 30), sanitized.Rotation);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Server_tv_rotation_admin_saves_and_tv_route_reads()
    {
        await using var server = await RunningServer.StartAsync();
        var (admin, _, status) = await server.LoginAsync("admin", "senha-admin");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/admin/rodizio", new { ativo = true, segundos = 15 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/rodizio", new { ativo = true, segundos = 2 })).StatusCode);
        var panel = await admin.GetFromJsonAsync<JsonElement>("/api/admin/painel");
        Assert.True(panel.GetProperty("rodizio").GetProperty("ativo").GetBoolean());
        Assert.Equal(15, panel.GetProperty("rodizio").GetProperty("segundos").GetInt32());
        var tv = await admin.GetFromJsonAsync<JsonElement>("/api/tv/rodizio");
        Assert.True(tv.GetProperty("ativo").GetBoolean());
        Assert.Equal(15, tv.GetProperty("segundos").GetInt32());
        using var anonymous = new HttpClient { BaseAddress = new Uri(server.Origin) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/tv/rodizio")).StatusCode);
    }
}
