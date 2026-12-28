using System.Security.Cryptography;
using System.Text.Json;

namespace DvrNext.Core;

/// <summary>Um equipamento com o número dele, que é o que liga o cadastro às gravações, telas e contas.</summary>
public sealed record NumberedDevice(long Id, DeviceDraft Config, string Password);

/// <summary>Tudo o que um servidor precisa para voltar igual em outro computador, menos as gravações.</summary>
public sealed record ServerBackupContent(string Version, DateTime Taken, List<NumberedDevice> Devices, string Server, string Recording);

/// <summary>
/// Cópia completa do servidor num arquivo protegido por senha. As cópias diárias ficam no mesmo disco e usam a chave daquele
/// computador; esta abre em qualquer um, então serve para quando o disco se perde.
/// </summary>
public static class ServerBackup
{
    private const string Format = "dvrnext-servidor-1";

    public static string Export(ServerBackupContent content, string password)
    {
        if (password.Length < DeviceTransfer.MinimumPassword) throw new DeviceTransferException($"Use uma senha de {DeviceTransfer.MinimumPassword} letras ou mais no arquivo.");
        return SealedFile.Seal(Format, JsonSerializer.SerializeToUtf8Bytes(content), password);
    }

    public static ServerBackupContent Import(string text, string password)
    {
        byte[]? plain = null;
        try
        {
            plain = SealedFile.Open(Format, text, password);
            var content = JsonSerializer.Deserialize<ServerBackupContent>(plain);
            if (content is not { Devices: not null, Server: not null, Recording: not null } || content.Devices.Any(d => d is not { Id: > 0, Config: not null, Password: not null }) || content.Devices.DistinctBy(d => d.Id).Count() != content.Devices.Count) throw new JsonException();
            foreach (var device in content.Devices) device.Config.Validate();
            return content;
        }
        catch (JsonException) { throw new DeviceTransferException("Este arquivo não é uma cópia de servidor do DvrNext."); }
        catch (CryptographicException) { throw new DeviceTransferException("Senha errada ou arquivo danificado."); }
        catch (DeviceValidationException ex) { throw new DeviceTransferException(ex.Message); }
        finally { if (plain is not null) Array.Clear(plain); }
    }
}
