using System.Security.Cryptography;
using System.Text.Json;

namespace DvrNext.Core;

public sealed class DeviceTransferException(string message) : Exception(message);

/// <summary>
/// Cadastro de DVRs num arquivo protegido por senha, para levar do app ao servidor. As senhas dos DVRs vão junto,
/// por isso o conteúdo inteiro é cifrado.
/// </summary>
public static class DeviceTransfer
{
    public const int MinimumPassword = 8;
    private const string Format = "dvrnext-dvrs-1";

    private sealed record Item(DeviceDraft Config, string Password);

    public static string Export(IEnumerable<NewDevice> devices, string password)
    {
        if (password.Length < MinimumPassword) throw new DeviceTransferException($"Use uma senha de {MinimumPassword} letras ou mais.");
        return SealedFile.Seal(Format, JsonSerializer.SerializeToUtf8Bytes(devices.Select(d => new Item(d.Config, d.Password))), password);
    }

    public static List<NewDevice> Import(string text, string password)
    {
        byte[]? plain = null;
        try
        {
            plain = SealedFile.Open(Format, text, password);
            var items = JsonSerializer.Deserialize<List<Item>>(plain);
            if (items is null || items.Any(i => i is not { Config: not null, Password: not null })) throw new JsonException();
            var devices = items.Select(i => NewDevice.Create(i.Config, i.Password)).ToList();
            foreach (var device in devices) device.Config.Validate();
            return devices;
        }
        catch (JsonException) { throw new DeviceTransferException("Este arquivo não é um cadastro exportado pelo DvrNext."); }
        catch (CryptographicException) { throw new DeviceTransferException("Senha errada ou arquivo danificado."); }
        catch (DeviceValidationException ex) { throw new DeviceTransferException(ex.Message); }
        finally { if (plain is not null) Array.Clear(plain); }
    }
}
