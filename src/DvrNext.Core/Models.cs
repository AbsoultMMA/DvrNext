using System.Text;

namespace DvrNext.Core;

public enum Manufacturer { Dahua, Jufeng }

public enum ConnectionMode { Address, P2p }

public sealed record Channel(ushort Number, string Name);

public sealed class DeviceValidationException(string message) : Exception(message);

/// <summary>Rascunho mutável de um dispositivo, equivalente ao DeviceDraft do SIMNeo.</summary>
public sealed class DeviceDraft
{
    public string? Serial { get; set; }
    public ConnectionMode Connection { get; set; } = ConnectionMode.Address;
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; } = 37777;
    public string Username { get; set; } = "admin";
    public Manufacturer Manufacturer { get; set; } = Manufacturer.Dahua;
    public List<Channel> Channels { get; set; } = [];

    /// <summary>
    /// Marca, no campo de serial, um DvrNext Server cadastrado como dispositivo. Assim o banco continua no formato do SIMNeo,
    /// que não aceita um fabricante novo.
    /// </summary>
    public const string ServerMark = "DVRNEXT-SERVER";
    public bool IsServer => Connection == ConnectionMode.Address && Serial == ServerMark;

    public DeviceDraft Clone() => new()
    {
        Serial = Serial,
        Connection = Connection,
        Name = Name,
        Address = Address,
        Port = Port,
        Username = Username,
        Manufacturer = Manufacturer,
        Channels = [.. Channels],
    };

    public static string AsciiUpper(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
            builder.Append(c is >= 'a' and <= 'z' ? (char)(c - 32) : c);
        return builder.ToString();
    }

    private static bool IsSerialText(string value)
    {
        if (value.Length == 0 || value.Length > 64) return false;
        foreach (var c in value)
        {
            var ok = c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-';
            if (!ok) return false;
        }
        return true;
    }

    public void NormalizeSerials()
    {
        if (Connection == ConnectionMode.P2p) Address = AsciiUpper(Address);
        if (Serial is not null) Serial = AsciiUpper(Serial);
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Username))
            throw new DeviceValidationException("Informe nome e usuário do equipamento.");
        if (Address.Length == 0 || Address.Any(char.IsWhiteSpace) || Address.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0)
            throw new DeviceValidationException("Informe apenas o IP ou domínio, sem URL ou espaços.");
        if (Connection == ConnectionMode.P2p && !IsSerialText(Address))
            throw new DeviceValidationException("Informe um serial válido para a conexão Cloud/P2P.");
        if (Port is < 1 or > 65535)
            throw new DeviceValidationException("A porta deve estar entre 1 e 65535.");
        if (Serial is not null && (Connection != ConnectionMode.Address || !IsSerialText(Serial)))
            throw new DeviceValidationException("Informe um serial válido para a conexão alternativa.");
        var numbers = new HashSet<ushort>();
        foreach (var channel in Channels)
        {
            if (string.IsNullOrWhiteSpace(channel.Name) || !numbers.Add(channel.Number))
                throw new DeviceValidationException("Cada canal precisa de nome e número único.");
        }
    }
}

public sealed record Device(long Id, DeviceDraft Config);

/// <summary>Dispositivo pronto para gravação, com a senha em texto apenas em memória.</summary>
public sealed class NewDevice(DeviceDraft config, string password)
{
    public DeviceDraft Config { get; } = config;
    public string Password { get; } = password;

    public static NewDevice Create(DeviceDraft config, string password)
    {
        config.NormalizeSerials();
        return new NewDevice(config, password);
    }
}
