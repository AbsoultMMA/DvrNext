using System.Net;

namespace DvrNext.Core;

/// <summary>O que o DVR sabe sobre um dia de uma câmera, no relógio dele.</summary>
public sealed record DvrDay(IReadOnlyList<Recording> Records, TimeSpan ClockOffset);

/// <summary>Lê no DVR quais trechos foram gravados por movimento.</summary>
public static class DvrMotion
{
    /// <summary>Acima disso, o relógio do DVR não serve para localizar o movimento nas gravações daqui.</summary>
    public static readonly TimeSpan MaxClockOffset = TimeSpan.FromSeconds(30);

    public static async Task<DvrDay> ReadAsync(Device device, string password, ushort channel, DateTime from, DateTime to, CancellationToken ct = default)
    {
        if (device.Config.Manufacturer != Manufacturer.Dahua || device.Config.Connection != ConnectionMode.Address)
            throw new ProtocolException(ProtocolErrorKind.Protocol, "Este DVR não informa os trechos com movimento.");
        var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
        await using var session = await DahuaClient.ConnectAsync(new IPEndPoint(ip, device.Config.Port), device.Config.Username, password, DahuaWireMode.Legacy, ct).ConfigureAwait(false);
        var clock = await session.CurrentTimeAsync(ct).ConfigureAwait(false) - DateTime.Now;
        static Stamp At(DateTime time) => Stamp.Parse(time.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        return new DvrDay(await session.RecordingsAsync(channel, At(from), At(to), 0, ct).ConfigureAwait(false), clock);
    }

    /// <summary>
    /// Trechos do intervalo que precisam ficar inteiros, ou null se a informação do DVR não basta. Só conta como parado o que
    /// o DVR gravou em modo contínuo; sem gravação lá, não há prova de que nada aconteceu. Um dia sem nenhum movimento
    /// também não serve: a detecção pode estar desligada.
    /// </summary>
    public static List<(DateTime From, DateTime To)>? Busy(DvrDay day, DateTime from, DateTime to, TimeSpan margin)
    {
        if (day.ClockOffset.Duration() > MaxClockOffset) return null;
        static DateTime Time(Stamp stamp) => DateTime.ParseExact(stamp.Value, "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        static bool Continuous(Recording r) => r.Kind.Split(',') is { Length: > 0 } kinds && kinds.All(k => k is "Timing" or "Regular");
        if (!day.Records.Any(r => r.Kind.Contains("Motion", StringComparison.Ordinal))) return null;
        var all = day.Records.Select(r => (Quiet: Continuous(r), From: Time(r.Start) - day.ClockOffset, To: Time(r.End) - day.ClockOffset)).ToList();
        margin += day.ClockOffset.Duration();
        var busy = all.Where(r => !r.Quiet).Select(r => (From: r.From - margin, To: r.To + margin)).ToList();
        // Lacunas: tudo que nenhum registro cobre. A troca de um registro para outro deixa 1 s ou 2 s, que não contam.
        var covered = from;
        foreach (var record in all.OrderBy(r => r.From))
        {
            if (record.From - covered > TimeSpan.FromSeconds(2)) busy.Add((covered, record.From));
            if (record.To > covered) covered = record.To;
        }
        if (to - covered > TimeSpan.FromSeconds(2)) busy.Add((covered, to));
        return [.. busy.Where(b => b.To > from && b.From < to).OrderBy(b => b.From)];
    }
}
