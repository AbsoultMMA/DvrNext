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
    /// <summary>Tempo máximo para cabeçalhos e corpo das respostas curtas. Interno para os testes reduzirem.</summary>
    internal static TimeSpan DefaultLimit { get; set; } = TimeSpan.FromSeconds(10);
    private const int MaxClients = 64;
    // Sem redirecionamento: a senha só vai ao endereço que a pessoa digitou.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(8), PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly Dictionary<(string, string, string), ServerClient> Clients = [];
    private static readonly Queue<(string, string, string)> ClientOrder = [];

    private readonly string _base, _user, _password;
    private readonly SemaphoreSlim _login = new(1, 1);
    private string? _token;
    private long _refusedUntil;

    private ServerClient(string address, string user, string password) { _base = address; _user = user; _password = password; }

    public static string BaseUrl(DeviceDraft config) => new UriBuilder(config.Port == 443 ? "https" : "http", config.Address, config.Port).Uri.GetLeftPart(UriPartial.Authority);

    public static ServerClient For(DeviceDraft config, string password)
    {
        var key = (BaseUrl(config), config.Username, password);
        lock (Clients)
        {
            if (Clients.TryGetValue(key, out var client)) return client;
            if (Clients.Count >= MaxClients)
            {
                // O cache é limitado: senhas erradas testadas não ficam guardadas para sempre na memória.
                while (ClientOrder.TryDequeue(out var oldest))
                    if (Clients.Remove(oldest) && Clients.Count < MaxClients) break;
                if (Clients.Count >= MaxClients) { Clients.Clear(); ClientOrder.Clear(); }
            }
            client = new ServerClient(key.Item1, config.Username, password);
            Clients[key] = client;
            ClientOrder.Enqueue(key);
            return client;
        }
    }

    internal static int CachedClients { get { lock (Clients) return Clients.Count; } }

    public async Task<List<Channel>> CamerasAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/app/cameras", DefaultLimit, ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(await ReadTextAsync(response, DefaultLimit, ct).ConfigureAwait(false));
            var cameras = document.RootElement.EnumerateArray()
                .Select(c => { var number = c.GetProperty("numero").GetUInt16(); return new Channel(number, ChannelNames.Clean(c.GetProperty("nome").GetString(), number)); })
                .ToList();
            return cameras.Count > 0 ? cameras : throw new ProtocolException(ProtocolErrorKind.Rejected, "O servidor respondeu, mas não há câmera liberada para este usuário.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { throw NotAServer(ex); }
    }

    /// <summary>Abre o vídeo ao vivo (MP4 em pedaços). Quem chama descarta a resposta.</summary>
    public Task<HttpResponseMessage> OpenVideoAsync(ushort camera, bool hd, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"/api/app/video?camera={camera}&hd={(hd ? "true" : "false")}", TimeSpan.FromSeconds(30), ct);

    private const string MomentFormat = "yyyy-MM-ddTHH:mm:ss";
    private static string Text(DateTime time) => time.ToString(MomentFormat, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Arquivos gravados pelo servidor nesse dia, com início e fim no relógio dele.</summary>
    public async Task<List<(DateTime Start, DateTime End)>> RecordingsAsync(ushort camera, DateOnly day, CancellationToken ct = default)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"/api/app/gravacoes?camera={camera}&dia={day:yyyy-MM-dd}", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return await SpansAsync(response, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentNullException or ProtocolException { Kind: ProtocolErrorKind.Protocol })
        {
            throw new ProtocolException(ProtocolErrorKind.Protocol, $"Para ver as gravações aqui, o servidor precisa ser 0.54 ou mais novo. Enquanto isso, abra {_base}/admin no navegador.", -1, ex);
        }
    }

    /// <summary>Horários com movimento nesse dia. É só um complemento: um servidor mais antigo, que não os tem, devolve uma lista vazia.</summary>
    public async Task<List<(DateTime Start, DateTime End)>> MovementAsync(ushort camera, DateOnly day, CancellationToken ct = default)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"/api/app/movimento?camera={camera}&dia={day:yyyy-MM-dd}", DefaultLimit, ct).ConfigureAwait(false);
            return await SpansAsync(response, DefaultLimit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentNullException or ProtocolException or IOException or HttpRequestException) { return []; }
    }

    private static async Task<List<(DateTime Start, DateTime End)>> SpansAsync(HttpResponseMessage response, TimeSpan limit, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await ReadTextAsync(response, limit, ct).ConfigureAwait(false));
        DateTime Moment(JsonElement item, string name) => DateTime.ParseExact(item.GetProperty(name).GetString()!, MomentFormat, System.Globalization.CultureInfo.InvariantCulture);
        return [.. document.RootElement.EnumerateArray().Select(i => (Moment(i, "inicio"), Moment(i, "fim")))];
    }

    /// <summary>Abre um arquivo gravado, inteiro ou só um pedaço (range no formato do HTTP). Quem chama descarta a resposta.</summary>
    public Task<HttpResponseMessage> OpenRecordingAsync(ushort camera, DateTime start, string? range, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, $"/api/app/gravacao?camera={camera}&inicio={Text(start)}", TimeSpan.FromSeconds(30), ct, range);

    /// <summary>Pede ao servidor um trecho num arquivo só. Ele responde depois de montar o vídeo inteiro.</summary>
    public Task<HttpResponseMessage> OpenClipAsync(ushort camera, DateTime from, DateTime to, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/app/corte", TimeSpan.FromMinutes(10), ct, body: new { camera, inicio = Text(from), fim = Text(to) });

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, TimeSpan limit, CancellationToken ct, string? range = null, object? body = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, _base + path);
            request.Headers.Add("Cookie", $"{CookieName}={token}");
            if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
            if (body is not null) { request.Content = JsonContent.Create(body); request.Headers.Add("Origin", _base); }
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
                throw await FailureAsync(response, limit, ct).ConfigureAwait(false);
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
            using var response = await RawAsync(request, DefaultLimit, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized) { _refusedUntil = Environment.TickCount64 + (long)RefusalMemory.TotalMilliseconds; throw Refused(); }
            // O bloqueio temporário do login (429) também é recusa de autenticação: insistir só aumenta a espera.
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _refusedUntil = Environment.TickCount64 + (long)RateLimitMemory.TotalMilliseconds;
                throw new ProtocolException(ProtocolErrorKind.Authentication, "Autenticação recusada pelo servidor DvrNext. Muitas tentativas; aguarde um minuto e confira o usuário e a senha.");
            }
            if (!response.IsSuccessStatusCode) throw await FailureAsync(response, DefaultLimit, ct).ConfigureAwait(false);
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

    /// <summary>Lê o corpo com o mesmo prazo dos cabeçalhos: um servidor que trava no meio da resposta não prende quem chamou.</summary>
    private static async Task<string> ReadTextAsync(HttpResponseMessage response, TimeSpan limit, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limit);
        try { return await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ProtocolException(ProtocolErrorKind.Timeout, "O servidor DvrNext demorou para responder."); }
        catch (HttpRequestException ex) { throw new ProtocolException(ProtocolErrorKind.Communication, "Não foi possível falar com o servidor DvrNext. Confira o endereço, a porta e se ele está ligado.", -1, ex); }
        catch (IOException ex) { throw new ProtocolException(ProtocolErrorKind.Communication, "Não foi possível falar com o servidor DvrNext. Confira o endereço, a porta e se ele está ligado.", -1, ex); }
    }

    private static async Task<ProtocolException> FailureAsync(HttpResponseMessage response, TimeSpan limit, CancellationToken ct)
    {
        string? text = null;
        try
        {
            using var document = JsonDocument.Parse(await ReadTextAsync(response, limit, ct).ConfigureAwait(false));
            text = document.RootElement.GetProperty("erro").GetString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or HttpRequestException or IOException or ProtocolException) { }
        return text is null ? NotAServer(null) : new ProtocolException(ProtocolErrorKind.Rejected, text, (int)response.StatusCode);
    }

    // O começo desta frase é reconhecido pelo ao vivo, que para de insistir até alguém corrigir a senha.
    private ProtocolException Refused()
    {
        lock (Clients) Clients.Remove((_base, _user, _password));
        return new ProtocolException(ProtocolErrorKind.Authentication, "Autenticação recusada pelo servidor DvrNext. Confira o usuário e a senha.");
    }
    private static ProtocolException NotAServer(Exception? inner) => new(ProtocolErrorKind.Protocol, "Este endereço não respondeu como um DvrNext Server 0.40 ou mais novo.", -1, inner);
}
