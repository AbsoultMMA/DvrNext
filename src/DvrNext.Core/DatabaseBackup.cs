using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DvrNext.Core;

/// <summary>Uma cópia guardada do cadastro.</summary>
public sealed record DatabaseCopy(string Path, DateTime Taken, int Devices);

/// <summary>O arquivo do cadastro existe, mas não pode ser lido.</summary>
public sealed class DatabaseDamagedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Cópias do cadastro na pasta "copias", ao lado dele: uma por dia, das últimas sete vezes em que o programa foi usado, e uma
/// antes de cada mudança de formato. As senhas continuam cifradas como no original. O arquivo com defeito nunca é apagado.
/// </summary>
public static class DatabaseBackup
{
    private const int Keep = 7;
    private const string DayFormat = "yyyy-MM-dd";
    private static readonly object Gate = new();

    public static string Folder(string databasePath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "copias");
    private static string Name(string databasePath) => Path.GetFileNameWithoutExtension(databasePath);
    private static string DayPath(string databasePath, DateTime day) => Path.Combine(Folder(databasePath), $"{Name(databasePath)}-{day.ToString(DayFormat, CultureInfo.InvariantCulture)}.db");

    /// <summary>Erro que só uma restauração resolve: arquivo corrompido ou que não é um banco.</summary>
    public static bool IsDamage(Exception? ex) => ex is DatabaseDamagedException or SqliteException { SqliteErrorCode: 11 or 26 };

    /// <summary>Arquivo que sumiu ou ficou vazio, por exemplo por queda de energia. Abrir assim criaria um cadastro novo.</summary>
    public static bool IsBlank(string databasePath) => !File.Exists(databasePath) || new FileInfo(databasePath).Length == 0;

    /// <summary>Guarda a cópia de hoje. Com <paramref name="refresh"/>, troca a que já existe, porque o cadastro acabou de mudar.</summary>
    /// <returns>Se uma cópia foi feita.</returns>
    public static bool Save(string databasePath, DateTime now, bool refresh = false, bool evenWithoutDevices = false)
    {
        lock (Gate)
        {
            var target = DayPath(databasePath, now);
            if (IsBlank(databasePath) || (!refresh && File.Exists(target))) return false;
            using (var source = Connect(databasePath, SqliteOpenMode.ReadOnly))
            {
                EnsureHealthy(source);
                // Um cadastro que ficou vazio não pode tomar o lugar das cópias boas.
                if (!evenWithoutDevices && Number(source, "SELECT count(*) FROM devices") == 0) return false;
                Copy(source, target);
            }
            foreach (var old in DayCopies(databasePath).OrderByDescending(c => c.Day).Skip(Keep)) TryDelete(old.Path);
            return true;
        }
    }

    /// <summary>Cópia no formato antigo, para ainda dar para voltar à versão anterior do programa. Feita uma vez só.</summary>
    internal static void SaveBeforeUpgrade(SqliteConnection source, string databasePath, long version)
    {
        var target = Path.Combine(Folder(databasePath), $"{Name(databasePath)}-formato-{version}.db");
        lock (Gate) if (!File.Exists(target)) Copy(source, target);
    }

    /// <summary>Guarda o cadastro atual antes de ele ser trocado pelo de um arquivo. Não entra nas opções de restauração automática.</summary>
    public static void SaveBeforeReplace(string databasePath, DateTime now)
    {
        lock (Gate)
        {
            using var source = Connect(databasePath, SqliteOpenMode.ReadOnly);
            Copy(source, Path.Combine(Folder(databasePath), $"{Name(databasePath)}-antes-de-restaurar-{now:yyyyMMdd-HHmmss}.db"));
        }
    }

    /// <summary>Cópias que abrem sem erro, da mais nova para a mais velha.</summary>
    public static List<DatabaseCopy> List(string databasePath)
    {
        var folder = Folder(databasePath);
        if (!Directory.Exists(folder)) return [];
        var paths = DayCopies(databasePath).Select(c => c.Path).Concat(Directory.EnumerateFiles(folder, $"{Name(databasePath)}-formato-*.db"));
        var result = new List<DatabaseCopy>();
        foreach (var path in paths)
            try
            {
                using var connection = Connect(path, SqliteOpenMode.ReadOnly);
                EnsureHealthy(connection);
                result.Add(new DatabaseCopy(path, File.GetLastWriteTime(path), (int)Number(connection, "SELECT count(*) FROM devices")));
            }
            catch (Exception ex) when (ex is SqliteException or DatabaseDamagedException or IOException) { AppLog.Warn($"A cópia {Path.GetFileName(path)} não pôde ser lida.", ex); }
        return [.. result.OrderByDescending(c => c.Taken)];
    }

    /// <summary>Põe a cópia no lugar do cadastro. O arquivo atual só muda de nome.</summary>
    public static void Restore(string databasePath, DatabaseCopy copy, DateTime now)
    {
        // Prepara antes de mexer no original: se faltar espaço, nada mudou.
        var ready = databasePath + ".restaurar";
        File.Copy(copy.Path, ready, overwrite: true);
        try { SetAside(databasePath, now); File.Move(ready, databasePath); }
        finally { TryDelete(ready); }
        AppLog.Warn($"Cadastro restaurado da cópia {Path.GetFileName(copy.Path)}, com {copy.Devices} equipamento(s).");
    }

    /// <summary>Tira do caminho o cadastro com defeito, para o programa criar um novo.</summary>
    public static void SetAside(string databasePath, DateTime now)
    {
        var mark = $".defeito-{now:yyyyMMdd-HHmmss}";
        for (var i = 2; File.Exists(databasePath + mark); i++) mark = $".defeito-{now:yyyyMMdd-HHmmss}-{i}";
        // O -wal guarda mudanças recentes e pode ajudar numa recuperação manual.
        foreach (var extra in new[] { "", "-wal", "-shm" })
            if (File.Exists(databasePath + extra)) File.Move(databasePath + extra, databasePath + mark + extra);
    }

    /// <summary>Procura defeitos em todo o arquivo. O cadastro é pequeno; leva poucos milissegundos.</summary>
    internal static void EnsureHealthy(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check(1);";
        if (command.ExecuteScalar() as string is var result && result != "ok") throw new DatabaseDamagedException("O arquivo do cadastro está danificado: " + result);
    }

    private static IEnumerable<(string Path, DateTime Day)> DayCopies(string databasePath)
    {
        var prefix = Name(databasePath) + "-";
        foreach (var path in Directory.EnumerateFiles(Folder(databasePath), prefix + "*.db"))
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path)[prefix.Length..], DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) yield return (path, day);
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 3 }.ToString());
        try { connection.Open(); return connection; } catch { connection.Dispose(); throw; }
    }

    private static long Number(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Copy(SqliteConnection source, string target)
    {
        var folder = Path.GetDirectoryName(target)!;
        // O cadastro tem endereços e usuários dos DVRs: no Linux, só o dono lê.
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temporary = target + ".tmp";
        TryDelete(temporary);
        try
        {
            using (var destination = Connect(temporary, SqliteOpenMode.ReadWriteCreate))
            {
                source.BackupDatabase(destination);
                // Um arquivo só, sem -wal ao lado.
                using var command = destination.CreateCommand();
                command.CommandText = "PRAGMA journal_mode = DELETE;";
                command.ExecuteNonQuery();
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, target, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
}
