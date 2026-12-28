using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text.Json;
using DvrNext.Core;
using DvrNext.Media.Live;
using DvrNext.Media.Recording;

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

    /// <summary>Avisar na hora quando algo se mexer nas câmeras escolhidas.</summary>
    public bool Motion { get; set; }
    public bool MotionPhoto { get; set; } = true;
    public List<ViewCamera> MotionCameras { get; set; } = [];
    /// <summary>Minutos do dia. Início igual ao fim vale o dia inteiro.</summary>
    public int MotionStart { get; set; }
    public int MotionEnd { get; set; }
    /// <summary>Minutos sem novo aviso da mesma câmera.</summary>
    public int MotionPause { get; set; } = 5;
    /// <summary>Marcar movimento na linha do tempo também fora do horário dos avisos.</summary>
    public bool MotionAllDay { get; set; }
    /// <summary>Como o celular abre este servidor, para o aviso levar à gravação. Nulo = nunca escolhido; vazio = sem endereço no aviso.</summary>
    public string? PublicUrl { get; set; }
    /// <summary>0 = só movimentos grandes; 1 = normal; 2 = também os pequenos.</summary>
    public int MotionSensitivity { get; set; } = 1;

    public AlertSettings Clone() { var copy = (AlertSettings)MemberwiseClone(); copy.MotionCameras = [.. MotionCameras ?? []]; return copy; }

    public bool WatchesMotionAt(DateTime now)
    {
        if (!Motion || !(Telegram || Email)) return false;
        var minute = now.Hour * 60 + now.Minute;
        return MotionStart == MotionEnd || (MotionStart < MotionEnd ? minute >= MotionStart && minute < MotionEnd : minute >= MotionStart || minute < MotionEnd);
    }

    /// <summary>A análise roda para avisar ou só para marcar a linha do tempo.</summary>
    public bool LooksForMotionAt(DateTime now) => Motion && (MotionAllDay || WatchesMotionAt(now));

    /// <summary>Quantos dos 144 blocos da imagem precisam mudar.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int MotionBlocks => MotionSensitivity switch { 0 => 9, 2 => 3, _ => 5 };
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

public sealed record AlertRecord(DateTime Time, string Text)
{
    public string Result { get; set; } = "Aguardando envio";
    /// <summary>JPEG enviado junto; sai da memória depois do envio e nunca vai para o disco.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public byte[]? Photo { get; set; }
    public bool WithPhoto { get; init; }
    public bool Motion { get; init; }
    /// <summary>Câmera do movimento, para abrir a gravação.</summary>
    public ViewCamera? Camera { get; init; }
    /// <summary>Endereço da gravação, que só vai na mensagem.</summary>
    public string? Link { get; init; }
    /// <summary>Onde já chegou: uma nova tentativa não repete a mensagem ali.</summary>
    public bool SentTelegram { get; set; }
    public bool SentEmail { get; set; }
}

/// <summary>Vigia DVRs, gravações e disco, e envia os avisos por Telegram e e-mail.</summary>
public sealed class AlertService : IAsyncDisposable
{
    private const string HeartbeatKey = "server_heartbeat", HistoryKey = "server_alerts";
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(10), DvrCheck = TimeSpan.FromSeconds(30), GiveUpAfter = TimeSpan.FromHours(24), SendPoll = TimeSpan.FromSeconds(5);
    private readonly ServerState _state;
    private readonly DvrNextStore _store;
    private readonly HttpClient _http;
    private readonly ICredentialProtector _protector;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new(), _saving = new();
    private readonly SemaphoreSlim _sendTurn = new(1, 1);
    private Func<AlertSettings, string, List<byte[]>, CancellationToken, Task> _telegram = null!, _email = null!;
    private int _telegramFailures, _emailFailures;
    private DateTime _telegramRetry = DateTime.MinValue, _emailRetry = DateTime.MinValue;
    private string? _telegramError, _emailError;
    private readonly List<AlertRecord> _history = [];
    private readonly AlertTracker _tracker = new();
    private readonly MotionWatch _motion;
    private readonly Dictionary<ViewCamera, long> _lastMotion = [];
    private Dictionary<long, bool> _dvrOnline = [];
    private Task? _loop;

    public AlertService(ServerState state, DvrNextStore store, ServerOptions options, Func<string> ffmpeg)
    {
        _motion = new MotionWatch(state.Hub, ffmpeg, OnMotion);
        _state = state; _store = store;
        _protector = DvrNextPaths.CreateDefaultProtector(options.DatabasePath);
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { BaseAddress = new Uri(options.TelegramUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
        _telegram = (settings, text, photos, ct) => SendTelegramAsync(settings, text, photos.FirstOrDefault(), ct);
        _email = (settings, text, photos, ct) => SendEmailAsync(settings, text, photos, ct);
        Load();
    }

    /// <summary>O que ainda não foi enviado quando o servidor desligou continua na fila.</summary>
    private void Load()
    {
        try
        {
            foreach (var record in JsonSerializer.Deserialize<List<AlertRecord?>>(_store.GetSetting(HistoryKey) ?? "[]") ?? [])
                if (record is { Text: not null, Result: not null })
                    _history.Add(IsPending(record) && record.WithPhoto ? record with { WithPhoto = false, Text = record.Text + " A foto se perdeu quando o servidor reiniciou." } : record);
        }
        catch (JsonException ex) { AppLog.Warn("O histórico de avisos não pôde ser lido e recomeça vazio.", ex); }
    }

    private void Save()
    {
        lock (_saving)
        {
            string text; lock (_gate) text = JsonSerializer.Serialize(_history);
            try { _store.SetSetting(HistoryKey, text); }
            catch (Exception ex) { AppLog.Warn("Não foi possível guardar o histórico de avisos.", ex); }
        }
    }

    public void Start() { _loop ??= Task.WhenAll(Task.Run(WatchAsync), Task.Run(SendAsync), Task.Run(CheckDvrsAsync)); UpdateMotion(); }
    /// <summary>Câmeras com vigia de movimento agora.</summary>
    public IReadOnlyCollection<LiveKey> Watched => _motion.Keys;
    public bool? IsOnline(long device) => Volatile.Read(ref _dvrOnline).TryGetValue(device, out var online) ? online : null;
    public List<AlertRecord> History { get { lock (_gate) return [.. _history.AsEnumerable().Reverse()]; } }

    public string Protect(string secret) => secret.Length == 0 ? "" : Convert.ToBase64String(_protector.Protect(secret));
    private string Reveal(string stored)
    {
        if (stored.Length == 0) return "";
        try { return _protector.Unprotect(Convert.FromBase64String(stored)); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException) { throw new ServerException("A senha salva não pôde ser lida. Digite de novo."); }
    }

    /// <summary>Para a cópia do servidor: uma senha que já não abre sai vazia, em vez de impedir a cópia.</summary>
    internal string RevealOrEmpty(string stored) { try { return Reveal(stored); } catch (ServerException) { return ""; } }

    // ---- Movimento ----

    /// <summary>Liga e desliga as vigias conforme a configuração, o horário e o cadastro. A análise usa sempre a imagem normal, mais leve.</summary>
    public void UpdateMotion()
    {
        var settings = _state.Alerts;
        _motion.Set(settings.LooksForMotionAt(DateTime.Now) ? [.. (settings.MotionCameras ?? []).Where(c => c is not null && _state.HasCamera(c.Device, c.Channel)).Select(c => new LiveKey(c.Device, c.Channel, false)).Distinct()] : [], settings.MotionBlocks);
    }

    /// <summary>Chamado a cada quadro com movimento; quase sempre a câmera já avisou há pouco e não há nada a fazer.</summary>
    private void OnMotion(LiveKey key)
    {
        var camera = new ViewCamera(key.Device, key.Channel); var settings = _state.Alerts; var now = Environment.TickCount64; var time = DateTime.Now;
        _state.Motion.Add(camera, time);
        if (!settings.WatchesMotionAt(time) || !settings.Telegram && !settings.Email) return;
        lock (_gate)
        {
            if (_lastMotion.TryGetValue(camera, out var last) && now - last < settings.MotionPause * 60_000L) return;
            _lastMotion[camera] = now;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var photo = settings.MotionPhoto ? await TakePhotoAsync(camera, _cts.Token).ConfigureAwait(false) : null;
                Queue([new AlertRecord(time, $"Movimento em {CameraTitle(camera)}." + (settings.MotionPhoto && photo is null ? " A foto não ficou pronta." : ""))
                    { Motion = true, Photo = photo, WithPhoto = photo is not null, Camera = camera, Link = LinkTo(settings, camera, time) }]);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Error("Falha ao preparar o aviso de movimento.", ex); }
        });
    }

    /// <summary>Parte final do endereço que abre a gravação na página. Sem dois-pontos, que alguns programas não aceitam num link.</summary>
    public static string Anchor(ViewCamera camera, DateTime time) => $"#ver={camera.Device}-{camera.Channel}-{time.ToString("yyyy-MM-dd'T'HH-mm-ss", CultureInfo.InvariantCulture)}";

    private string? LinkTo(AlertSettings settings, ViewCamera camera, DateTime time) =>
        settings.PublicUrl is { Length: > 0 } address && _state.Recorder.Snapshot.Find(camera.Device, camera.Channel)?.Status.State == RecorderState.Recording ? $"{address}/admin{Anchor(camera, time)}" : null;

    private string CameraTitle(ViewCamera camera) => $"{_state.Devices.FirstOrDefault(d => d.Id == camera.Device)?.Config.Name ?? "DVR"} · {_state.CameraName(camera.Device, camera.Channel)}";

    /// <summary>Foto de agora. Se a câmera já grava em HD, usa essa imagem, sem abrir outra conexão no DVR.</summary>
    private async Task<byte[]?> TakePhotoAsync(ViewCamera camera, CancellationToken ct)
    {
        var hd = _state.Recorder.Snapshot.Find(camera.Device, camera.Channel)?.Status.State == RecorderState.Recording
            && _state.Recording.Cameras.Any(c => c.Device == camera.Device && c.Channel == camera.Channel && c.Hd);
        using var viewer = _state.Images.Subscribe(new LiveKey(camera.Device, camera.Channel, hd));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        byte[]? photo = null;
        try
        {
            await foreach (var image in viewer.Reader.ReadAllAsync(limit.Token).ConfigureAwait(false))
            {
                if (image.Jpeg is null) continue;
                // As primeiras fotos podem ser de um ou dois segundos atrás; espera um instante pela mais nova.
                if (photo is null) limit.CancelAfter(TimeSpan.FromSeconds(1));
                photo = image.Jpeg;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return photo;
    }

    private async Task WatchAsync()
    {
        try { AnnounceReturn(DateTime.Now); } catch (Exception ex) { AppLog.Error("Falha ao conferir o último desligamento.", ex); }
        var beat = DateTime.MinValue; var cleaned = DateTime.MinValue;
        while (true)
        {
            try { await Task.Delay(Tick, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            try
            {
                var now = DateTime.Now;
                if (now - beat >= TimeSpan.FromMinutes(1) || now < beat) { beat = now; _state.KeepCopy(changed: false); _store.SetSetting(HeartbeatKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)); }
                _state.Motion.Close(now);
                if ((now - cleaned).Duration() >= TimeSpan.FromHours(6)) { cleaned = now; _state.Motion.Clean(now, c => _state.RecordingDays(c.Device, c.Channel)); }
                UpdateMotion();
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

    /// <summary>Aviso prévio quando o espaço livre chega a 5 GB do mínimo, antes de a gravação parar.</summary>
    internal static AlertCondition? DiskSpaceCondition(long? freeBytes, string? storageProblem, int minFreeGb)
    {
        if (storageProblem is not null || freeBytes is not { } free) return null;
        const long Gb = 1024L * 1024 * 1024;
        var low = free < (minFreeGb + 5L) * Gb;
        return new AlertCondition(low,
            $"O disco das gravações está ficando sem espaço: {free / (double)Gb:0.0} GB livres (mínimo de {minFreeGb} GB para a gravação).",
            "O espaço do disco das gravações voltou ao normal.");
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
        if (recording.Wanted > 0 && DiskSpaceCondition(recording.FreeBytes, recording.StorageProblem, _state.Recording.MinFreeGb) is { } diskSpace)
            result["disco-pouco"] = diskSpace;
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

    private void Queue(DateTime now, List<string> messages) => Queue([.. messages.Select(m => new AlertRecord(now, m))]);

    private void Queue(List<AlertRecord> records)
    {
        if (records.Count == 0) return;
        lock (_gate)
        {
            foreach (var record in records) { AppLog.Warn("Aviso: " + record.Text); _history.Add(record); }
            // Sem internet, muitos avisos de movimento não podem empurrar para fora um DVR caído que ainda não foi avisado.
            while (_history.Count > 100) _history.Remove(_history.FirstOrDefault(a => !IsPending(a)) ?? _history.FirstOrDefault(a => a.Motion) ?? _history[0]);
        }
        Save();
    }

    private static bool IsPending(AlertRecord record) => record.Result.StartsWith("Aguardando", StringComparison.Ordinal);

    /// <summary>Junta o que está na fila numa mensagem. Sem internet, guarda e tenta de novo por até 24 horas.</summary>
    private async Task SendAsync()
    {
        while (true)
        {
            try { await Task.Delay(SendPoll, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            try { await SendPendingAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
            catch (Exception ex) { AppLog.Error("Falha ao enviar avisos.", ex); }
        }
    }

    /// <summary>Troca os envios reais por funções falsas nos testes.</summary>
    internal void UseSendersForTests(Func<AlertSettings, string, List<byte[]>, CancellationToken, Task>? telegram = null, Func<AlertSettings, string, List<byte[]>, CancellationToken, Task>? email = null)
    {
        if (telegram is not null) _telegram = telegram;
        if (email is not null) _email = email;
    }

    /// <summary>Uma rodada de envio; devolve se algum canal tentou e falhou.</summary>
    internal async Task<bool> SendPendingAsync()
    {
        await _sendTurn.WaitAsync(_cts.Token).ConfigureAwait(false);
        try { return await SendPendingCoreAsync().ConfigureAwait(false); }
        finally { _sendTurn.Release(); }
    }

    private void ResetChannels()
    {
        _telegramFailures = _emailFailures = 0;
        _telegramRetry = _emailRetry = DateTime.MinValue;
        _telegramError = _emailError = null;
    }

    private static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(30 * (1 << Math.Min(failures - 1, 5)), 900));

    private static string Line(AlertRecord m) => $"{m.Time:dd/MM HH:mm} · {m.Text}" + (m.Link is null ? "" : $"\nVer a gravação: {m.Link}");
    private static string Join(IEnumerable<AlertRecord> records) => string.Join("\n", records.Select(Line));

    private async Task<bool> SendPendingCoreAsync()
    {
        List<AlertRecord> pending;
        lock (_gate) pending = [.. _history.Where(IsPending)];
        if (pending.Count == 0) { ResetChannels(); return false; }
        var settings = _state.Alerts;
        if (!settings.Telegram && !settings.Email)
        {
            Mark(pending, "Não enviado: avisos desligados"); ResetChannels(); return false;
        }

        var now = DateTime.UtcNow;
        var hadFailure = false;

        // Cada canal escolhe os registros que ainda faltam só nele, com recuo próprio:
        // uma falha persistente em um canal não atrasa o outro nem os avisos novos.
        if (!settings.Telegram)
        {
            _telegramFailures = 0; _telegramError = null; _telegramRetry = DateTime.MinValue;
        }
        else if (now >= _telegramRetry)
        {
            var targets = pending.Where(r => !r.SentTelegram).OrderBy(r => r.Motion).Take(20).ToList();
            if (targets.Count == 0) { _telegramFailures = 0; _telegramError = null; _telegramRetry = DateTime.MinValue; }
            else
            {
                var error = await SendTelegramBatchAsync(settings, targets).ConfigureAwait(false);
                if (error is null) { _telegramFailures = 0; _telegramError = null; _telegramRetry = DateTime.MinValue; }
                else
                {
                    _telegramFailures++; _telegramError = error; _telegramRetry = DateTime.UtcNow + Backoff(_telegramFailures);
                    hadFailure = true; AppLog.Warn("Avisos não enviados pelo Telegram: " + error);
                }
            }
        }

        if (!settings.Email)
        {
            _emailFailures = 0; _emailError = null; _emailRetry = DateTime.MinValue;
        }
        else if (DateTime.UtcNow >= _emailRetry)
        {
            var targets = pending.Where(r => !r.SentEmail).OrderBy(r => r.Motion).Take(20).ToList();
            if (targets.Count == 0) { _emailFailures = 0; _emailError = null; _emailRetry = DateTime.MinValue; }
            else
            {
                var error = await SendEmailBatchAsync(settings, targets).ConfigureAwait(false);
                if (error is null) { _emailFailures = 0; _emailError = null; _emailRetry = DateTime.MinValue; }
                else
                {
                    _emailFailures++; _emailError = error; _emailRetry = DateTime.UtcNow + Backoff(_emailFailures);
                    hadFailure = true; AppLog.Warn("Avisos não enviados por e-mail: " + error);
                }
            }
        }

        // Avisos completos saem da fila; quem ainda falta em algum canal fica só com o que falta.
        var changed = false;
        lock (_gate)
        {
            foreach (var record in pending)
            {
                var needsTelegram = settings.Telegram && !record.SentTelegram;
                var needsEmail = settings.Email && !record.SentEmail;
                if (!needsTelegram && !needsEmail)
                {
                    record.Result = "Enviado"; record.Photo = null; changed = true;
                    continue;
                }
                var errors = new List<string>();
                if (needsTelegram && _telegramError is not null) errors.Add(_telegramError);
                if (needsEmail && _emailError is not null) errors.Add(_emailError);
                var error = errors.Count == 0 ? null : string.Join(" ", errors);
                if (DateTime.Now - record.Time > GiveUpAfter)
                {
                    record.Result = "Não enviado: " + (error ?? "tempo esgotado."); record.Photo = null; changed = true;
                    continue;
                }
                if (error is not null)
                {
                    var next = "Aguardando nova tentativa. " + error;
                    if (record.Result != next) { record.Result = next; changed = true; }
                }
            }
        }
        if (changed) Save();
        return hadFailure;
    }

    private async Task<string?> SendTelegramBatchAsync(AlertSettings settings, List<AlertRecord> targets)
    {
        var noPhoto = targets.Where(r => r.Photo is null).ToList();
        var withPhoto = targets.Where(r => r.Photo is not null).ToList();
        var marked = false;
        try
        {
            if (noPhoto.Count > 0)
            {
                await _telegram(settings, Join(noPhoto), [], _cts.Token).ConfigureAwait(false);
                lock (_gate) noPhoto.ForEach(r => r.SentTelegram = true);
                marked = true;
            }
            // No Telegram a foto leva o texto como legenda.
            foreach (var record in withPhoto)
            {
                await _telegram(settings, Line(record), [record.Photo!], _cts.Token).ConfigureAwait(false);
                lock (_gate) record.SentTelegram = true;
                marked = true;
            }
            return null;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { throw; }
        catch (ServerException ex) { return ex.Message; }
        catch (Exception ex) { AppLog.Error("Falha ao enviar avisos pelo Telegram.", ex); return "Falha no envio."; }
        finally { if (marked) Save(); }
    }

    private async Task<string?> SendEmailBatchAsync(AlertSettings settings, List<AlertRecord> targets)
    {
        try
        {
            // O e-mail junta todas as mensagens e fotos numa só.
            await _email(settings, Join(targets), [.. targets.Select(m => m.Photo).OfType<byte[]>()], _cts.Token).ConfigureAwait(false);
            lock (_gate) foreach (var record in targets) record.SentEmail = true;
            Save();
            return null;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { throw; }
        catch (ServerException ex) { return ex.Message; }
        catch (Exception ex) { AppLog.Error("Falha ao enviar avisos por e-mail.", ex); return "Falha no envio."; }
    }

    private void Mark(List<AlertRecord> records, string result)
    {
        if (records.Count == 0) return;
        lock (_gate) foreach (var record in records) { record.Result = result; if (!IsPending(record)) record.Photo = null; }
        Save();
    }

    public async Task TestAsync(AlertSettings settings, CancellationToken ct)
    {
        if (!settings.Telegram && !settings.Email) throw new ServerException("Ligue o Telegram ou o e-mail antes de testar.");
        var text = "Teste do DvrNext: os avisos estão funcionando."; byte[]? photo = null;
        var camera = settings is { Motion: true, MotionPhoto: true } ? settings.MotionCameras.FirstOrDefault() : null;
        if (camera is not null)
        {
            photo = await TakePhotoAsync(camera, ct).ConfigureAwait(false);
            text += photo is null ? $" Só a foto falhou: {CameraTitle(camera)} não enviou imagem." : $" Foto de {CameraTitle(camera)}.";
        }
        if (settings.Telegram) await SendTelegramAsync(settings, text, photo, ct).ConfigureAwait(false);
        if (settings.Email) await SendEmailAsync(settings, text, photo is null ? [] : [photo], ct).ConfigureAwait(false);
    }

    private async Task<JsonElement> TelegramAsync(AlertSettings settings, string method, HttpContent body, CancellationToken ct)
    {
        var token = Reveal(settings.TelegramToken);
        if (token.Length == 0) throw new ServerException("Informe a chave do robô do Telegram.");
        try
        {
            // Endereço completo: como caminho relativo, os dois-pontos da chave fariam "bot123" parecer um protocolo.
            using var response = await _http.PostAsync(new Uri($"{_http.BaseAddress}bot{token}/{method}"), body, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            if (method == "sendPhoto" && response.StatusCode == HttpStatusCode.BadRequest) throw new ServerException("O Telegram não aceitou a foto.", PhotoRefused);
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

    private const int PhotoRefused = 422;

    private async Task SendTelegramAsync(AlertSettings settings, string text, byte[]? photo, CancellationToken ct)
    {
        if (settings.TelegramChat.Length == 0) throw new ServerException("Falta escolher a conversa do Telegram.");
        if (photo is not null)
            try
            {
                using var form = new MultipartFormDataContent { { new StringContent(settings.TelegramChat), "chat_id" }, { new StringContent(text.Length > 1000 ? text[..1000] + "…" : text), "caption" } };
                var picture = new ByteArrayContent(photo); picture.Headers.ContentType = new("image/jpeg");
                form.Add(picture, "photo", "camera.jpg");
                await TelegramAsync(settings, "sendPhoto", form, ct).ConfigureAwait(false);
                return;
            }
            // O aviso vale mais que a foto: vai só o texto.
            catch (ServerException ex) when (ex.Status == PhotoRefused) { AppLog.Warn(ex.Message); }
        await TelegramAsync(settings, "sendMessage", JsonContent.Create(new { chat_id = settings.TelegramChat, text = text.Length > 4000 ? text[..4000] + "…" : text }), ct).ConfigureAwait(false);
    }

    /// <summary>Conversas que mandaram mensagem ao robô, para a pessoa não ter que descobrir o número.</summary>
    public async Task<List<(string Id, string Name)>> FindChatsAsync(AlertSettings settings, CancellationToken ct)
    {
        var answer = await TelegramAsync(settings, "getUpdates", JsonContent.Create(new { timeout = 0 }), ct).ConfigureAwait(false);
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

    private async Task SendEmailAsync(AlertSettings settings, string text, List<byte[]> photos, CancellationToken ct)
    {
        try
        {
            using var message = new MailMessage { From = new MailAddress(settings.EmailFrom, "DvrNext"), Subject = "Aviso do DvrNext", Body = text, SubjectEncoding = System.Text.Encoding.UTF8, BodyEncoding = System.Text.Encoding.UTF8 };
            message.To.Add(settings.EmailTo);
            for (var i = 0; i < photos.Count; i++) message.Attachments.Add(new Attachment(new MemoryStream(photos[i]), $"camera-{i + 1}.jpg", "image/jpeg"));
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
        await _motion.DisposeAsync().ConfigureAwait(false);
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _state.Motion.Close(DateTime.Now, all: true);
        _http.Dispose(); (_protector as IDisposable)?.Dispose();
    }
}
