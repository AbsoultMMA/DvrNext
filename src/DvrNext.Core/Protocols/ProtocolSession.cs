using System.Net;
using System.Net.Sockets;

namespace DvrNext.Core;

public interface IProtocolSession : IAsyncDisposable
{
    TimeSpan KeepAliveInterval { get; }
    Task<List<Channel>> ChannelsAsync(CancellationToken ct = default);
    Task KeepAliveAsync(CancellationToken ct = default);
}

public static class DeviceEndpoints
{
    /// <summary>Resolve o endereço do DVR com limite de 8 s, como o SIMNeo.</summary>
    public static async Task<IPAddress> ResolveAsync(DeviceDraft config, CancellationToken ct = default)
    {
        if (IPAddress.TryParse(config.Address, out var literal)) return literal;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(config.Address, deadline.Token).ConfigureAwait(false);
            return addresses.FirstOrDefault() ?? throw new ProtocolException(ProtocolErrorKind.Communication, "Endereço do equipamento não encontrado.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProtocolException(ProtocolErrorKind.Timeout, "Tempo limite na comunicação com o DVR.");
        }
        catch (SocketException ex)
        {
            throw new ProtocolException(ProtocolErrorKind.Communication, $"Endereço do equipamento não encontrado: {ex.Message}", -1, ex);
        }
    }
}

/// <summary>Abre a sessão de cadastro/canais para Intelbras/Dahua (login legado) ou Jufeng (DVRIP).</summary>
public sealed class ProtocolSession : IProtocolSession
{
    private readonly DahuaClient? _dahua;
    private readonly DvripClient? _dvrip;
    private readonly ServerClient? _server;

    private ProtocolSession(DahuaClient? dahua, DvripClient? dvrip) { _dahua = dahua; _dvrip = dvrip; }
    private ProtocolSession(ServerClient server) => _server = server;

    public TimeSpan KeepAliveInterval => _dahua?.KeepAliveInterval ?? _dvrip?.KeepAliveInterval ?? TimeSpan.FromSeconds(20);

    public static async Task<ProtocolSession> OpenAsync(DeviceDraft config, string password, CancellationToken ct = default)
    {
        if (config.Connection == ConnectionMode.P2p || config.Address.StartsWith("serial:", StringComparison.OrdinalIgnoreCase))
            throw new ProtocolException(ProtocolErrorKind.Protocol, "Conexão Cloud/P2P por serial ainda não está disponível nesta versão. Use o endereço IP/domínio.");
        if (config.IsServer) return new ProtocolSession(ServerClient.For(config, password));
        var ip = await DeviceEndpoints.ResolveAsync(config, ct).ConfigureAwait(false);
        var endpoint = new IPEndPoint(ip, config.Port);
        if (config.Manufacturer == Manufacturer.Dahua)
            return new ProtocolSession(await DahuaClient.ConnectAsync(endpoint, config.Username, password, DahuaWireMode.Legacy, ct).ConfigureAwait(false), null);
        return new ProtocolSession(null, await DvripClient.ConnectAsync(endpoint, config.Username, password, ct).ConfigureAwait(false));
    }

    public Task<List<Channel>> ChannelsAsync(CancellationToken ct = default) => _server is not null ? _server.CamerasAsync(ct) : _dahua is not null ? _dahua.ChannelsAsync(ct) : _dvrip!.ChannelsAsync(ct);
    public Task KeepAliveAsync(CancellationToken ct = default) => _server is not null ? _server.CamerasAsync(ct) : _dahua is not null ? _dahua.KeepAliveAsync(ct) : _dvrip!.KeepAliveAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_dahua is not null) await _dahua.DisposeAsync().ConfigureAwait(false);
        if (_dvrip is not null) await _dvrip.DisposeAsync().ConfigureAwait(false);
    }
}

public static class DeviceProbe
{
    public static async Task<(List<Channel> Channels, string Route)> ProbeAsync(DeviceDraft config, string password, CancellationToken ct = default)
    {
        config.NormalizeSerials();
        config.Validate();
        if (config.Connection == ConnectionMode.P2p)
            throw new ProtocolException(ProtocolErrorKind.Protocol, "Conexão Cloud/P2P por serial ainda não está disponível nesta versão. Use o endereço IP/domínio.");
        try
        {
            await using var session = await ProtocolSession.OpenAsync(config, password, ct).ConfigureAwait(false);
            var channels = await session.ChannelsAsync(ct).ConfigureAwait(false);
            if (channels.Count == 0) throw new ProtocolException(ProtocolErrorKind.Protocol, "O DVR não informou canais de vídeo.");
            return (channels, config.IsServer ? "servidor DvrNext" : "IP / domínio");
        }
        catch (ProtocolException ex) when (config.Serial is not null && !config.IsServer)
        {
            throw new ProtocolException(ex.Kind, $"Conexão por IP falhou ({ex.Message}); a conexão alternativa por serial (Cloud/P2P) ainda não está disponível nesta versão.", ex.Code, ex);
        }
    }

    public static string Message(int channelCount, string route) => $"Conexão testada por {route}: {channelCount} {(channelCount == 1 ? "canal encontrado" : "canais encontrados")}.";
}
