using System.Globalization;
using System.Text;

namespace DvrNext.Core;

/// <summary>Garante uma única instância do DvrNext por banco de dados (arquivo .lock com trava exclusiva).</summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly FileStream _stream;

    public string LockPath { get; }

    private SingleInstanceGuard(FileStream stream, string lockPath)
    {
        _stream = stream;
        LockPath = lockPath;
    }

    public static string LockPathFor(string databasePath) => Path.GetFullPath(databasePath) + ".lock";

    /// <summary>Retorna null se outra instância já mantém o banco aberto.</summary>
    public static SingleInstanceGuard? TryAcquire(string databasePath)
    {
        var full = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var lockPath = full + ".lock";
        FileStream? stream = null;
        try
        {
            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            stream.SetLength(0);
            var bytes = Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            stream.Write(bytes);
            stream.Flush();
            return new SingleInstanceGuard(stream, lockPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stream?.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        try { _stream.Dispose(); } catch { }
    }
}
