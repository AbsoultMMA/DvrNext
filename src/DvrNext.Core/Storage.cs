using Microsoft.Data.Sqlite;

namespace DvrNext.Core;

/// <summary>
/// Banco local. Lê o do SIMNeo 0.26.2 (esquemas 1 a 4) e o atualiza para a versão 5, que o SIMNeo não abre.
/// A senha é protegida com DPAPI no Windows, como no aplicativo original.
/// </summary>
public sealed class DvrNextStore : IDisposable
{
    private const long CurrentVersion = 5;
    private const string SchemaV1 = """
        CREATE TABLE devices (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            address TEXT NOT NULL COLLATE NOCASE,
            port INTEGER NOT NULL CHECK (port BETWEEN 1 AND 65535),
            username TEXT NOT NULL,
            manufacturer TEXT NOT NULL CHECK (manufacturer IN ('dahua', 'jufeng')),
            password_dpapi BLOB NOT NULL,
            UNIQUE (address, port, username, manufacturer)
        );
        CREATE TABLE channels (
            device_id INTEGER NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            number INTEGER NOT NULL CHECK (number BETWEEN 0 AND 65535),
            name TEXT NOT NULL,
            PRIMARY KEY (device_id, number)
        );
        PRAGMA user_version = 1;
        """;

    // O número identifica a câmera também nas gravações em disco. Não pode passar para outro aparelho depois de excluído.
    private const string SchemaV5 = """
        CREATE TABLE devices_v5 (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT NOT NULL,
            address TEXT NOT NULL COLLATE NOCASE,
            port INTEGER NOT NULL CHECK (port BETWEEN 1 AND 65535),
            username TEXT NOT NULL,
            manufacturer TEXT NOT NULL CHECK (manufacturer IN ('dahua', 'jufeng')),
            password_dpapi BLOB NOT NULL,
            connection_mode TEXT NOT NULL DEFAULT 'address' CHECK(connection_mode IN ('address','p2p')),
            serial TEXT,
            UNIQUE (address, port, username, manufacturer)
        );
        INSERT INTO devices_v5 (id, name, address, port, username, manufacturer, password_dpapi, connection_mode, serial)
            SELECT id, name, address, port, username, manufacturer, password_dpapi, connection_mode, serial FROM devices;
        DROP TABLE devices;
        ALTER TABLE devices_v5 RENAME TO devices;
        PRAGMA user_version = 5;
        """;

    private readonly SqliteConnection _connection;
    private readonly ICredentialProtector _protector;
    private readonly object _gate = new();

    private DvrNextStore(SqliteConnection connection, ICredentialProtector protector)
    {
        _connection = connection;
        _protector = protector;
    }

    public static DvrNextStore Open(string path, ICredentialProtector? protector = null)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        protector ??= DvrNextPaths.CreateDefaultProtector(full);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 3,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        try
        {
            KeepOldFormat(connection, full);
            Initialize(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        return new DvrNextStore(connection, protector);
    }

    /// <summary>Leitura leve e sem efeitos colaterais usada pelo supervisor antes de abrir a interface. Não cria o banco.</summary>
    public static Preferences? TryReadPreferences(string databasePath)
    {
        try
        {
            var full = Path.GetFullPath(databasePath);
            if (!File.Exists(full)) return null;
            var builder = new SqliteConnectionStringBuilder { DataSource = full, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM app_settings WHERE key = 'preferences'";
            return Preferences.Parse(command.ExecuteScalar() as string);
        }
        catch { return null; }
    }

    /// <summary>A mudança de formato não tem volta, e o programa anterior não abre o novo: guarda uma cópia antes.</summary>
    private static void KeepOldFormat(SqliteConnection connection, string path)
    {
        var version = Convert.ToInt64(Scalar(connection, null, "PRAGMA user_version;"));
        if (version is < 1 or >= CurrentVersion) return;
        try { DatabaseBackup.SaveBeforeUpgrade(connection, path, version); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException) { throw new InvalidOperationException("Não foi possível guardar uma cópia do cadastro antes de atualizar o formato. Confira o espaço em disco. " + ex.Message, ex); }
    }

    /// <summary>Procura defeitos no arquivo. Lança <see cref="DatabaseDamagedException"/>.</summary>
    public void EnsureHealthy() { lock (_gate) DatabaseBackup.EnsureHealthy(_connection); }

    private static void Initialize(SqliteConnection connection)
    {
        // A recriação da tabela abaixo não pode apagar os canais em cascata; o modo volta ao normal depois do commit.
        Execute(connection, null, "PRAGMA foreign_keys = OFF;");
        Execute(connection, null, "PRAGMA busy_timeout = 3000;");
        Execute(connection, null, "PRAGMA journal_mode = WAL;");
        using var transaction = connection.BeginTransaction();
        var version = Convert.ToInt64(Scalar(connection, transaction, "PRAGMA user_version;"));
        var originalVersion = version;
        switch (version)
        {
            case 0: Execute(connection, transaction, SchemaV1); break;
            case >= 1 and <= 5: break;
            default: throw new InvalidOperationException("O banco foi criado por uma versão mais recente do DvrNext.");
        }
        if (version < 2)
            Execute(connection, transaction, "ALTER TABLE devices ADD COLUMN connection_mode TEXT NOT NULL DEFAULT 'address' CHECK(connection_mode IN ('address','p2p')); PRAGMA user_version=2;");
        if (version < 3)
            Execute(connection, transaction, "CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL); PRAGMA user_version=3;");
        if (version < 4)
            Execute(connection, transaction, "ALTER TABLE devices ADD COLUMN serial TEXT; PRAGMA user_version=4;");
        if (version < 5)
        {
            Execute(connection, transaction, SchemaV5);
            // Bancos antigos podem ter números já excluídos com gravações no disco; um banco novo começa no 1.
            if (originalVersion > 0)
                Execute(connection, transaction, "INSERT INTO sqlite_sequence(name, seq) SELECT 'devices', 1000000 WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name='devices'); UPDATE sqlite_sequence SET seq=1000000 WHERE name='devices' AND seq<1000000;");
        }
        transaction.Commit();
        Execute(connection, null, "PRAGMA foreign_keys = ON;");
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public string? GetSetting(string key)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT value FROM app_settings WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
    }

    public void SetSetting(string key, string value)
    {
        lock (_gate) WriteSetting(null, key, value);
    }

    private void WriteSetting(SqliteTransaction? transaction, string key, string value)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO app_settings(key, value) VALUES($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>Insere todos os dispositivos em uma única transação; qualquer falha desfaz o lote.</summary>
    public int InsertBatch(IReadOnlyList<NewDevice> devices)
    {
        foreach (var device in devices) device.Config.Validate();
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            foreach (var device in devices) Insert(transaction, null, device.Config, device.Password);
            transaction.Commit();
            return devices.Count;
        }
    }

    /// <summary>
    /// Troca o cadastro e as configurações informadas pelos de uma cópia, tudo ou nada. Os equipamentos voltam com o mesmo
    /// número, que é o que os liga às gravações; um número já usado aqui continua sem poder ser reaproveitado.
    /// </summary>
    public void ReplaceAll(IReadOnlyList<NumberedDevice> devices, IReadOnlyDictionary<string, string> settings)
    {
        foreach (var device in devices) device.Config.Validate();
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            Execute(_connection, transaction, "DELETE FROM channels; DELETE FROM devices;");
            foreach (var device in devices) Insert(transaction, device.Id, device.Config, device.Password);
            foreach (var (key, value) in settings) WriteSetting(transaction, key, value);
            transaction.Commit();
        }
    }

    private void Insert(SqliteTransaction transaction, long? wanted, DeviceDraft d, string password)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO devices (id, name, address, port, username, manufacturer, password_dpapi, connection_mode, serial)
            VALUES ($id, $name, $address, $port, $username, $manufacturer, $password, $mode, $serial);
            SELECT last_insert_rowid();
            """;
        // Sem número, o banco escolhe o próximo que nunca foi usado.
        command.Parameters.AddWithValue("$id", (object?)wanted ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", d.Name.Trim());
        command.Parameters.AddWithValue("$address", d.Address);
        command.Parameters.AddWithValue("$port", d.Port);
        command.Parameters.AddWithValue("$username", d.Username.Trim());
        command.Parameters.AddWithValue("$manufacturer", ManufacturerText(d.Manufacturer));
        command.Parameters.AddWithValue("$password", _protector.Protect(password));
        command.Parameters.AddWithValue("$mode", d.Connection == ConnectionMode.P2p ? "p2p" : "address");
        command.Parameters.AddWithValue("$serial", (object?)d.Serial ?? DBNull.Value);
        var id = Convert.ToInt64(command.ExecuteScalar());
        foreach (var channel in d.Channels)
        {
            using var insert = _connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO channels(device_id, number, name) VALUES ($id, $number, $name)";
            insert.Parameters.AddWithValue("$id", id);
            insert.Parameters.AddWithValue("$number", channel.Number);
            insert.Parameters.AddWithValue("$name", channel.Name);
            insert.ExecuteNonQuery();
        }
    }

    public List<Device> List()
    {
        lock (_gate)
        {
            var devices = new List<(long Id, DeviceDraft Config)>();
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT id, name, address, port, username, manufacturer, connection_mode, serial FROM devices ORDER BY name COLLATE NOCASE, id";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var manufacturer = reader.GetString(5) switch
                    {
                        "dahua" => Manufacturer.Dahua,
                        "jufeng" => Manufacturer.Jufeng,
                        var other => throw new InvalidOperationException($"Fabricante desconhecido no banco local: {other}."),
                    };
                    var connection = reader.GetString(6) switch
                    {
                        "address" => ConnectionMode.Address,
                        "p2p" => ConnectionMode.P2p,
                        var other => throw new InvalidOperationException($"Modo de conexão desconhecido no banco local: {other}."),
                    };
                    var draft = new DeviceDraft
                    {
                        Name = reader.GetString(1),
                        Address = reader.GetString(2),
                        Port = reader.GetInt32(3),
                        Username = reader.GetString(4),
                        Manufacturer = manufacturer,
                        Connection = connection,
                        Serial = reader.IsDBNull(7) ? null : reader.GetString(7),
                    };
                    devices.Add((reader.GetInt64(0), draft));
                }
            }
            if (devices.Count == 0) return [];
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT device_id, number, name FROM channels ORDER BY device_id, number";
                using var reader = command.ExecuteReader();
                var lookup = devices.ToDictionary(d => d.Id, d => d.Config);
                while (reader.Read())
                {
                    if (lookup.TryGetValue(reader.GetInt64(0), out var config))
                        config.Channels.Add(new Channel((ushort)reader.GetInt32(1), reader.GetString(2)));
                }
            }
            var result = new List<Device>(devices.Count);
            foreach (var (id, config) in devices)
            {
                config.NormalizeSerials();
                result.Add(new Device(id, config));
            }
            return result;
        }
    }

    /// <summary>Senha vazia na edição preserva a credencial protegida existente, como no SIMNeo.</summary>
    public int Update(long id, NewDevice device)
    {
        device.Config.Validate();
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            var d = device.Config;
            int changed;
            using (var command = _connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "UPDATE devices SET name=$name, address=$address, port=$port, username=$username, manufacturer=$manufacturer, connection_mode=$mode, serial=$serial WHERE id=$id";
                command.Parameters.AddWithValue("$name", d.Name.Trim());
                command.Parameters.AddWithValue("$address", d.Address);
                command.Parameters.AddWithValue("$port", d.Port);
                command.Parameters.AddWithValue("$username", d.Username.Trim());
                command.Parameters.AddWithValue("$manufacturer", ManufacturerText(d.Manufacturer));
                command.Parameters.AddWithValue("$mode", d.Connection == ConnectionMode.P2p ? "p2p" : "address");
                command.Parameters.AddWithValue("$serial", (object?)d.Serial ?? DBNull.Value);
                command.Parameters.AddWithValue("$id", id);
                changed = command.ExecuteNonQuery();
            }
            if (changed == 0) throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
            if (device.Password.Length > 0)
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE devices SET password_dpapi=$password WHERE id=$id";
                command.Parameters.AddWithValue("$password", _protector.Protect(device.Password));
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
            Execute(transaction, "DELETE FROM channels WHERE device_id=$id", id);
            foreach (var channel in d.Channels)
            {
                using var insert = _connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO channels(device_id, number, name) VALUES ($id, $number, $name)";
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$number", channel.Number);
                insert.Parameters.AddWithValue("$name", channel.Name);
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
            return changed;
        }
    }

    private void Execute(SqliteTransaction transaction, string sql, long id)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public int Delete(long id)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM devices WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery();
        }
    }

    public string Password(long id)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT password_dpapi FROM devices WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            var value = command.ExecuteScalar();
            if (value is not byte[] blob) throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
            return _protector.Unprotect(blob);
        }
    }

    /// <summary>
    /// Acrescenta canais novos e preserva os nomes locais e os canais já existentes. De um servidor DvrNext, retira também
    /// as câmeras que ele deixou de liberar.
    /// </summary>
    public void SyncChannels(long id, IReadOnlyList<Channel> channels)
    {
        lock (_gate)
        {
            Device? current = null;
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT id, name, address, port, username, manufacturer, connection_mode, serial FROM devices WHERE id=$id";
                command.Parameters.AddWithValue("$id", id);
                using var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    var draft = new DeviceDraft
                    {
                        Name = reader.GetString(1),
                        Address = reader.GetString(2),
                        Port = reader.GetInt32(3),
                        Username = reader.GetString(4),
                        Manufacturer = reader.GetString(5) == "jufeng" ? Manufacturer.Jufeng : Manufacturer.Dahua,
                        Connection = reader.GetString(6) == "p2p" ? ConnectionMode.P2p : ConnectionMode.Address,
                        Serial = reader.IsDBNull(7) ? null : reader.GetString(7),
                    };
                    current = new Device(reader.GetInt64(0), draft);
                }
            }
            if (current is null) throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
            var validated = current.Config.Clone();
            validated.Channels = [.. channels];
            validated.Validate();
            var local = new List<Channel>();
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT number, name FROM channels WHERE device_id=$id ORDER BY number";
                command.Parameters.AddWithValue("$id", id);
                using var reader = command.ExecuteReader();
                while (reader.Read()) local.Add(new Channel((ushort)reader.GetInt32(0), reader.GetString(1)));
            }
            using var transaction = _connection.BeginTransaction();
            void Insert(Channel channel, bool ignore = false)
            {
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = (ignore ? "INSERT OR IGNORE " : "INSERT ") + "INTO channels(device_id, number, name) VALUES ($id, $number, $name)";
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$number", channel.Number);
                command.Parameters.AddWithValue("$name", ChannelNames.Clean(channel.Name, channel.Number));
                command.ExecuteNonQuery();
            }
            if (current.Config.IsServer)
            {
                foreach (var channel in channels) Insert(channel, ignore: true);
                if (channels.Count == 0) Execute(transaction, "DELETE FROM channels WHERE device_id=$id", id);
                else
                {
                    using var command = _connection.CreateCommand();
                    command.Transaction = transaction;
                    // Números vindos de ushort: não há texto externo na consulta.
                    command.CommandText = $"DELETE FROM channels WHERE device_id=$id AND number NOT IN ({string.Join(',', channels.Select(c => c.Number))})";
                    command.Parameters.AddWithValue("$id", id);
                    command.ExecuteNonQuery();
                }
            }
            else if (local.Count == 0)
            {
                // Equipamento ainda sem canais salvos: captura a lista do DVR.
                foreach (var channel in channels) Insert(channel);
            }
            else
            {
                // O cadastro local manda na quantidade: o DVR só completa nomes ainda genéricos.
                foreach (var channel in local)
                {
                    var reported = channels.FirstOrDefault(c => c.Number == channel.Number);
                    if (reported is null || !ChannelNames.PreferDvrName(channel.Name, reported.Name, channel.Number)) continue;
                    using var command = _connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "UPDATE channels SET name=$name WHERE device_id=$id AND number=$number";
                    command.Parameters.AddWithValue("$name", ChannelNames.Clean(reported.Name, channel.Number));
                    command.Parameters.AddWithValue("$id", id);
                    command.Parameters.AddWithValue("$number", channel.Number);
                    command.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }
    }

    private static string ManufacturerText(Manufacturer manufacturer) => manufacturer == Manufacturer.Dahua ? "dahua" : "jufeng";

    public void Dispose() => _connection.Dispose();
}
