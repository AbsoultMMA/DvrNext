using System.Security.Cryptography;
using System.Text.Json;

namespace DvrNext.Core;

public sealed class DeviceTransferException(string message) : Exception(message);

/// <summary>
/// Cadastro de DVRs num arquivo protegido por senha, para levar do app ao servidor. As senhas dos DVRs vão junto,
/// por isso o conteúdo inteiro é cifrado (AES-256-GCM, chave derivada por PBKDF2).
/// </summary>
public static class DeviceTransfer
{
    public const int MinimumPassword = 8;
    private const string Format = "dvrnext-dvrs-1";
    private const int Iterations = 600_000;

    private sealed record Envelope(string Formato, byte[] Salt, byte[] Nonce, byte[] Tag, byte[] Dados);
    private sealed record Item(DeviceDraft Config, string Password);

    private static byte[] Key(string password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

    public static string Export(IEnumerable<NewDevice> devices, string password)
    {
        if (password.Length < MinimumPassword) throw new DeviceTransferException($"Use uma senha de {MinimumPassword} letras ou mais.");
        var plain = JsonSerializer.SerializeToUtf8Bytes(devices.Select(d => new Item(d.Config, d.Password)));
        byte[] salt = RandomNumberGenerator.GetBytes(16), nonce = RandomNumberGenerator.GetBytes(12), tag = new byte[16], cipher = new byte[plain.Length];
        using (var aes = new AesGcm(Key(password, salt), 16)) aes.Encrypt(nonce, plain, cipher, tag);
        Array.Clear(plain);
        return JsonSerializer.Serialize(new Envelope(Format, salt, nonce, tag, cipher));
    }

    public static List<NewDevice> Import(string text, string password)
    {
        try
        {
            var file = JsonSerializer.Deserialize<Envelope>(text);
            if (file is not { Formato: Format, Salt: not null, Nonce.Length: 12, Tag.Length: 16, Dados: not null }) throw new JsonException();
            var plain = new byte[file.Dados.Length];
            using (var aes = new AesGcm(Key(password, file.Salt), 16)) aes.Decrypt(file.Nonce, file.Dados, file.Tag, plain);
            var devices = JsonSerializer.Deserialize<List<Item>>(plain)!.Select(i => NewDevice.Create(i.Config, i.Password)).ToList();
            Array.Clear(plain);
            foreach (var device in devices) device.Config.Validate();
            return devices;
        }
        catch (JsonException) { throw new DeviceTransferException("Este arquivo não é um cadastro exportado pelo DvrNext."); }
        catch (CryptographicException) { throw new DeviceTransferException("Senha errada ou arquivo danificado."); }
        catch (DeviceValidationException ex) { throw new DeviceTransferException(ex.Message); }
    }
}
