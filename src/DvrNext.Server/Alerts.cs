using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text.Json;
using DvrNext.Core;

namespace DvrNext.Server;

/// <summary>Configuração dos avisos. As duas senhas ficam cifradas com a chave local do servidor.</summary>
public sealed class AlertSettings
{
    public int DelayMinutes { get; set; } = 3;
    public bool Telegram { get; set; }
    public string TelegramToken { get; set; } = "";
    public string TelegramChat { get; set; } = "";
    public bool Email { get; set; }
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public string SmtpUser { get; set; } = "";
    public string SmtpPassword { get; set; } = "";
    public string EmailFrom { get; set; } = "";
    public string EmailTo { get; set; } = "";

    public AlertSettings Clone() => (AlertSettings)MemberwiseClone();
}

/// <summary>Estado de um item vigiado. Bad nulo = sem como saber agora (por exemplo, a câmera de um DVR fora do ar).</summary>
public sealed record AlertCondition(bool? Bad, string Problem, string Recovered);

/// <summary>
/// Decide quando avisar: só depois que o problema dura o tempo escolhido, uma vez por problema, e de novo quando ele
/// fica resolvido pelo mesmo tempo. Assim uma conexão que vai e volta não enche o celular de mensagens.
/// </summary>
public sealed class AlertTracker
{
    private sealed class Entry { public bool Alerted; public DateTime? ChangingSince; }
    private readonly Dictionary<string, Entry> _entries = [];

    public List<string> Step(DateTime now, IReadOnlyDictionary<string, AlertCondition> conditions, TimeSpan delay)
    {
        // Sumiu da lista: o DVR foi excluído ou a câmera não precisa mais gravar. Não é uma recuperação.
        foreach (var gone in _entries.Keys.Where(k => !conditions.ContainsKey(k)).ToList()) _entries.Remove(gone);
        var messages = new List<string>();
        foreach (var (key, condition) in conditions)
        {
            if (!_entries.TryGetValue(key, out var entry)) _entries[key] = entry = new Entry();
            if (condition.Bad is not { } bad || bad == entry.Alerted) { entry.ChangingSince = null; continue; }
            if (entry.ChangingSince is not { } since || since > now) entry.ChangingSince = since = now;
            if (now - since < delay) continue;
            entry.Alerted = bad; entry.ChangingSince = null;
            messages.Add(bad ? condition.Problem : condition.Recovered);
        }
        return messages;
    }
}

public sealed record AlertRecord(DateTime Time, string Text) { public string Result { get; set; } = "Aguardando envio"; }

/// <summary>Vigia DVRs, gravações e disco, e envia os avisos por Telegram e e-mail.</summary>
public sealed class AlertService : IAsyncDisposable
{
    private const string HeartbeatKey = "server_heartbeat";
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10), DvrCheck = TimeSpan.FromSeconds(30), GiveUpAfter = TimeSpan.FromHours(24);
    private readonly ServerState _state;
    private readonly DvrNextStore _store;
    private readonly HttpClient _http;
    private readonly ICredentialProtector _protector;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<AlertRecord> _history = [];
    private readonly AlertTracker _tracker = new();
    private Dictionary<long, bool> _dvrOnline = [];
    private Task? _loop;

    public AlertService(ServerState state, DvrNextStore store, ServerOptions options)
    {
        _state = state; _store = store;
        _protector = DvrNextPaths.CreateDefaultProtector(options.DatabasePath);
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { BaseAddress = new Uri(options.TelegramUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
    }

    public void Start() => _loop ??= Task.WhenAll(Task.Run(WatchAsync), Task.Run(SendAsync), Task.Run(CheckDvrsAsync));
    public bool? IsOnline(long device) => Volatile.Read(ref _dvrOnline).TryGetValue(device, out var online) ? online : null;
    public List<AlertRecord> History { get { lock (_gate) return [.. _history.AsEnumerable().Reverse()]; } }

    public string Protect(string secret) => secret.Length == 0 ? "" : Convert.ToBase64String(_protector.Protect(secret));
    private string Reveal(string stored)
    {
        if (stored.Length == 0) return "";
        try { return _protector.Unprotect(Convert.FromBase64String(stored)); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException) { throw new ServerException("A senha salva não pôde ser lida. Digite de novo."); }
    }

    private async Task WatchAsync()
    {
        try { AnnounceReturn(DateTime.Now); } catch (Exception ex) { AppLog.Error("Falha ao conferir o último desligamento.", ex); }
        var beat = DateTime.MinValue;
        while (true)
        {
            try { await Task.Delay(Tick, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            try
            {
                var now = DateTime.Now;
                if (now - beat >= TimeSpan.FromMinutes(1) || now < beat) { beat = now; _state.KeepCopy(changed: false); _store.SetSetting(HeartbeatKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)); }
                Queue(now, _tracker.Step(DateTime.UtcNow, Conditions(), TimeSpan.FromMinutes(_state.Alerts.DelayMinutes)));
            }
            catch (Exception ex) { AppLog.Error("Falha ao verificar os avisos.", ex); }
        }
    }

    /// <summary>Com o servidor desligado ninguém avisa; então ele conta quando volta.</summary>
    private void AnnounceReturn(DateTime now)
    {
        if (!DateTime.TryParse(_store.GetSetting(HeartbeatKey), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last)) return;
        var off = DateTime.UtcNow - last;
        if (off < TimeSpan.FromMinutes(5)) return;
        var length = off.TotalHours < 1 ? $"{off.TotalMinutes:0} minutos" : off.TotalDays < 2 ? $"{off.TotalHours:0} horas" : $"{off.TotalDays:0} dias";
        Queue(now, [$"O servidor ligou de novo. Ficou desligado por cerca de {length}, desde {last.ToLocalTime():dd/MM HH:mm}."]);
    }

    private Dictionary<string, AlertCondition> Conditions()
    {
        var result = new Dictionary<string, AlertCondition>();
        var recording = _state.Recorder.Snapshot;
        foreach (var device in _state.Devices)
        {
            var name = device.Config.Name;
            var online = IsOnline(device.Id);
            result[$"dvr:{device.Id}"] = new(online is { } known ? !known : null, $"O DVR {name} não responde na rede.", $"O DVR {name} voltou a responder.");
            foreach (var channel in device.Config.Channels)
                if (recording.Find(device.Id, channel.Number) is { Wanted: true } camera)
                    result[$"rec:{device.Id}:{channel.Number}"] = new(online == false || recording.StorageProblem is not null ? null : camera.HasProblem,
                        $"{name} · {channel.Name} não está gravando. {camera.Status.Message}", $"{name} · {channel.Name} voltou a gravar.");
        }
        if (recording.Wanted > 0) result["disco"] = new(recording.StorageProblem is not null, recording.StorageProblem ?? "", "O disco das gravações voltou ao normal.");
        result["data"] = new(recording.ClockProblem is not null, recording.ClockProblem ?? "", "A data do servidor voltou ao normal.");
        return result;
    }

    /// <summary>Só abre e fecha a porta do DVR, sem login: não ocupa sessão nem corre risco de bloquear o usuário.</summary>
    private async Task CheckDvrsAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            var results = await Task.WhenAll(_state.Devices.Select(async device =>
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    var address = await DeviceEndpoints.ResolveAsync(device.Config, timeout.Token).ConfigureAwait(false);
                    using var client = new TcpClient(address.AddressFamily);
                    await client.ConnectAsync(address, device.Config.Port, timeout.Token).ConfigureAwait(false);
                    return (device.Id, Online: true);
                }
                catch (Exception) { return (device.Id, Online: false); }
            })).ConfigureAwait(false);
            if (_cts.IsCancellationRequested) return;
            Volatile.Write(ref _dvrOnline, results.ToDictionary(r => r.Id, r => r.Online));
            try { await Task.Delay(DvrCheck, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Aviso avulso, fora da vigilância.</summary>
    public void Announce(string message) => Queue(DateTime.Now, [message]);

    private void Queue(DateTime now, List<string> messages)
    {
        if (messages.Count == 0) return;
        lock (_gate)
        {
            foreach (var message in messages)
            {
                AppLog.Warn("Aviso: " + message);
                _history.Add(new AlertRecord(now, message));
            }
            if (_history.Count > 100) _history.RemoveRange(0, _history.Count - 100);
        }
    }

    /// <summary>Junta o que está na fila numa mensagem. Sem internet, guarda e tenta de novo por até 24 horas.</summary>
    private async Task SendAsync()
    {
        var failures = 0;
        var telegramDone = new HashSet<AlertRecord>(ReferenceEqualityComparer.Instance);
        var emailDone = new HashSet<AlertRecord>(ReferenceEqualityComparer.Instance);
        while (true)
        {
            var wait = failures == 0 ? 5 : Math.Min(30 * (1 << Math.Min(failures - 1, 5)), 900);
            try { await Task.Delay(TimeSpan.FromSeconds(wait), _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            List<AlertRecord> pending;
            lock (_gate) pending = [.. _history.Where(a => a.Result.StartsWith("Aguardando", StringComparison.Ordinal)).Take(20)];
            if (pending.Count == 0) { failures = 0; continue; }
            var settings = _state.Alerts;
            if (!settings.Telegram && !settings.Email) { Mark(pending, "Não enviado: avisos desligados"); continue; }
            string? error = null;
            // Um canal com erro não segura o outro, nem repete a mensagem no que já recebeu.
            async Task Channel(bool enabled, HashSet<AlertRecord> done, Func<string, Task> send)
            {
                var missing = pending.Where(p => !done.Contains(p)).ToList();
                if (!enabled || missing.Count == 0) return;
                try { await send(string.Join("\n", missing.Select(m => $"{m.Time:dd/MM HH:mm} · {m.Text}"))).ConfigureAwait(false); done.UnionWith(missing); }
                catch (ServerException ex) { error = error is null ? ex.Message : $"{error} {ex.Message}"; }
            }
            try
            {
                await Channel(settings.Telegram, telegramDone, text => SendTelegramAsync(settings, text, _cts.Token)).ConfigureAwait(false);
                await Channel(settings.Email, emailDone, text => SendEmailAsync(settings, text, _cts.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
            catch (Exception ex) { AppLog.Error("Falha ao enviar avisos.", ex); error = "Falha no envio."; }
            if (error is null) { failures = 0; Mark(pending, "Enviado"); }
            else
            {
                failures++;
                AppLog.Warn("Avisos não enviados: " + error);
                Mark([.. pending.Where(p => DateTime.Now - p.Time > GiveUpAfter)], "Não enviado: " + error);
                Mark([.. pending.Where(p => DateTime.Now - p.Time <= GiveUpAfter)], "Aguardando nova tentativa. " + error);
            }
            lock (_gate) { telegramDone.IntersectWith(_history); emailDone.IntersectWith(_history); }
        }
    }

    private void Mark(List<AlertRecord> records, string result) { lock (_gate) foreach (var record in records) record.Result = result; }

    public async Task TestAsync(AlertSettings settings, CancellationToken ct)
    {
        if (!settings.Telegram && !settings.Email) throw new ServerException("Ligue o Telegram ou o e-mail antes de testar.");
        const string text = "Teste do DvrNext: os avisos estão funcionando.";
        if (settings.Telegram) await SendTelegramAsync(settings, text, ct).ConfigureAwait(false);
        if (settings.Email) await SendEmailAsync(settings, text, ct).ConfigureAwait(false);
    }

    private async Task<JsonElement> TelegramAsync(AlertSettings settings, string method, object body, CancellationToken ct)
    {
        var token = Reveal(settings.TelegramToken);
        if (token.Length == 0) throw new ServerException("Informe a chave do robô do Telegram.");
        try
        {
            // Endereço completo: como caminho relativo, os dois-pontos da chave fariam "bot123" parecer um protocolo.
            using var response = await _http.PostAsJsonAsync(new Uri($"{_http.BaseAddress}bot{token}/{method}"), body, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            throw new ServerException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.NotFound => "O Telegram recusou a chave do robô.",
                HttpStatusCode.BadRequest or HttpStatusCode.Forbidden => "O Telegram não encontrou a conversa. Mande uma mensagem ao robô e procure de novo.",
                HttpStatusCode.TooManyRequests => "O Telegram pediu para esperar antes de enviar mais.",
                _ => $"O Telegram respondeu com erro {(int)response.StatusCode}.",
            });
        }
        // O endereço contém a chave do robô: a exceção original nunca vai para o registro nem para a página.
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { throw new ServerException("Não foi possível falar com o Telegram. Confira a internet do servidor."); }
    }

    private async Task SendTelegramAsync(AlertSettings settings, string text, CancellationToken ct)
    {
        if (settings.TelegramChat.Length == 0) throw new ServerException("Falta escolher a conversa do Telegram.");
        await TelegramAsync(settings, "sendMessage", new { chat_id = settings.TelegramChat, text = text.Length > 4000 ? text[..4000] + "…" : text }, ct).ConfigureAwait(false);
    }

    /// <summary>Conversas que mandaram mensagem ao robô, para a pessoa não ter que descobrir o número.</summary>
    public async Task<List<(string Id, string Name)>> FindChatsAsync(AlertSettings settings, CancellationToken ct)
    {
        var answer = await TelegramAsync(settings, "getUpdates", new { timeout = 0 }, ct).ConfigureAwait(false);
        var chats = new Dictionary<string, string>();
        if (answer.TryGetProperty("result", out var updates) && updates.ValueKind == JsonValueKind.Array)
            foreach (var update in updates.EnumerateArray())
            {
                if (!(update.TryGetProperty("message", out var message) || update.TryGetProperty("my_chat_member", out message)) || !message.TryGetProperty("chat", out var chat) || !chat.TryGetProperty("id", out var id)) continue;
                string Text(string name) => chat.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
                chats[id.GetRawText()] = Text("title") is { Length: > 0 } title ? title : $"{Text("first_name")} {Text("last_name")}".Trim() is { Length: > 0 } person ? person : id.GetRawText();
            }
        return [.. chats.Select(c => (c.Key, c.Value))];
    }

    private async Task SendEmailAsync(AlertSettings settings, string text, CancellationToken ct)
    {
        try
        {
            using var message = new MailMessage { From = new MailAddress(settings.EmailFrom, "DvrNext"), Subject = "Aviso do DvrNext", Body = text, SubjectEncoding = System.Text.Encoding.UTF8, BodyEncoding = System.Text.Encoding.UTF8 };
            message.To.Add(settings.EmailTo);
            // Só envia com TLS. A porta 465 usa outro tipo de conexão, que este cliente não tem.
            using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort) { EnableSsl = true };
            if (settings.SmtpUser.Length > 0) client.Credentials = new NetworkCredential(settings.SmtpUser, Reveal(settings.SmtpPassword));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await client.SendMailAsync(message, timeout.Token).ConfigureAwait(false);
        }
        catch (SmtpException ex)
        {
            throw new ServerException(ex.StatusCode is SmtpStatusCode.MustIssueStartTlsFirst or SmtpStatusCode.ClientNotPermitted || ex.Message.Contains("5.7", StringComparison.Ordinal)
                ? "O servidor de e-mail recusou o usuário ou a senha." : "Não foi possível enviar o e-mail. Confira servidor, porta, usuário e senha.");
        }
        catch (FormatException) { throw new ServerException("Endereço de e-mail inválido."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ServerException("O servidor de e-mail não respondeu."); }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _http.Dispose(); (_protector as IDisposable)?.Dispose();
    }
}
