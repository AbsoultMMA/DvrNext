using System.Security.Cryptography;
using System.Text;

namespace DvrNext.Core;

public interface ICredentialProtector
{
    byte[] Protect(string password);
    string Unprotect(byte[] protectedBytes);
}

/// <summary>DPAPI no escopo do usuário atual, igual ao usado pelo SIMNeo no Windows.</summary>
public sealed class DpapiCredentialProtector : ICredentialProtector
{
    public byte[] Protect(string password)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI disponível apenas no Windows.");
        return ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
    }

    public string Unprotect(byte[] protectedBytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI disponível apenas no Windows.");
        var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); } finally { Array.Clear(bytes); }
    }
}

/// <summary>Alternativa portátil para sistemas sem DPAPI: AES-256-GCM com chave local protegida por permissões do arquivo.</summary>
public sealed class AesFileCredentialProtector : ICredentialProtector, IDisposable
{
    private const int NonceSize = 12, TagSize = 16;
    private readonly byte[] _key;

    public AesFileCredentialProtector(string keyPath)
    {
        _key = LoadOrCreateKey(keyPath);
    }

    private static byte[] LoadOrCreateKey(string path)
    {
        if (File.Exists(path)) return ReadKey(path);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        var key = RandomNumberGenerator.GetBytes(32);
        // Grava num temporário e só então promove: uma queda no meio da escrita não deixa a chave pela metade.
        var temporary = Path.Combine(folder, $".credential-{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options)) { stream.Write(key); stream.Flush(flushToDisk: true); }
            try { File.Move(temporary, path, overwrite: false); return key; }
            catch (IOException) when (File.Exists(path)) { Array.Clear(key); return ReadKey(path); }
        }
        catch
        {
            Array.Clear(key);
            throw;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static byte[] ReadKey(string path)
    {
        var existing = File.ReadAllBytes(path);
        if (existing.Length != 32) throw new InvalidOperationException("Chave local de credenciais inválida.");
        if (!OperatingSystem.IsWindows()) RestrictPermissions(path);
        return existing;
    }

    private static void RestrictPermissions(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var wanted = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            if ((File.GetUnixFileMode(path) & ~wanted) != 0) File.SetUnixFileMode(path, wanted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Não foi possível restringir as permissões da chave local de credenciais (chmod 600).", ex);
        }
    }

    public byte[] Protect(string password)
    {
        var plain = Encoding.UTF8.GetBytes(password);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(_key, TagSize)) aes.Encrypt(nonce, plain, cipher, tag);
        Array.Clear(plain);
        var result = new byte[1 + NonceSize + TagSize + cipher.Length];
        result[0] = 1;
        nonce.CopyTo(result, 1);
        tag.CopyTo(result, 1 + NonceSize);
        cipher.CopyTo(result, 1 + NonceSize + TagSize);
        return result;
    }

    public string Unprotect(byte[] protectedBytes)
    {
        if (protectedBytes.Length < 1 + NonceSize + TagSize || protectedBytes[0] != 1) throw new CryptographicException("Credencial protegida inválida.");
        var nonce = protectedBytes.AsSpan(1, NonceSize);
        var tag = protectedBytes.AsSpan(1 + NonceSize, TagSize);
        var cipher = protectedBytes.AsSpan(1 + NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(_key, TagSize)) aes.Decrypt(nonce, cipher, tag, plain);
        try { return Encoding.UTF8.GetString(plain); } finally { Array.Clear(plain); }
    }

    public void Dispose() => Array.Clear(_key);
}

public static class DvrNextPaths
{
    public static string DataDirectory(string? xdgDataHome = null, string? userProfile = null)
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DvrNext");
        var home = string.IsNullOrWhiteSpace(userProfile) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : userProfile!;
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", "DvrNext");
        var xdg = xdgDataHome ?? Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdg)) return Path.Combine(xdg, "dvrnext");
        return Path.Combine(home, ".local", "share", "dvrnext");
    }

    public static string DefaultDatabasePath(string? xdgDataHome = null, string? userProfile = null) =>
        Path.Combine(DataDirectory(xdgDataHome, userProfile), "dvrnext.db");

    public static ICredentialProtector CreateDefaultProtector(string databasePath)
    {
        if (OperatingSystem.IsWindows()) return new DpapiCredentialProtector();
        return new AesFileCredentialProtector(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "credential.key"));
    }
}
