using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Live;
using DvrNext.Media.Recording;

namespace DvrNext.Server;

public sealed record ViewCamera(long Device, ushort Channel);
public sealed record TvView(string Slug, string Name, int Columns, bool Hd, List<ViewCamera> Cameras);
public sealed record TvAccess(string Id, string Name, string TokenHash, DateTime Created);

/// <summary>Pessoa que só assiste. AllCameras inclui as câmeras que ainda serão cadastradas.</summary>
public sealed record ServerUser(string Id, string Name, string PasswordHash, bool AllCameras, bool Recordings, List<ViewCamera> Cameras);

/// <summary>Configuração do servidor, salva na chave "server" do banco. Senha e chaves só como resumo criptográfico.</summary>
public sealed class ServerConfig
{
    public string PasswordHash { get; set; } = "";
    public List<TvAccess> Tvs { get; set; } = [];
    public List<TvView> Views { get; set; } = [];
    public List<ServerUser> Users { get; set; } = [];
    /// <summary>A posição é o número da câmera no app do Windows. Só cresce: um número nunca passa para outra câmera.</summary>
    public List<ViewCamera?> AppCameras { get; set; } = [];
    public AlertSettings Alerts { get; set; } = new();
}

public sealed class ServerException(string message, int status = 400) : Exception(message) { public int Status { get; } = status; }

/// <summary>Cadastro, visualizações, gravação e vídeo ao vivo do servidor.</summary>
public sealed partial class ServerState : IAsyncDisposable
{
    private readonly ServerOptions _options;
    private readonly DvrNextStore _store;
    private readonly object _gate = new();
    private readonly ServerConfig _config;
    private readonly Lazy<string> _ffmpeg = new(FfmpegLocator.FindFfmpeg);
    private readonly CancellationTokenSource _clipsStop = new();
    private RecordingSettings _recording;
    private List<Device> _devices;

    public ServerState(ServerOptions options)
    {
        _options = options;
        Directory.CreateDirectory(options.DataDirectory);
        _store = OpenStore(options.DatabasePath, out var restored);
        _config = JsonSerializer.Deserialize<ServerConfig>(_store.GetSetting("server") ?? "{}") ?? new();
        _recording = RecordingSettings.Parse(_store.GetSetting(RecordingSettings.StoreKey));
        _recording.Folder = options.RecordingsDirectory;
        _devices = _store.List();
        Access = new AccessControl(_config, SaveConfig);
        var ffmpeg = _ffmpeg;
        try { CleanClips(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Recorder = new RecordingService(id => _store.Password(id), () => ffmpeg.Value, options.RtspPort, shareLive: true, memoryPath: Path.Combine(options.DataDirectory, "gravacao.json"));
        Hub = new LiveHub(() => ffmpeg.Value, UrlAsync, recording: (key, connecting) => Recorder.Feed(key.Device, key.Channel, key.Hd, connecting));
        Recorder.Apply(_recording, _devices);
        Alerting = new AlertService(this, _store, options);
        if (restored is not null) Alerting.Announce(restored);
        Alerting.Start();
        KeepCopy(changed: false);
    }

    /// <summary>Sem ninguém na frente do servidor, um cadastro com defeito volta sozinho da cópia mais nova.</summary>
    private static DvrNextStore OpenStore(string path, out string? restored)
    {
        restored = null;
        // Um arquivo que ficou vazio viraria um servidor novo, sem senha. Se ele foi apagado de propósito, começa do zero.
        if (File.Exists(path) && DatabaseBackup.IsBlank(path) && DatabaseBackup.List(path).FirstOrDefault() is { } newest) return Restore(newest, out restored);
        DvrNextStore? store = null;
        try { store = DvrNextStore.Open(path); store.EnsureHealthy(); return store; }
        catch (Exception ex) when (DatabaseBackup.IsDamage(ex))
        {
            store?.Dispose();
            AppLog.Error("O cadastro do servidor está danificado.", ex);
            return DatabaseBackup.List(path).FirstOrDefault() is { } copy ? Restore(copy, out restored)
                : throw new InvalidOperationException($"O cadastro está danificado e não há cópia em {DatabaseBackup.Folder(path)}. Para começar do zero, mude o nome do arquivo {path}.", ex);
        }

        DvrNextStore Restore(DatabaseCopy copy, out string? notice)
        {
            DatabaseBackup.Restore(path, copy, DateTime.Now);
            notice = $"O cadastro do servidor estava com defeito e voltou da cópia de {copy.Taken:dd/MM/yyyy HH:mm}. Confira os DVRs, as telas e os usuários.";
            return DvrNextStore.Open(path);
        }
    }

    /// <summary>Guarda a cópia do dia em segundo plano, ou a refaz quando o cadastro muda.</summary>
    public void KeepCopy(bool changed) => _ = Task.Run(() =>
    {
        try { DatabaseBackup.Save(_options.DatabasePath, DateTime.Now, refresh: changed, evenWithoutDevices: true); }
        catch (Exception ex) { AppLog.Warn("Não foi possível guardar a cópia do cadastro.", ex); }
    });

    /// <summary>Último erro que nenhum pedido deveria causar; os testes falham se houver um.</summary>
    public Exception? LastFailure { get; set; }
    public AccessControl Access { get; }
    public string? SetupCode => Access.SetupCode;
    public LiveHub Hub { get; }
    public RecordingService Recorder { get; }
    public AlertService Alerting { get; }
    public List<Device> Devices { get { lock (_gate) return [.. _devices]; } }
    public List<TvView> Views { get { lock (_gate) return [.. _config.Views.Select(CopyView)]; } }
    private static TvView CopyView(TvView view) => view with { Cameras = [.. view.Cameras] };
    public AlertSettings Alerts { get { lock (_gate) return _config.Alerts.Clone(); } }
    public RecordingSettings Recording { get { lock (_gate) return _recording.Clone(); } }

    private void SaveConfig() { lock (_gate) _store.SetSetting("server", Access.Locked(() => JsonSerializer.Serialize(_config))); KeepCopy(changed: true); }

    private async Task<string> UrlAsync(LiveKey key, CancellationToken ct)
    {
        var device = Devices.FirstOrDefault(d => d.Id == key.Device) ?? throw new MediaException("Câmera não encontrada no cadastro.");
        var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
        return RtspUrls.Live(new IPEndPoint(ip, _options.RtspPort), device.Config.Username, _store.Password(key.Device), key.Channel, key.Hd);
    }

    public bool HasCamera(long device, ushort channel) => Devices.Any(d => d.Id == device && d.Config.Channels.Any(c => c.Number == channel));
    /// <summary>Uma TV só abre câmeras que estão em alguma visualização, na qualidade escolhida nela.</summary>
    public bool TvMayWatch(LiveKey key) => Views.Any(v => v.Hd == key.Hd && v.Cameras.Contains(new ViewCamera(key.Device, key.Channel)));

    public bool MayWatch(Visitor visitor, long device, ushort channel) => HasCamera(device, channel) && visitor.Allows(device, channel);

    /// <summary>TV e administrador seguem as telas criadas; uma pessoa vê só a parte liberada para ela.</summary>
    public List<TvView> ViewsFor(Visitor visitor)
    {
        if (visitor.User is null) return visitor.Role is Role.Admin or Role.Tv ? Views : [];
        var mine = Views.Select(v => v with { Cameras = [.. v.Cameras.Where(c => MayWatch(visitor, c.Device, c.Channel))] }).Where(v => v.Cameras.Count > 0);
        return [new TvView(AllSlug, "Todas as câmeras", 0, false, CamerasFor(visitor)), .. mine];
    }

    // O til não aparece em endereços criados por SaveView, então estes nunca se confundem com uma tela.
    private const string AllSlug = "~todas";
    [GeneratedRegex(@"^~(\d{1,18})-(\d{1,5})$")] private static partial Regex SingleSlug();

    public TvView? ViewFor(Visitor visitor, string slug)
    {
        if (visitor.Role >= Role.User && SingleSlug().Match(slug) is { Success: true } one && long.TryParse(one.Groups[1].Value, out var device) && ushort.TryParse(one.Groups[2].Value, out var channel))
            return MayWatch(visitor, device, channel) ? new TvView(slug, CameraName(device, channel), 1, true, [new(device, channel)]) : null;
        return ViewsFor(visitor).FirstOrDefault(v => v.Slug == slug);
    }

    private List<ViewCamera> CamerasFor(Visitor visitor) =>
        [.. Devices.SelectMany(d => d.Config.Channels.Select(c => new ViewCamera(d.Id, c.Number))).Where(c => visitor.Allows(c.Device, c.Channel)).Take(64)];

    public string CameraName(long device, ushort channel) => Devices.FirstOrDefault(d => d.Id == device)?.Config.Channels.FirstOrDefault(c => c.Number == channel)?.Name ?? $"Canal {channel + 1}";

    /// <summary>Câmeras para o app do Windows, cada uma com um número que não muda.</summary>
    public List<Channel> AppCameras(Visitor visitor)
    {
        var devices = Devices; var changed = false; var result = new List<Channel>();
        lock (_gate)
        {
            foreach (var device in devices)
                foreach (var channel in device.Config.Channels)
                {
                    var camera = new ViewCamera(device.Id, channel.Number);
                    var number = _config.AppCameras.IndexOf(camera);
                    if (number < 0)
                    {
                        if (_config.AppCameras.Count > ushort.MaxValue) continue;
                        number = _config.AppCameras.Count; _config.AppCameras.Add(camera); changed = true;
                    }
                    if (visitor.Allows(device.Id, channel.Number)) result.Add(new Channel((ushort)number, devices.Count > 1 ? $"{device.Config.Name} · {channel.Name}" : channel.Name));
                }
        }
        if (changed) SaveConfig();
        return result;
    }

    public ViewCamera? AppCamera(int number) { lock (_gate) return number >= 0 && number < _config.AppCameras.Count ? _config.AppCameras[number] : null; }

    public void SaveUser(string? id, string name, string password, bool all, bool recordings, List<ViewCamera> cameras)
    {
        cameras = all ? [] : [.. cameras.Distinct()];
        if (cameras.Any(c => c is null)) throw new ServerException("Lista de câmeras inválida.", 400);
        if (!all && cameras.Count == 0) throw new ServerException("Escolha pelo menos uma câmera.");
        if (cameras.Any(c => !HasCamera(c.Device, c.Channel))) throw new ServerException("Uma das câmeras não está mais no cadastro.");
        Access.SaveUser(id, name, password, all, recordings, cameras);
    }

    /// <summary>Testa o login no DVR, lê os canais e só então salva.</summary>
    public async Task<int> SaveDeviceAsync(long? id, string name, string address, int port, string username, string password, Manufacturer manufacturer, CancellationToken ct)
    {
        var current = id is { } wanted ? Devices.FirstOrDefault(d => d.Id == wanted) ?? throw new ServerException("DVR não encontrado.", 404) : null;
        // A senha guardada nunca é enviada a um endereço novo sem alguém digitá-la de novo.
        if (password.Length == 0 && (current is null || current.Config.Address != address || current.Config.Port != port || current.Config.Username != username))
            throw new ServerException("Digite a senha do DVR.");
        var draft = new DeviceDraft { Name = name, Address = address, Port = port, Username = username, Manufacturer = manufacturer };
        List<Channel> channels;
        try { (channels, _) = await DeviceProbe.ProbeAsync(draft, password.Length > 0 ? password : _store.Password(current!.Id), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ProtocolException or DeviceValidationException) { throw new ServerException(ex.Message); }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { throw new ServerException("Não foi possível conectar ao DVR."); }
        draft.Channels = channels;
        lock (_gate)
        {
            try
            {
                if (current is null) _store.InsertBatch([NewDevice.Create(draft, password)]);
                else _store.Update(current.Id, NewDevice.Create(draft, password));
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19) { throw new ServerException("Este DVR já está cadastrado."); }
            catch (DeviceValidationException ex) { throw new ServerException(ex.Message); }
            _devices = _store.List();
        }
        KeepCopy(changed: true);
        if (current is not null) { Hub.ResetDevice(current.Id); Recorder.RestartDevice(current.Id); }
        Recorder.UpdateDevices(Devices);
        return channels.Count;
    }

    /// <summary>Traz os DVRs exportados pelo app. Os que já existem aqui ficam como estão.</summary>
    public (int Added, int Skipped) ImportDevices(string text, string password)
    {
        List<NewDevice> devices;
        try { devices = DeviceTransfer.Import(text, password); }
        catch (DeviceTransferException ex) { throw new ServerException(ex.Message); }
        var added = 0;
        lock (_gate)
        {
            foreach (var device in devices)
            {
                // Cloud/P2P não funciona no servidor, e um servidor não assiste por outro.
                if (device.Config.Connection != ConnectionMode.Address || device.Config.IsServer) continue;
                try { _store.InsertBatch([device]); added++; }
                catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19) { }
            }
            _devices = _store.List();
        }
        KeepCopy(changed: true);
        Recorder.UpdateDevices(Devices);
        return (added, devices.Count - added);
    }

    /// <summary>Monta a configuração enviada pela página; senha vazia mantém a que já está salva.</summary>
    public AlertSettings PrepareAlerts(AlertSettings next)
    {
        var saved = Alerts;
        static string Clean(string? text) => (text ?? "").Trim();
        next.TelegramChat = Clean(next.TelegramChat); next.SmtpHost = Clean(next.SmtpHost); next.SmtpUser = Clean(next.SmtpUser); next.EmailFrom = Clean(next.EmailFrom); next.EmailTo = Clean(next.EmailTo);
        var token = Clean(next.TelegramToken); var password = next.SmtpPassword ?? "";
        // A senha de e-mail salva nunca vai para outro servidor sem ser digitada de novo.
        if (password.Length == 0 && saved.SmtpPassword.Length > 0 && next.SmtpUser.Length > 0 && (next.SmtpHost != saved.SmtpHost || next.SmtpUser != saved.SmtpUser))
            throw new ServerException("Digite a senha do e-mail de novo.");
        next.TelegramToken = token.Length > 0 ? Alerting.Protect(token) : saved.TelegramToken;
        next.SmtpPassword = password.Length > 0 ? Alerting.Protect(password) : saved.SmtpPassword;
        if (next.DelayMinutes is < 1 or > 1440) throw new ServerException("Tempo para avisar: use de 1 a 1440 minutos.");
        if (token.Length > 0 && !TelegramToken().IsMatch(token)) throw new ServerException("Chave do robô inválida. Copie inteira, como o BotFather enviou.");
        if (next.Email)
        {
            if (next.SmtpHost.Length == 0 || next.EmailTo.Length == 0) throw new ServerException("Informe o servidor de e-mail e o destinatário.");
            if (next.SmtpPort is < 1 or > 65535) throw new ServerException("Porta de e-mail inválida.");
            if (next.SmtpPort == 465) throw new ServerException("A porta 465 não é aceita. Use a 587.");
            if (next.EmailFrom.Length == 0) next.EmailFrom = next.SmtpUser;
            if (!System.Net.Mail.MailAddress.TryCreate(next.EmailFrom, out _) || next.EmailTo.Split(',').Any(a => !System.Net.Mail.MailAddress.TryCreate(a.Trim(), out _))) throw new ServerException("Endereço de e-mail inválido.");
        }
        return next;
    }

    public void SaveAlerts(AlertSettings next)
    {
        next = PrepareAlerts(next);
        if (next.Telegram && (next.TelegramToken.Length == 0 || next.TelegramChat.Length == 0)) throw new ServerException("Informe a chave do robô e escolha a conversa.");
        lock (_gate) _config.Alerts = next;
        SaveConfig();
    }

    [GeneratedRegex(@"^[0-9]{3,20}:[A-Za-z0-9_-]{20,100}$")] private static partial Regex TelegramToken();

    public void DeleteDevice(long id)
    {
        lock (_gate)
        {
            if (_store.Delete(id) == 0) throw new ServerException("DVR não encontrado.", 404);
            _devices = _store.List();
            // Nada pode continuar apontando para um DVR que não existe mais.
            _recording.Cameras.RemoveAll(c => c.Device == id);
            _store.SetSetting(RecordingSettings.StoreKey, _recording.Serialize());
            for (var i = 0; i < _config.Views.Count; i++)
                if (_config.Views[i].Cameras.Any(c => c.Device == id))
                    _config.Views[i] = _config.Views[i] with { Cameras = [.. _config.Views[i].Cameras.Where(c => c.Device != id)] };
            for (var i = 0; i < _config.AppCameras.Count; i++) if (_config.AppCameras[i]?.Device == id) _config.AppCameras[i] = null;
            Access.ForgetDevice(id);
        }
        SaveConfig();
        Hub.ResetDevice(id);
        Recorder.Apply(Recording, Devices);
    }

    // Tabela própria: o servidor roda sem as bibliotecas de idioma do sistema (ICU), que separariam os acentos.
    private const string Accented = "áàâãäéèêëíìîïóòôõöúùûüçñ";
    private const string Plain = "aaaaaeeeeiiiiooooouuuucn";

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NotSlug();

    public string SaveView(string? slug, string name, int columns, bool hd, List<ViewCamera> cameras)
    {
        name = name.Trim();
        if (name.Length is 0 or > 60) throw new ServerException("Informe um nome de até 60 letras.");
        cameras = [.. cameras.Distinct()];
        if (cameras.Any(c => c is null)) throw new ServerException("Lista de câmeras inválida.", 400);
        if (cameras.Count is 0 or > 64) throw new ServerException("Escolha de 1 a 64 câmeras.");
        if (cameras.Any(c => !HasCamera(c.Device, c.Channel))) throw new ServerException("Uma das câmeras não está mais no cadastro.");
        lock (_gate)
        {
            var index = slug is null ? -1 : _config.Views.FindIndex(v => v.Slug == slug);
            if (slug is not null && index < 0) throw new ServerException("Visualização não encontrada.", 404);
            if (slug is null)
            {
                var plain = string.Concat(name.ToLowerInvariant().Select(c => Accented.IndexOf(c) is >= 0 and var at ? Plain[at] : c));
                var wanted = NotSlug().Replace(plain, "-").Trim('-');
                if (wanted.Length == 0) wanted = "tela";
                slug = wanted;
                for (var i = 2; _config.Views.Any(v => v.Slug == slug); i++) slug = $"{wanted}-{i}";
            }
            var view = new TvView(slug, name, Math.Clamp(columns, 0, 8), hd, cameras);
            if (index >= 0) _config.Views[index] = view; else _config.Views.Add(view);
        }
        SaveConfig();
        return slug;
    }

    public void DeleteView(string slug)
    {
        lock (_gate) if (_config.Views.RemoveAll(v => v.Slug == slug) == 0) throw new ServerException("Visualização não encontrada.", 404);
        SaveConfig();
    }

    public void SaveRecording(int days, int maxGb, int minFreeGb, int compactDays, bool compactAnalyze, List<RecordingCamera> cameras)
    {
        if (compactDays is < 0 or > 3650) throw new ServerException("Compactar depois de: use de 0 a 3650 dias.");
        if (days is < 0 or > 3650) throw new ServerException("Dias para manter: use de 0 a 3650.");
        if (maxGb is < 0 or > 1_000_000) throw new ServerException("Tamanho máximo inválido.");
        if (minFreeGb is < RecordingSettings.MinimumFreeGbFloor or > 1_000_000) throw new ServerException($"Espaço livre mínimo: use {RecordingSettings.MinimumFreeGbFloor} GB ou mais.");
        if (cameras.Any(c => c is null)) throw new ServerException("Lista de câmeras inválida.", 400);
        lock (_gate)
        {
            _recording.RetentionDays = days; _recording.MaxGb = maxGb; _recording.MinFreeGb = minFreeGb;
            _recording.CompactAfterDays = compactDays; _recording.CompactAnalyze = compactAnalyze;
            _recording.Cameras = [.. cameras.Where(c => HasCamera(c.Device, c.Channel))];
            _recording.Normalize();
            _store.SetSetting(RecordingSettings.StoreKey, _recording.Serialize());
        }
        KeepCopy(changed: true);
        Recorder.ApplySettings(Recording);
    }

    /// <summary>Quanto a configuração apagaria agora, para a página pedir confirmação.</summary>
    public (int Files, double Gb) CleanupPreview(int days, int maxGb, int minFreeGb)
    {
        var next = Recording; next.RetentionDays = days; next.MaxGb = maxGb; next.MinFreeGb = minFreeGb; next.Normalize();
        var root = _options.RecordingsDirectory;
        if (!Directory.Exists(root)) return (0, 0);
        var plan = RecordingLibrary.PlanCleanup(RecordingLibrary.Scan(root), next, DateTime.Now, RecordingLibrary.FreeBytes(root), RecordingService.ProtectRecent(next));
        return (plan.Count, plan.Sum(f => f.Bytes) / (1024d * 1024 * 1024));
    }

    /// <summary>Quantas gravações passariam agora para o método misto.</summary>
    public int CompactPreview(int days)
    {
        var next = Recording; next.CompactAfterDays = days; next.Normalize();
        return RecordingCompactor.Count(RecordingLibrary.Scan(_options.RecordingsDirectory), next, DateTime.Now);
    }

    public List<RecordingFile> Recordings(long device, ushort channel, DateOnly day) => RecordingLibrary.ScanDay(_options.RecordingsDirectory, device, channel, day);
    public List<DateOnly> RecordingDays(long device, ushort channel) => RecordingLibrary.Days(_options.RecordingsDirectory, device, channel);

    /// <summary>Gravações que têm imagem entre os dois horários, inclusive a que começou na véspera e virou a noite.</summary>
    public List<RecordingSpan> Spans(long device, ushort channel, DateTime from, DateTime to)
    {
        var files = new List<RecordingFile>();
        for (var day = DateOnly.FromDateTime(from).AddDays(-1); day <= DateOnly.FromDateTime(to); day = day.AddDays(1)) files.AddRange(Recordings(device, channel, day));
        return [.. RecordingLibrary.Spans(files, TimeSpan.FromMinutes(Recording.SegmentMinutes)).Where(s => s.End > from && s.File.Start < to)];
    }

    /// <summary>Protege arquivos inteiros: um pouco antes e depois do trecho também fica guardado.</summary>
    public int Protect(long device, ushort channel, DateTime from, DateTime to, bool on)
    {
        CheckRange(from, to, TimeSpan.FromDays(1));
        var spans = Spans(device, channel, from, to);
        if (spans.Count == 0) throw new ServerException("Não há gravação nesse trecho.");
        try { foreach (var span in spans) RecordingLibrary.SetProtected(span.File, on); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ServerException("Não foi possível alterar a proteção na pasta de gravações."); }
        Recorder.ApplySettings(Recording);
        return spans.Count;
    }

    /// <summary>Protegidos de todas as câmeras, juntando arquivos seguidos num período só.</summary>
    public List<(long Device, ushort Channel, DateTime From, DateTime To, long Bytes)> ProtectedRanges()
    {
        var result = new List<(long, ushort, DateTime, DateTime, long)>();
        foreach (var camera in RecordingLibrary.Scan(_options.RecordingsDirectory).GroupBy(f => (f.Device, f.Channel)))
        {
            (DateTime From, DateTime To, long Bytes)? open = null;
            void Close() { if (open is { } o) result.Add((camera.Key.Device, camera.Key.Channel, o.From, o.To, o.Bytes)); open = null; }
            foreach (var span in RecordingLibrary.Spans([.. camera], TimeSpan.FromMinutes(Recording.SegmentMinutes)))
            {
                if (!span.File.Protected) { Close(); continue; }
                if (open is { } o && span.File.Start - o.To <= TimeSpan.FromMinutes(1) && span.End.Date == o.From.Date) open = (o.From, span.End, o.Bytes + span.File.Bytes);
                else { Close(); open = (span.File.Start, span.End, span.File.Bytes); }
            }
            Close();
        }
        return [.. result.OrderByDescending(r => r.Item3)];
    }

    private static void CheckRange(DateTime from, DateTime to, TimeSpan maximum)
    {
        if (to <= from) throw new ServerException("O fim do trecho precisa ser depois do início.");
        if (to - from > maximum) throw new ServerException($"O trecho pode ter até {maximum.TotalHours:0} horas.");
    }

    // ---- Trechos para baixar: arquivos temporários na pasta de gravações, que é onde há espaço. ----

    private static readonly TimeSpan ClipLife = TimeSpan.FromMinutes(30);
    private readonly SemaphoreSlim _clipTurn = new(1, 1);
    private readonly Dictionary<string, (string Path, string Name, DateTime Expires, ViewCamera Camera)> _clips = [];
    private string ClipFolder => Path.Combine(_options.RecordingsDirectory, ".cortes");

    /// <summary>Apaga os vencidos e os que sobraram de uma execução anterior.</summary>
    private void CleanClips()
    {
        lock (_clips)
        {
            foreach (var id in _clips.Where(c => c.Value.Expires < DateTime.UtcNow).Select(c => c.Key).ToList()) _clips.Remove(id);
            if (!Directory.Exists(ClipFolder)) return;
            var valid = _clips.Values.Select(c => c.Path).ToHashSet();
            foreach (var file in Directory.EnumerateFiles(ClipFolder, "corte-*")) if (!valid.Contains(file.EndsWith(".txt", StringComparison.Ordinal) ? file[..^4] : file)) ClipExporter.TryDelete(file);
        }
    }

    public async Task<(string Id, long Bytes)> CreateClipAsync(long device, ushort channel, DateTime from, DateTime to, CancellationToken ct)
    {
        CheckRange(from, to, ClipExporter.MaxLength);
        var channelName = CameraName(device, channel); var camera = new ViewCamera(device, channel);
        var spans = Spans(device, channel, from, to);
        if (!await _clipTurn.WaitAsync(0, ct).ConfigureAwait(false)) throw new ServerException("Outro trecho está sendo preparado. Tente de novo em instantes.", 409);
        try
        {
            CleanClips();
            // O corte não pode encher o disco e parar a gravação.
            if (RecordingLibrary.FreeBytes(_options.RecordingsDirectory) is { } free && free - spans.Sum(s => s.File.Bytes) < 1L << 30) throw new ServerException("Não há espaço no disco para preparar este trecho.");
            Directory.CreateDirectory(ClipFolder);
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var path = Path.Combine(ClipFolder, $"corte-{id}.mp4");
            // Entra na lista antes de existir, para a faxina não apagar um corte em preparo.
            var name = $"{ExportName.Component(channelName, "camera")} {from:yyyy-MM-dd HH-mm-ss}.mp4";
            lock (_clips) _clips[id] = (path, name, DateTime.UtcNow + ClipLife, camera);
            try { await ClipExporter.ExportAsync(_ffmpeg.Value, spans, from, to, path, ct).ConfigureAwait(false); }
            catch { lock (_clips) _clips.Remove(id); throw; }
            lock (_clips) _clips[id] = (path, name, DateTime.UtcNow + ClipLife, camera);
            _ = Task.Delay(ClipLife + TimeSpan.FromMinutes(1), _clipsStop.Token).ContinueWith(_ => CleanClips(), TaskContinuationOptions.OnlyOnRanToCompletion);
            return (id, new FileInfo(path).Length);
        }
        catch (MediaException ex) { throw new ServerException(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ServerException("Não foi possível preparar o trecho na pasta de gravações."); }
        finally { _clipTurn.Release(); }
    }

    public (string Path, string Name, ViewCamera Camera)? Clip(string id) { lock (_clips) return _clips.TryGetValue(id, out var clip) && clip.Expires > DateTime.UtcNow ? (clip.Path, clip.Name, clip.Camera) : null; }

    public async ValueTask DisposeAsync()
    {
        _clipsStop.Cancel();
        await Alerting.DisposeAsync().ConfigureAwait(false);
        await Hub.DisposeAsync().ConfigureAwait(false);
        await Recorder.DisposeAsync().ConfigureAwait(false);
        _store.Dispose();
    }
}

public enum Role { None, Tv, User, Admin }

/// <summary>Quem fez o pedido. User só existe para quem entrou com uma conta própria.</summary>
public sealed record Visitor(Role Role, ServerUser? User = null)
{
    public bool Allows(long device, ushort channel) => Role == Role.Admin || User is { } user && (user.AllCameras || user.Cameras.Contains(new ViewCamera(device, channel)));
    public bool SeesRecordings => Role == Role.Admin || User is { Recordings: true };
}

/// <summary>Senha do administrador, contas de quem só assiste, sessões e TVs autorizadas.</summary>
public sealed class AccessControl
{
    private sealed record Pairing(string SecretHash, string Code, DateTime Expires) { public string? ApprovedName { get; set; } }
    private sealed class Attempts { public int Failures; public DateTime Until; }
    private const int Iterations = 210_000;
    private static readonly TimeSpan SessionTime = TimeSpan.FromHours(12);
    private readonly ServerConfig _config;
    private readonly Action _save;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTime Until, string UserId)> _sessions = []; // UserId vazio = administrador
    private readonly List<Pairing> _pairings = [];
    private readonly Dictionary<string, Attempts> _attempts = [];
    private readonly Dictionary<string, (DateTime Until, int Count)> _pairingStarts = [];
    private const int PairingStartsPerMinute = 10;

    public AccessControl(ServerConfig config, Action save)
    {
        _config = config; _save = save;
        // Sem este código, qualquer pessoa na rede poderia criar a senha antes do dono.
        if (config.PasswordHash.Length == 0) SetupCode = RandomNumberGenerator.GetInt32(100_000_000).ToString("00000000");
    }

    public string? SetupCode { get; private set; }
    /// <summary>Contas e TVs não podem mudar enquanto a configuração é gravada.</summary>
    internal T Locked<T>(Func<T> read) { lock (_gate) return read(); }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private void Guard(string address, Func<bool> check, string error, int status = 401, string account = "")
    {
        // Conta por endereço e por nome: quem tem uma conta não zera as tentativas contra a senha de outra.
        address += "|" + account;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            foreach (var old in _attempts.Where(a => a.Value.Until < now.AddHours(-1)).Select(a => a.Key).ToList()) _attempts.Remove(old);
            if (!_attempts.TryGetValue(address, out var attempts)) _attempts[address] = attempts = new Attempts { Until = now };
            if (attempts.Failures >= 5 && attempts.Until > now) throw new ServerException("Muitas tentativas. Aguarde um minuto.", 429);
            // Conta antes de verificar: pedidos simultâneos não ganham tentativas extras.
            attempts.Failures++; attempts.Until = now.AddMinutes(1);
        }
        if (!check()) throw new ServerException(error, status);
        lock (_gate) _attempts.Remove(address);
    }

    public string Setup(string code, string password, string address)
    {
        if (password.Length is < 8 or > 200) throw new ServerException("Use uma senha de 8 letras ou mais.");
        Guard(address, () => SetupCode is { } expected && Same(expected, code.Trim()), "Código inválido. Veja o código no registro do servidor.");
        lock (_gate)
        {
            if (SetupCode is null) throw new ServerException("A senha já foi criada.");
            _config.PasswordHash = HashPassword(password);
            SetupCode = null;
        }
        _save();
        return StartSession();
    }

    private static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return $"{Iterations}.{Convert.ToHexString(salt)}.{Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32))}";
    }

    /// <summary>Troca a senha e encerra os outros acessos de administrador. As TVs continuam autorizadas.</summary>
    public string ChangePassword(string current, string next, string address)
    {
        if (next.Length is < 8 or > 200) throw new ServerException("Use uma senha de 8 letras ou mais.");
        CheckPassword(current, address, 400);
        lock (_gate) { _config.PasswordHash = HashPassword(next); EndSessions(""); }
        _save();
        return StartSession();
    }

    public string Login(string password, string address) { CheckPassword(password, address, 401); return StartSession(); }

    /// <summary>Nome vazio ou "admin" é o administrador; os outros são as contas criadas na página.</summary>
    public string Login(string name, string password, string address)
    {
        name = name.Trim();
        if (name.Length == 0 || IsAdminName(name)) return Login(password, address);
        ServerUser? user; string decoy;
        lock (_gate) { user = _config.Users.FirstOrDefault(u => SameName(u.Name, name)); decoy = _config.PasswordHash; }
        const string error = "Usuário ou senha incorretos.";
        if (password.Length > 200) throw new ServerException(error, 401);
        // Nome inexistente custa o mesmo tempo, para não revelar quais contas existem.
        Guard(address, () => Verify(password, user?.PasswordHash ?? decoy) && user is not null, error, account: user?.Id ?? "?");
        return StartSession(user!.Id);
    }

    private static bool IsAdminName(string name) => SameName(name, "admin");
    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Verify(string password, string stored)
    {
        var parts = stored.Split('.');
        if (parts.Length != 3) return false;
        var computed = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(parts[1]), int.Parse(parts[0]), HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(computed, Convert.FromHexString(parts[2]));
    }

    private void CheckPassword(string password, string address, int status)
    {
        if (password.Length > 200) throw new ServerException("Senha incorreta.", status);
        Guard(address, () => Verify(password, _config.PasswordHash), "Senha incorreta.", status);
    }

    public List<ServerUser> Users { get { lock (_gate) return [.. _config.Users]; } }

    /// <summary>Senha vazia mantém a atual; senha nova encerra os acessos abertos dessa pessoa.</summary>
    public void SaveUser(string? id, string name, string password, bool all, bool recordings, List<ViewCamera> cameras)
    {
        name = name.Trim();
        if (name.Length is 0 or > 40 || name.Any(char.IsControl)) throw new ServerException("Informe um nome de até 40 letras.");
        if (IsAdminName(name)) throw new ServerException("Este nome é do administrador. Escolha outro.");
        if (password.Length > 0 || id is null) { if (password.Length is < 8 or > 200) throw new ServerException("Use uma senha de 8 letras ou mais."); }
        var hash = password.Length > 0 ? HashPassword(password) : null;
        lock (_gate)
        {
            var index = id is null ? -1 : _config.Users.FindIndex(u => u.Id == id);
            if (id is not null && index < 0) throw new ServerException("Usuário não encontrado.", 404);
            if (_config.Users.Any(u => u.Id != id && SameName(u.Name, name))) throw new ServerException("Já existe um usuário com este nome.");
            if (index < 0 && _config.Users.Count >= 100) throw new ServerException("O limite é de 100 usuários.");
            var user = new ServerUser(id ?? NewToken()[..12], name, hash ?? _config.Users[index].PasswordHash, all, recordings, cameras);
            if (index < 0) _config.Users.Add(user); else _config.Users[index] = user;
            if (hash is not null) EndSessions(user.Id);
        }
        _save();
    }

    public void DeleteUser(string id)
    {
        lock (_gate) { if (_config.Users.RemoveAll(u => u.Id == id) == 0) throw new ServerException("Usuário não encontrado.", 404); EndSessions(id); }
        _save();
    }

    /// <summary>Tira das contas um DVR excluído.</summary>
    internal void ForgetDevice(long device)
    {
        lock (_gate) for (var i = 0; i < _config.Users.Count; i++) _config.Users[i] = _config.Users[i] with { Cameras = [.. _config.Users[i].Cameras.Where(c => c.Device != device)] };
    }

    private void EndSessions(string userId) { foreach (var key in _sessions.Where(s => s.Value.UserId == userId).Select(s => s.Key).ToList()) _sessions.Remove(key); }

    private string StartSession(string userId = "")
    {
        var token = NewToken();
        lock (_gate)
        {
            foreach (var old in _sessions.Where(s => s.Value.Until < DateTime.UtcNow).Select(s => s.Key).ToList()) _sessions.Remove(old);
            _sessions[Hash(token)] = (DateTime.UtcNow + SessionTime, userId);
        }
        return token;
    }

    public void Logout(string token) { lock (_gate) _sessions.Remove(Hash(token)); }

    public Role RoleOf(string? token) => Who(token).Role;

    /// <summary>Lê as permissões na hora: uma mudança na conta vale também para quem já entrou.</summary>
    public Visitor Who(string? token)
    {
        if (string.IsNullOrEmpty(token)) return Nobody;
        var hash = Hash(token);
        lock (_gate)
        {
            if (_sessions.TryGetValue(hash, out var session) && session.Until > DateTime.UtcNow)
                return session.UserId.Length == 0 ? new(Role.Admin) : _config.Users.FirstOrDefault(u => u.Id == session.UserId) is { } user ? new(Role.User, user) : Nobody;
            return _config.Tvs.Any(t => t.TokenHash == hash) ? new(Role.Tv) : Nobody;
        }
    }
    private static readonly Visitor Nobody = new(Role.None);

    public (string Secret, string Code) StartPairing(string address = "")
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            _pairings.RemoveAll(p => p.Expires < now);
            foreach (var expired in _pairingStarts.Where(p => p.Value.Until <= now).Select(p => p.Key).ToList()) _pairingStarts.Remove(expired);
            if (!_pairingStarts.TryGetValue(address, out var starts) || starts.Until <= now) starts = (now.AddMinutes(1), 0);
            if (starts.Count >= PairingStartsPerMinute) throw new ServerException("Muitas TVs aguardando autorização. Tente de novo em alguns minutos.", 429);
            _pairingStarts[address] = (starts.Until, starts.Count + 1);
            // O limite de vagas não pode virar bloqueio: quem já esperava pode tentar de novo em vez de negar a TV nova.
            if (_pairings.Count >= 20) _pairings.RemoveAt(0);
            string code; do code = RandomNumberGenerator.GetInt32(1_000_000).ToString("000000"); while (_pairings.Any(p => p.Code == code));
            var secret = NewToken();
            _pairings.Add(new Pairing(Hash(secret), code, now.AddMinutes(10)));
            return (secret, code);
        }
    }

    public void ApprovePairing(string code, string name)
    {
        lock (_gate)
        {
            var pairing = _pairings.FirstOrDefault(p => p.Code == code.Trim() && p.Expires > DateTime.UtcNow) ?? throw new ServerException("Código não encontrado. Confira o número na TV.");
            pairing.ApprovedName = name.Trim() is { Length: > 0 } given ? given[..Math.Min(given.Length, 60)] : "TV";
        }
    }

    /// <summary>Devolve a chave da TV quando autorizada, null enquanto espera; erro se o código venceu.</summary>
    public string? ClaimPairing(string secret)
    {
        string token;
        lock (_gate)
        {
            var hash = Hash(secret);
            var pairing = _pairings.FirstOrDefault(p => p.SecretHash == hash && p.Expires > DateTime.UtcNow) ?? throw new ServerException("O código venceu.", 410);
            if (pairing.ApprovedName is not { } name) return null;
            _pairings.Remove(pairing);
            token = NewToken();
            _config.Tvs.Add(new TvAccess(NewToken()[..12], name, Hash(token), DateTime.Now));
        }
        _save();
        return token;
    }

    public List<TvAccess> Tvs { get { lock (_gate) return [.. _config.Tvs]; } }

    public void RevokeTv(string id)
    {
        lock (_gate) if (_config.Tvs.RemoveAll(t => t.Id == id) == 0) throw new ServerException("TV não encontrada.", 404);
        _save();
    }
}
