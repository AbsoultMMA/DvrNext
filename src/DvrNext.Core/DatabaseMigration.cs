using Microsoft.Data.Sqlite;

namespace DvrNext.Core;

public sealed record DatabaseMigrationResult(string DestinationPath, string? BackupPath, int DeviceCount, IReadOnlyList<string> Warnings);

/// <summary>Migração explícita de um banco legado do SIMNeo (esquema v1–v5) para o banco do DvrNext, com backup.</summary>
public static class DatabaseMigration
{
    public static DatabaseMigrationResult MigrateSimNeoDatabase(string sourcePath, string destinationPath)
    {
        var source = Path.GetFullPath(sourcePath);
        var destination = Path.GetFullPath(destinationPath);
        if (!File.Exists(source)) throw new FileNotFoundException("Banco de origem (simneo.db) não encontrado.", source);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("O banco de origem e o destino são o mesmo arquivo.");
        ValidateSource(source);

        string? backup = null;
        var hadDestination = File.Exists(destination);
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = destination + ".migrate-" + Guid.NewGuid().ToString("N") + ".tmp";
        string? backupTemporary = null;
        var touchedDestination = false;
        try
        {
            // O backup do destino só ganha o nome final depois de estar inteiro.
            if (hadDestination)
            {
                backup = NextBackupPath(destination);
                backupTemporary = backup + ".tmp";
                CopyDatabase(destination, backupTemporary);
                File.Move(backupTemporary, backup, overwrite: false);
                backupTemporary = null;
            }
            // A cópia da origem é feita num arquivo novo: o destino só é trocado quando ela está completa.
            CopyDatabase(source, temporary);
            touchedDestination = true;
            TryDelete(destination + "-wal"); TryDelete(destination + "-shm"); TryDelete(destination + "-journal");
            File.Move(temporary, destination, overwrite: true);
            temporary = null;
        }
        catch
        {
            if (temporary is not null) TryDelete(temporary);
            if (backupTemporary is not null) TryDelete(backupTemporary);
            if (touchedDestination && hadDestination && backup is not null)
            {
                TryDelete(destination + "-wal"); TryDelete(destination + "-shm"); TryDelete(destination + "-journal");
                try { CopyDatabase(backup, destination); } catch (Exception restoreError) { AppLog.Error("Não foi possível restaurar o backup do banco após falha na migração.", restoreError); }
            }
            throw;
        }

        using var store = DvrNextStore.Open(destination);
        var devices = store.List().Count;
        var warnings = new List<string>();
        if (!OperatingSystem.IsWindows())
            warnings.Add("Fora do Windows, senhas protegidas pelo DPAPI do SIMNeo não podem ser descriptografadas; reconfigure-as se necessário.");
        return new DatabaseMigrationResult(destination, backup, devices, warnings);
    }

    private static void ValidateSource(string source)
    {
        SqliteConnection? connection = null;
        try
        {
            var builder = new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var versionCommand = connection.CreateCommand();
            versionCommand.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt64(versionCommand.ExecuteScalar());
            if (version is < 1 or > 5) throw new InvalidOperationException($"Versão de banco SIMNeo incompatível: {version} (esperado 1 a 5).");
            using var tableCommand = connection.CreateCommand();
            tableCommand.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('devices', 'channels');";
            if (Convert.ToInt64(tableCommand.ExecuteScalar()) < 2)
                throw new InvalidOperationException("O arquivo não parece ser um banco do SIMNeo (tabelas devices/channels ausentes).");
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException("O arquivo de origem não é um banco SQLite válido.", ex);
        }
        finally { connection?.Dispose(); }
    }

    private static void CopyDatabase(string from, string to)
    {
        var sourceBuilder = new SqliteConnectionStringBuilder { DataSource = from, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        var destinationBuilder = new SqliteConnectionStringBuilder { DataSource = to, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
        using var source = new SqliteConnection(sourceBuilder.ToString());
        using var destination = new SqliteConnection(destinationBuilder.ToString());
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
    }

    private static string NextBackupPath(string destination)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var candidate = $"{destination}.bak-{stamp}";
        var index = 1;
        while (File.Exists(candidate)) candidate = $"{destination}.bak-{stamp}-{index++}";
        return candidate;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
