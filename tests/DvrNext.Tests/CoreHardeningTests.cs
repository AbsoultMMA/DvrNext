using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DvrNext.Core;
using Microsoft.Data.Sqlite;

namespace DvrNext.Tests;

/// <summary>Regressões de robustez encontradas na revisão do Core.</summary>
public class CoreHardeningTests
{
    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dvrnext-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string Seal(string format, string plain, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);
        var bytes = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[bytes.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, bytes, cipher, tag);
        return JsonSerializer.Serialize(new { Formato = format, Salt = salt, Nonce = nonce, Tag = tag, Dados = cipher });
    }

    [Fact]
    public void Preferences_and_saved_views_tolerate_null_view_and_slots()
    {
        foreach (var json in new[] { "{\"view\":null}", "{\"view\":{\"slots\":null}}", "{\"view\":null,\"theme\":null,\"lite_mode\":null,\"updates\":null}" })
        {
            var preferences = Preferences.Parse(json);
            Assert.NotNull(preferences.View);
            Assert.NotNull(preferences.View.Slots);
            Assert.Equal(4, preferences.View.LayoutSize());
            Assert.Equal(QualityMode.Sd, preferences.View.ResolvedQuality);
            Assert.Equal("system", preferences.Theme);
            Assert.Equal("auto", preferences.LiteMode);
            Assert.Equal(UpdateModes.Notify, preferences.Updates);
        }
        var views = SavedViewSettings.Parse("{\"views\":[{\"name\":\"Loja\",\"view\":{\"slots\":null}}]}");
        var view = Assert.Single(views.Views);
        Assert.NotNull(view.View.Slots);
        Assert.Equal(4, view.View.LayoutSize());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"Config\":null,\"Password\":\"x\"}]")]
    [InlineData("[{\"Config\":{},\"Password\":null}]")]
    public void Device_transfer_rejects_validly_encrypted_json_with_null_fields(string plain)
    {
        var sealedText = Seal("dvrnext-dvrs-1", plain, "senha-teste");
        var error = Assert.Throws<DeviceTransferException>(() => DeviceTransfer.Import(sealedText, "senha-teste"));
        Assert.Contains("cadastro exportado", error.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"Version\":\"x\",\"Taken\":\"2026-01-01T00:00:00\",\"Devices\":[null],\"Server\":\"{}\",\"Recording\":\"{}\"}")]
    public void Server_backup_rejects_validly_encrypted_json_with_null_fields(string plain)
    {
        var sealedText = Seal("dvrnext-servidor-1", plain, "senha-teste");
        var error = Assert.Throws<DeviceTransferException>(() => ServerBackup.Import(sealedText, "senha-teste"));
        Assert.Contains("cópia de servidor", error.Message);
    }

    [Fact]
    public void Import_accepts_a_self_closing_last_child_and_turns_validation_errors_into_import_errors()
    {
        var xml = DeviceXml(cloud: false, extra: "<IsIntelbrasCloudEnabled/>");
        var device = Assert.Single(SimNextXml.Parse(xml, ""));
        Assert.Equal("Cloud", device.Config.Name);
        var invalid = DeviceXml(mainIp: "192.0.2.1 2", cloud: false);
        Assert.Throws<ImportException>(() => SimNextXml.Parse(invalid, ""));
    }

    private static string DeviceXml(string extra = "", string mainIp = "192.0.2.10", string serial = "test-SERIAL01", bool cloud = true) =>
        "<ExportableSystemData><Devices><Device><Name>Cloud</Name>"
        + $"<MainIPAddress>{mainIp}</MainIPAddress>"
        + $"<SerialNumber>{serial}</SerialNumber><Port>37777</Port><UserName>AdminMixed</UserName><Manufacturer>Dahua</Manufacturer>"
        + (cloud ? "<IsIntelbrasCloudEnabled>true</IsIntelbrasCloudEnabled>" : "") + extra
        + "</Device></Devices></ExportableSystemData>";

    [Fact]
    public void Export_names_are_limited_by_utf8_bytes_not_utf16_units()
    {
        var (start, end) = RecordingPeriod.Parse("2026-10-26 13:39:36", "2026-10-26 13:44:36");
        var device = string.Concat(Enumerable.Repeat("\U0001F600", 200));
        var channel = new string('é', 400);
        var name = ExportName.Filename(device, channel, start, end);
        Assert.True(Encoding.UTF8.GetByteCount(name) <= 255, $"O nome tem {Encoding.UTF8.GetByteCount(name)} bytes.");
        Assert.True(Encoding.UTF8.GetByteCount(ExportName.Component(device, "Dispositivo")) <= 80);
        Assert.True(Encoding.UTF8.GetByteCount(ExportName.Component(channel, "Canal")) <= 80);
    }

    [Fact]
    public void Server_client_cache_is_bounded()
    {
        for (var i = 0; i < 200; i++)
        {
            var draft = new DeviceDraft { Name = "S", Address = "127.0.0.1", Port = 20000 + i, Username = "u" };
            ServerClient.For(draft, "senha-" + i);
        }
        Assert.InRange(ServerClient.CachedClients, 1, 64);
    }

    [Fact]
    public async Task Server_client_timeout_covers_body_read_not_only_headers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            try
            {
                for (var accepted = 0; accepted < 2; accepted++)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    await using var stream = client.GetStream();
                    var request = await ReadHeadersAsync(stream, stop.Token);
                    if (request.StartsWith("POST /api/entrar ", StringComparison.Ordinal))
                    {
                        var login = "HTTP/1.1 200 OK\r\nSet-Cookie: dvrnext=token123; Path=/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(login), stop.Token);
                    }
                    else
                    {
                        var headers = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), stop.Token);
                        await stream.FlushAsync(stop.Token);
                        await Task.Delay(1500, stop.Token);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        });
        var previous = ServerClient.DefaultLimit;
        ServerClient.DefaultLimit = TimeSpan.FromMilliseconds(250);
        try
        {
            var draft = new DeviceDraft { Name = "S", Address = "127.0.0.1", Port = port, Username = "u" };
            var client = ServerClient.For(draft, "senha");
            var error = await Assert.ThrowsAsync<ProtocolException>(() => client.CamerasAsync());
            Assert.Equal(ProtocolErrorKind.Timeout, error.Kind);
        }
        finally
        {
            ServerClient.DefaultLimit = previous;
            stop.Cancel();
            listener.Stop();
            try { await server; } catch (Exception) { }
        }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var text = new StringBuilder();
        while (!text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (text.Length > 64 * 1024) break;
        }
        return text.ToString();
    }

    [Fact]
    public void Migration_failure_before_swap_leaves_existing_database_untouched()
    {
        if (OperatingSystem.IsWindows()) return; // permissão de pasta é aplicada só no Unix
        var directory = TempDirectory();
        var source = Path.Combine(directory, "simneo.db");
        var destinationFolder = Directory.CreateDirectory(Path.Combine(directory, "dest")).FullName;
        var destination = Path.Combine(destinationFolder, "dvrnext.db");
        using (var legacy = DvrNextStore.Open(source))
            legacy.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Novo", Address = "192.0.2.77", Channels = [new Channel(0, "Entrada")] }, "pw")]);
        using (var existing = DvrNextStore.Open(destination))
            existing.InsertBatch([NewDevice.Create(new DeviceDraft { Name = "Antigo", Address = "192.0.2.88", Channels = [new Channel(0, "Portão")] }, "pw")]);
        var mode = File.GetUnixFileMode(destinationFolder);
        try
        {
            File.SetUnixFileMode(destinationFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.ThrowsAny<Exception>(() => DatabaseMigration.MigrateSimNeoDatabase(source, destination));
            File.SetUnixFileMode(destinationFolder, mode);
            using var recovered = DvrNextStore.Open(destination);
            Assert.Equal("Antigo", recovered.List().Single().Config.Name);
            Assert.DoesNotContain(Directory.EnumerateFiles(destinationFolder), f => f.Contains(".migrate-", StringComparison.Ordinal) || f.EndsWith(".tmp", StringComparison.Ordinal));
        }
        finally { File.SetUnixFileMode(destinationFolder, mode); }
    }

    [Fact]
    public async Task File_log_counts_failed_writes_as_dropped_instead_of_silently_processing_them()
    {
        var directory = TempDirectory();
        var blocker = Path.Combine(directory, "nao-e-pasta");
        File.WriteAllText(blocker, "bloqueia a pasta de logs");
        await using var log = new FileLog(blocker, new LogOptions { QueueCapacity = 64, WriteRetryDelay = TimeSpan.FromMilliseconds(100) });
        for (var i = 0; i < 10; i++) log.Info("falha de escrita " + i);
        Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
        Assert.True(log.DroppedCount > 0, "Escritas que falharam precisam contar como descartadas.");
    }

    [Fact]
    public void Channel_names_are_cleaned_and_factory_names_are_recognized()
    {
        Assert.Equal("Canal 01", ChannelNames.Clean(null, 0));
        Assert.Equal("Portão Norte", ChannelNames.Clean("  Portão \t  Norte \n", 5));
        Assert.Equal("Canal 16", ChannelNames.Clean("   ", 15));
        Assert.True(ChannelNames.IsPlaceholder("Canal 16", 15));
        Assert.True(ChannelNames.IsPlaceholder("Canal16", 15));
        Assert.True(ChannelNames.IsPlaceholder("Câmera 01", 0));
        Assert.True(ChannelNames.IsPlaceholder("Camera 2", 1));
        Assert.False(ChannelNames.IsPlaceholder("Portão Norte", 15));
        Assert.True(ChannelNames.PreferDvrName("Canal 16", "Portão", 15));
        Assert.False(ChannelNames.PreferDvrName("Portão", "Canal16", 15));
        Assert.False(ChannelNames.PreferDvrName("Canal 16", "Canal16", 15));
    }
}
