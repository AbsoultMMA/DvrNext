using System.Net;

namespace DvrNext.Core;

/// <summary>Consultas de gravações no DVR (Intelbras/Dahua) para a reprodução e a exportação.</summary>
public static class ArchiveGateway
{
    public static async Task<List<Recording>> SearchAsync(Device device, string password, ushort channel, Stamp start, Stamp end, byte subtype = 0, CancellationToken ct = default)
    {
        if (device.Config.IsServer || device.Config.Manufacturer != Manufacturer.Dahua)
            throw new ProtocolException(ProtocolErrorKind.Protocol, "Este programa só lê as gravações de DVRs Intelbras/Dahua. Se este computador grava a câmera, escolha Neste computador.");
        if (device.Config.Connection != ConnectionMode.Address)
            throw new ProtocolException(ProtocolErrorKind.Protocol, "Reprodução por serial (Cloud/P2P) ainda não está disponível nesta versão. Use o endereço IP/domínio ou, se este computador grava a câmera, escolha Neste computador.");
        var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
        await using var session = await DahuaClient.ConnectAsync(new IPEndPoint(ip, device.Config.Port), device.Config.Username, password, DahuaWireMode.Legacy, ct).ConfigureAwait(false);
        var records = await session.RecordingsAsync(channel, start, end, subtype, ct).ConfigureAwait(false);
        await session.KeepAliveAsync(ct).ConfigureAwait(false);
        return records;
    }
}
