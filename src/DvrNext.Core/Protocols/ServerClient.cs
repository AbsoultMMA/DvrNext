using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace DvrNext.Core;

/// <summary>
/// Fala com um DvrNext Server cadastrado como dispositivo. Um login atende todas as câmeras da mesma conta,
/// e uma recusa vale por alguns segundos, para várias câmeras não repetirem a senha errada ao mesmo tempo.
/// </summary>
public sealed class ServerClient
{
    private const string CookieName = "dvrnext";
    private static readonly TimeSpan RefusalMemory = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RateLimitMemory = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    // Sem redirecionamento: a senha só vai ao endereço que a pessoa digitou.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(8), PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly Dictionary<(string, string, string), ServerClient> Clients = [];

    private readonly string _base, _user, _password;
    private readonly SemaphoreSlim _login = new(1, 1);
    private string? _token;
    private long _refusedUntil;

    private ServerClient(string address, string user, string password) { _base = address; _user = user; _password = password; }

    public static string BaseUrl(DeviceDraft config) => new UriBuilder(config.Port == 443 ? "https" : "http", config.Address, config.Port).Uri.GetLeftPart(UriPartial.Authority);

    public static ServerClient For(DeviceDraft config, string password)
    {
        var key = (BaseUrl(config), config.Username, password);
        lock (Clients) return Clients.TryGetValue(key, out var client) ? client : Clients[key] = new ServerClient(key.Item1, config.Username, password);
    }

    public async Task<List<Channel>> CamerasAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync("/api/app/cameras", Limit, ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var cameras = document.RootElement.EnumerateArray().Select(c => new Channel(c.GetProperty("numero").GetUInt16(), c.GetProperty("nome").GetString() ?? "Câmera")).ToList();
            return cameras.Count > 0 ? cameras : throw new ProtocolException(ProtocolErrorKind.Rejected, "O servidor respondeu, mas não há câmera liberada para este usuário.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { throw NotAServer(ex); }
    }

    /// <summary>Abre o vídeo ao vivo (MP4 em pedaços). Quem chama descarta a resposta.</summary>
    public Task<HttpResponseMessage> OpenVideoAsync(ushort camera, bool hd, CancellationToken ct = default) =>
        SendAsync($"/api/app/video?camera={camera}&hd={(hd ? "true" : "false")}", TimeSpan.FromSeconds(30), ct);

    private async Task<HttpResponseMessage> SendAsync(string path, TimeSpan limit, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, _base + path);
            request.Headers.Add("Cookie", $"{CookieName}={token}");
            var response = await RawAsync(request, limit, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                // O servidor reiniciou ou o acesso venceu: entra de novo uma única vez.
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    Interlocked.CompareExchange(ref _token, null, token);
                    if (attempt == 0) continue;
                    throw Refused();
                }
                throw await FailureAsync(response, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _token) is { } ready) return ready;
        await _login.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _token) is { } other) return other;
            if (Environment.TickCount64 < _refusedUntil) throw Refused();
            using var request = new HttpRequestMessage(HttpMethod.Post, _base + "/api/entrar") { Content = JsonContent.Create(new { usuario = _user, senha = _password }) };
            request.Headers.Add("Origin", _base);
            using var response = await RawAsync(request, Limit, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized) { _refusedUntil = Environment.TickCount64 + (long)RefusalMemory.TotalMilliseconds; throw Refused(); }
            // O bloqueio temporário do login (429) também é recusa de autenticação: insistir só aumenta a espera.
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _refusedUntil = Environment.TickCount64 + (long)RateLimitMemory.TotalMilliseconds;
                throw new ProtocolException(ProtocolErrorKind.Authentication, "Autenticação recusada pelo servidor DvrNext. Muitas tentativas; aguarde um minuto e confira o usuário e a senha.");
            }
            if (!response.IsSuccessStatusCode) throw await FailureAsync(response, ct).ConfigureAwait(false);
            var cookie = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(v => v.StartsWith(CookieName + "=", StringComparison.Ordinal)) : null;
            var token = cookie?.Split(';')[0][(CookieName.Length + 1)..];
            if (string.IsNullOrEmpty(token)) throw NotAServer(null);
            Volatile.Write(ref _token, token);
            return token;
        }
        finally { _login.Release(); }
    }

    private static async Task<HttpResponseMessage> RawAsync(HttpRequestMessage request, TimeSpan limit, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limit);
        try { return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ProtocolException(ProtocolErrorKind.Timeout, "O servidor DvrNext demorou para responder."); }
        catch (HttpRequestException ex) { throw new ProtocolException(ProtocolErrorKind.Communication, "Não foi possível falar com o servidor DvrNext. Confira o endereço, a porta e se ele está ligado.", -1, ex); }
    }

    private static async Task<ProtocolException> FailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? text = null;
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            text = document.RootElement.GetProperty("erro").GetString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or HttpRequestException or IOException) { }
        return text is null ? NotAServer(null) : new ProtocolException(ProtocolErrorKind.Rejected, text, (int)response.StatusCode);
    }

    // O começo desta frase é reconhecido pelo ao vivo, que para de insistir até alguém corrigir a senha.
    private static ProtocolException Refused() => new(ProtocolErrorKind.Authentication, "Autenticação recusada pelo servidor DvrNext. Confira o usuário e a senha.");
    private static ProtocolException NotAServer(Exception? inner) => new(ProtocolErrorKind.Protocol, "Este endereço não respondeu como um DvrNext Server 0.40 ou mais novo.", -1, inner);
}
