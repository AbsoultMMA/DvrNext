using System.Net;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>URLs RTSP equivalentes às do SIMNeo (Dahua/Intelbras).</summary>
public static class RtspUrls
{
    public static string Live(IPEndPoint endpoint, string username, string password, ushort channel, bool hd)
    {
        var credentials = Credentials(username, password);
        var subtype = hd ? 0 : 1;
        return $"rtsp://{credentials}@{endpoint}/cam/realmonitor?channel={(int)channel + 1}&subtype={subtype}";
    }

    public static string Playback(IPEndPoint endpoint, string username, string password, ushort channel, Stamp start, Stamp end)
    {
        var credentials = Credentials(username, password);
        return $"rtsp://{credentials}@{endpoint}/cam/playback?channel={(int)channel + 1}&starttime={start.Rtsp()}&endtime={end.Rtsp()}";
    }

    public static string Export(IPEndPoint endpoint, string username, string password, ushort channel, Stamp start, Stamp end, bool hd)
    {
        var uri = Playback(endpoint, username, password, channel, start, end);
        return hd ? uri : uri + "&subtype=1";
    }

    private static string Credentials(string username, string password) =>
        $"{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(password)}";
}
