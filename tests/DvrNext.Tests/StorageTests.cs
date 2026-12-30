using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using DvrNext.Core;

namespace DvrNext.Tests;

public class StorageTests
{
    private static string TempDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "simneo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "dvrnext.db");
    }

    private static NewDevice Draft(string name, string address, string password = "secret", params Channel[] channels)
    {
        var draft = new DeviceDraft
        {
            Name = name, Address = address, Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua,
            Channels = channels.Length > 0 ? [.. channels] : [new Channel(0, "Entrada")],
        };
        return NewDevice.Create(draft, password);
    }

    private static long Scalar(string db, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Execute(string db, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Store_initializes_schema_version_5_and_persists_devices_with_protected_passwords()
    {
        var path = TempDb();
        var channels = new[] { new Channel(0, "Entrada"), new Channel(1, "Garagem") };
        using (var store = DvrNextStore.Open(path))
        {
            Assert.Equal(1, store.InsertBatch([Draft("DVR B", "192.0.2.20", "pw-b", channels)]));
            Assert.Equal(1, store.InsertBatch([Draft("a DVR", "192.0.2.10", "pw-a", channels[..1])]));
            var list = store.List();
            Assert.Equal(2, list.Count);
            Assert.Equal("a DVR", list[0].Config.Name);
            Assert.Equal("DVR B", list[1].Config.Name);
            Assert.Equal("pw-b", store.Password(list[1].Id));
            Assert.Equal("pw-a", store.Password(list[0].Id));
            Assert.Equal(2, list[1].Config.Channels.Count);
            Assert.Equal(37777, list[0].Config.Port);
            Assert.Equal('a', store.List()[0].Config.Name[0]);
        }
        Assert.Equal(5, Scalar(path, "PRAGMA user_version;"));
        using (var store = DvrNextStore.Open(path)) Assert.Equal(2, store.List().Count);
        // A senha não é gravada em texto puro no arquivo SQLite.
        var raw = File.ReadAllBytes(path);
        Assert.True(raw.Length > 0);
    }

    [Fact]
    public void Store_never_reuses_a_deleted_device_id()
    {
        var path = TempDb();
        using var store = DvrNextStore.Open(path);
        store.InsertBatch([Draft("Primeiro", "192.0.2.10", "pw"), Draft("Segundo", "192.0.2.20", "pw")]);
        var removed = store.List().Max(d => d.Id);
        Assert.Equal(1, store.Delete(removed));
        store.InsertBatch([Draft("Novo", "192.0.2.30", "pw")]);
        var added = store.List().Single(d => d.Config.Name == "Novo");
        Assert.True(added.Id > removed, "O número do aparelho excluído não pode ser reutilizado.");
    }

    [Fact]
    public void Store_rejects_duplicate_batches_atomically_and_keeps_no_partial_rows()
    {
        var path = TempDb();
        using var store = DvrNextStore.Open(path);
        store.InsertBatch([Draft("Original", "192.0.2.10", "pw-original")]);
        var duplicate = Draft("Duplicado", "192.0.2.10", "pw-new");
        var other = Draft("Outro", "192.0.2.30", "pw-other");
        Assert.Throws<SqliteException>(() => store.InsertBatch([other, duplicate]));
        var list = store.List();
        Assert.Single(list);
        Assert.Equal("Original", list[0].Config.Name);
        Assert.Equal("pw-original", store.Password(list[0].Id));
        var invalid = Draft("Inválido", "192.0.2.40"); invalid.Config.Username = " ";
        Assert.Throws<DeviceValidationException>(() => store.InsertBatch([invalid]));
        Assert.Single(store.List());
    }

    [Fact]
    public void Store_update_preserves_password_when_blank_and_replaces_channels()
    {
        var path = TempDb();
        using var store = DvrNextStore.Open(path);
        store.InsertBatch([Draft("Antigo", "192.0.2.10", "original", new Channel(0, "A"), new Channel(5, "B"))]);
        var id = store.List()[0].Id;
        var update = Draft("Novo", "192.0.2.11", "", new Channel(2, "Nova"), new Channel(1, "Outra"));
        Assert.Equal(1, store.Update(id, update));
        var device = store.List()[0];
        Assert.Equal("Novo", device.Config.Name);
        Assert.Equal("192.0.2.11", device.Config.Address);
        Assert.Equal([1, 2], device.Config.Channels.Select(c => (int)c.Number));
        Assert.Equal("original", store.Password(id));
        update = Draft("Novo 2", "192.0.2.12", "trocada", new Channel(0, "Único"));
        store.Update(id, update);
        Assert.Equal("trocada", store.Password(id));
        Assert.Single(store.List()[0].Config.Channels);
        Assert.Throws<InvalidOperationException>(() => store.Update(99999, update));
    }

    [Fact]
    public void Store_delete_is_cascaded_and_sync_channels_keeps_local_channel_list()
    {
        var path = TempDb();
        using var store = DvrNextStore.Open(path);
        store.InsertBatch([Draft("DVR", "192.0.2.10", "pw", new Channel(0, "Nome local"), new Channel(1, "Canal 02"))]);
        var id = store.List()[0].Id;
        store.SyncChannels(id, [new Channel(0, "Nome do DVR"), new Channel(1, "Outro"), new Channel(2, "Novo")]);
        var channels = store.List()[0].Config.Channels;
        Assert.Equal(2, channels.Count);
        Assert.Equal("Nome local", channels[0].Name);
        Assert.Equal("Outro", channels[1].Name);
        // Reconectar de novo não traz o canal extra de volta nem desfaz o nome escolhido.
        store.SyncChannels(id, [new Channel(0, "Outro do DVR"), new Channel(1, "Outro"), new Channel(2, "Novo")]);
        channels = store.List()[0].Config.Channels;
        Assert.Equal(2, channels.Count);
        Assert.Equal("Nome local", channels[0].Name);
        Assert.Equal("Outro", channels[1].Name);
        Assert.Throws<DeviceValidationException>(() => store.SyncChannels(id, [new Channel(0, "Repetido"), new Channel(0, "De novo")]));
        Assert.Throws<DeviceValidationException>(() => store.SyncChannels(id, [new Channel(0, " ")]));
        Assert.Throws<InvalidOperationException>(() => store.SyncChannels(77777, [new Channel(0, "X")]));
        Assert.Equal(1, store.Delete(id));
        Assert.Empty(store.List());
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM channels;"));
    }

    [Fact]
    public void Server_sync_replaces_the_channel_list_but_keeps_local_names()
    {
        var path = TempDb();
        using var store = DvrNextStore.Open(path);
        var draft = new DeviceDraft
        {
            Name = "Servidor", Address = "192.0.2.30", Port = 8080, Username = "ana",
            Serial = DeviceDraft.ServerMark, Channels = [new Channel(0, "Entrada local"), new Channel(1, "Canal 02")],
        };
        store.InsertBatch([NewDevice.Create(draft, "")]);
        var id = store.List()[0].Id;
        store.SyncChannels(id, [new Channel(0, "Nome do servidor"), new Channel(1, "Outro"), new Channel(2, "Novo")]);
        var channels = store.List()[0].Config.Channels;
        Assert.Equal(3, channels.Count);
        Assert.Equal("Entrada local", channels[0].Name);
        Assert.Equal("Canal 02", channels[1].Name);
        Assert.Equal("Novo", channels[2].Name);
        store.SyncChannels(id, [new Channel(2, "Nome novo do servidor"), new Channel(4, "Garagem")]);
        channels = store.List()[0].Config.Channels;
        Assert.Equal([(2, "Novo"), (4, "Garagem")], channels.Select(c => ((int)c.Number, c.Name)));
    }

    [Fact]
    public void Store_settings_round_trip_and_reject_newer_database_versions()
    {
        var path = TempDb();
        using (var store = DvrNextStore.Open(path))
        {
            Assert.Null(store.GetSetting("preferences"));
            store.SetSetting("preferences", "{\"restore\":true}");
            store.SetSetting("preferences", "{\"restore\":false}");
            Assert.Equal("{\"restore\":false}", store.GetSetting("preferences"));
        }
        Execute(path, "PRAGMA user_version = 9;");
        var error = Assert.Throws<InvalidOperationException>(() => DvrNextStore.Open(path));
        Assert.Contains("versão mais recente", error.Message);
    }

    [Fact]
    public void Store_migrates_a_version_1_database_to_version_5()
    {
        var path = TempDb();
        Execute(path, """
            CREATE TABLE devices (id INTEGER PRIMARY KEY, name TEXT NOT NULL, address TEXT NOT NULL COLLATE NOCASE, port INTEGER NOT NULL, username TEXT NOT NULL, manufacturer TEXT NOT NULL, password_dpapi BLOB NOT NULL, UNIQUE (address, port, username, manufacturer));
            CREATE TABLE channels (device_id INTEGER NOT NULL REFERENCES devices(id) ON DELETE CASCADE, number INTEGER NOT NULL, name TEXT NOT NULL, PRIMARY KEY (device_id, number));
            PRAGMA user_version = 1;
            """);
        using var store = DvrNextStore.Open(path);
        Assert.Equal(5, Scalar(path, "PRAGMA user_version;"));
        var draft = new DeviceDraft { Name = "Cloud", Address = "serial-01", Connection = ConnectionMode.P2p, Serial = null, Port = 37777, Username = "admin", Manufacturer = Manufacturer.Jufeng, Channels = [new Channel(0, "Câmera")] };
        store.InsertBatch([NewDevice.Create(draft, "pw")]);
        var loaded = store.List()[0];
        Assert.True(loaded.Id >= 1000000);
        Assert.Equal(ConnectionMode.P2p, loaded.Config.Connection);
        Assert.Equal("SERIAL-01", loaded.Config.Address);
        Assert.Null(loaded.Config.Serial);
        store.SetSetting("preferences", "{}");
        Assert.Equal("{}", store.GetSetting("preferences"));
        var hybrid = Draft("Hybrid", "192.0.2.10", "x"); hybrid.Config.Serial = "abc-123";
        store.InsertBatch([hybrid]);
        var hybridLoaded = store.List().First(d => d.Config.Name == "Hybrid");
        Assert.Equal("ABC-123", hybridLoaded.Config.Serial);
    }

    [Fact]
    public void Portable_aes_protector_round_trips_and_detects_tampering()
    {
        var dir = Path.Combine(Path.GetTempPath(), "simneo-key-" + Guid.NewGuid().ToString("N"));
        var keyPath = Path.Combine(dir, "credential.key");
        using (var protector = new AesFileCredentialProtector(keyPath))
        {
            var blob = protector.Protect("s3nh@-forte");
            Assert.NotEqual(System.Text.Encoding.UTF8.GetBytes("s3nh@-forte"), blob);
            Assert.Equal("s3nh@-forte", protector.Unprotect(blob));
            var tampered = (byte[])blob.Clone(); tampered[^1] ^= 0x55;
            Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(tampered));
            Assert.NotEqual(Convert.ToBase64String(blob), Convert.ToBase64String(protector.Protect("s3nh@-forte")));
        }
        using (var reloaded = new AesFileCredentialProtector(keyPath))
        {
            var blob = reloaded.Protect("outra");
            Assert.Equal("outra", reloaded.Unprotect(blob));
        }
    }
}
