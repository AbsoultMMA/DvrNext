using System.Globalization;
using System.Net;

namespace DvrNext.Core;

/// <summary>Lê no DVR os trechos gravados de um canal, no relógio dele, e a diferença para o relógio do computador.</summary>
public static class DvrArchive
{
    /// <summary>
    /// Consulta as gravações do canal entre <paramref name="from"/> e <paramref name="to"/>, em horário local do computador.
    /// O DVR devolve os horários no relógio dele; <see cref="DvrDay.ClockOffset"/> é a diferença (DVR menos computador).
    /// <paramref name="subtype"/> 0 é o vídeo principal (HD) e 1, o secundário (SD).
    /// </summary>
    public static async Task<DvrDay> ReadAsync(Device device, string password, ushort channel, DateTime from, DateTime to, byte subtype = 0, CancellationToken ct = default)
    {
        if (device.Config.Manufacturer != Manufacturer.Dahua || device.Config.Connection != ConnectionMode.Address)
            throw new ProtocolException(ProtocolErrorKind.Protocol, "Este DVR não fornece gravações para completar falhas. Só DVRs Intelbras/Dahua por IP ou domínio.");
        var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
        await using var session = await DahuaClient.ConnectAsync(new IPEndPoint(ip, device.Config.Port), device.Config.Username, password, DahuaWireMode.Legacy, ct).ConfigureAwait(false);
        var dvrNow = await session.CurrentTimeAsync(ct).ConfigureAwait(false);
        var offset = TimeSpan.FromSeconds(Math.Round((dvrNow - DateTime.Now).TotalSeconds));
        static Stamp At(DateTime value) => Stamp.Parse(value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        var records = await session.RecordingsAsync(channel, At(from + offset), At(to + offset), subtype, ct).ConfigureAwait(false);
        await session.KeepAliveAsync(ct).ConfigureAwait(false);
        return new DvrDay(records, offset);
    }
}
