using System.Net;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>URLs RTSP equivalentes às do SIMNeo (Dahua/Intelbras).</summary>
public static class RtspUrls
{
    public static string Live(IPEndPoint endpoint, string username, string password, ushort channel, bool hd)
    {
        var credentials = Credentials(username, password);
        return $"rtsp://{credentials}@{endpoint}{LivePath(channel, hd)}";
    }

    /// <summary>URL local (sem credenciais) para usar com um proxy que autentica o DVR.</summary>
    public static string Live(IPEndPoint endpoint, ushort channel, bool hd) => $"rtsp://{endpoint}{LivePath(channel, hd)}";

    public static string Playback(IPEndPoint endpoint, string username, string password, ushort channel, Stamp start, Stamp end)
    {
        var credentials = Credentials(username, password);
        return $"rtsp://{credentials}@{endpoint}{PlaybackPath(channel, start, end)}";
    }

    /// <summary>URL local (sem credenciais) para usar com um proxy que autentica o DVR.</summary>
    public static string Playback(IPEndPoint endpoint, ushort channel, Stamp start, Stamp end) => $"rtsp://{endpoint}{PlaybackPath(channel, start, end)}";

    public static string Export(IPEndPoint endpoint, string username, string password, ushort channel, Stamp start, Stamp end, bool hd)
    {
        var uri = Playback(endpoint, username, password, channel, start, end);
        return hd ? uri : uri + "&subtype=1";
    }

    /// <summary>URL local (sem credenciais) para usar com um proxy que autentica o DVR.</summary>
    public static string Export(IPEndPoint endpoint, ushort channel, Stamp start, Stamp end, bool hd)
    {
        var uri = Playback(endpoint, channel, start, end);
        return hd ? uri : uri + "&subtype=1";
    }

    private static string LivePath(ushort channel, bool hd) =>
        $"/cam/realmonitor?channel={(int)channel + 1}&subtype={(hd ? 0 : 1)}";

    private static string PlaybackPath(ushort channel, Stamp start, Stamp end) =>
        $"/cam/playback?channel={(int)channel + 1}&starttime={start.Rtsp()}&endtime={end.Rtsp()}";

    private static string Credentials(string username, string password) =>
        $"{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(password)}";
}
