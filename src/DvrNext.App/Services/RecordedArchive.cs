using System.Globalization;
using DvrNext.Core;
using DvrNext.Media.Recording;

namespace DvrNext.App.Services;

/// <summary>Onde está a gravação que a página Gravações mostra.</summary>
public enum ArchiveOrigin { Dvr, Computer, Server }

/// <summary>Um arquivo gravado fora do DVR. File é nulo quando ele está num servidor DvrNext, que o encontra pela hora de início.</summary>
public sealed record ArchivePiece(DateTime Start, DateTime End, RecordingFile? File = null);

/// <summary>Gravações em arquivos, deste computador ou de um servidor, no formato da linha do tempo.</summary>
internal static class RecordedArchive
{
    /// <summary>Entre um arquivo e o seguinte passa um instante; só uma falta maior aparece como falha.</summary>
    private static readonly TimeSpan Joined = TimeSpan.FromSeconds(3);

    /// <summary>Junta os arquivos seguidos num trecho só e corta o que passa do dia pesquisado.</summary>
    public static List<Recording> Timeline(ushort channel, IReadOnlyList<ArchivePiece> pieces, Stamp from, Stamp to)
    {
        DateTime first = Time(from), last = Time(to);
        var result = new List<Recording>(); (DateTime Start, DateTime End)? open = null;
        void Close()
        {
            if (open is not { } o) return;
            var start = o.Start < first ? first : o.Start; var end = o.End > last ? last : o.End;
            if (end - start >= TimeSpan.FromSeconds(1)) result.Add(new Recording(channel, At(start), At(end), "Regular"));
        }
        foreach (var piece in pieces.OrderBy(p => p.Start))
        {
            if (open is { } o && piece.Start - o.End <= Joined) { if (piece.End > o.End) open = (o.Start, piece.End); }
            else { Close(); open = (piece.Start, piece.End); }
        }
        Close();
        return result;
    }

    public static DateTime Time(Stamp stamp) => DateTime.ParseExact(stamp.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static Stamp At(DateTime time) => Stamp.Parse(time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
}
