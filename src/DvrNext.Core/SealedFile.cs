using System.Security.Cryptography;
using System.Text.Json;

namespace DvrNext.Core;

/// <summary>Arquivo de texto protegido por senha: AES-256-GCM com chave derivada por PBKDF2. Quem o abre sem a senha não lê nada.</summary>
internal static class SealedFile
{
    private const int Iterations = 600_000;
    private sealed record Envelope(string Formato, byte[] Salt, byte[] Nonce, byte[] Tag, byte[] Dados);

    private static byte[] Key(string password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

    /// <summary>Cifra e apaga da memória o conteúdo recebido.</summary>
    public static string Seal(string format, byte[] plain, string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16), nonce = RandomNumberGenerator.GetBytes(12), tag = new byte[16], cipher = new byte[plain.Length];
        using (var aes = new AesGcm(Key(password, salt), 16)) aes.Encrypt(nonce, plain, cipher, tag);
        Array.Clear(plain);
        return JsonSerializer.Serialize(new Envelope(format, salt, nonce, tag, cipher));
    }

    /// <summary>Lança <see cref="JsonException"/> se não for este formato e <see cref="CryptographicException"/> se a senha estiver errada.</summary>
    public static byte[] Open(string format, string text, string password)
    {
        var file = JsonSerializer.Deserialize<Envelope>(text);
        if (file is not { Salt: not null, Nonce: { Length: 12 }, Tag: { Length: 16 }, Dados: not null } || file.Formato != format) throw new JsonException();
        var plain = new byte[file.Dados.Length];
        using (var aes = new AesGcm(Key(password, file.Salt), 16)) aes.Decrypt(file.Nonce, file.Dados, file.Tag, plain);
        return plain;
    }
}
