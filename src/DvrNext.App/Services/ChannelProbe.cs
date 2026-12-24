using System.Net;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App.Services;

public sealed record ChannelProbeResult(bool Ok, string Summary, string? Error)
{
    public static ChannelProbeResult Success(string summary) => new(true, summary, null);
    public static ChannelProbeResult Failure(string error) => new(false, "", error);
}

/// <summary>Testa um canal individual (SD/substream por padrão) para saber se ele entrega vídeo.</summary>
public interface IChannelProbe
{
    Task<ChannelProbeResult> ProbeAsync(Device device, Channel channel, CancellationToken ct);
}

/// <summary>Implementação real: monta a URL RTSP do canal e pede um primeiro quadro ao FFmpeg.</summary>
public sealed class RtspChannelProbe : IChannelProbe
{
    private readonly Func<long, string?> _passwordProvider;
    private readonly Func<string> _ffmpegPath;
    private readonly int _rtspPort;
    private readonly TimeSpan _timeout;

    public RtspChannelProbe(Func<long, string?> passwordProvider, Func<string> ffmpegPath, int rtspPort, TimeSpan? timeout = null)
    {
        _passwordProvider = passwordProvider;
        _ffmpegPath = ffmpegPath;
        _rtspPort = rtspPort;
        _timeout = timeout ?? TimeSpan.FromSeconds(8);
    }

    public async Task<ChannelProbeResult> ProbeAsync(Device device, Channel channel, CancellationToken ct)
    {
        try
        {
            var password = _passwordProvider(device.Id) ?? throw new InvalidOperationException("Senha do dispositivo indisponível.");
            var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
            var url = RtspUrls.Live(new IPEndPoint(ip, _rtspPort), device.Config.Username, password, channel.Number, hd: false);
            var result = await StreamProbe.ProbeAsync(_ffmpegPath(), url, _timeout, ct).ConfigureAwait(false);
            return result.Ok ? ChannelProbeResult.Success(result.Summary) : ChannelProbeResult.Failure(result.Error ?? "Sem vídeo.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLog.Warn("Falha ao verificar o canal.", ex); return ChannelProbeResult.Failure(DeviceSessionManager.Friendly(ex)); }
    }
}
