using System.Net;
using DvrNext.Core;
using DvrNext.Media.Live;

namespace DvrNext.Media.Recording;

public sealed record CameraRecordingStatus(long Device, ushort Channel, bool Wanted, bool Manual, RecorderStatus Status, bool HasProblem);

/// <summary>Retrato da gravação para a interface; nunca muda depois de criado.</summary>
public sealed record RecordingSnapshot(IReadOnlyList<CameraRecordingStatus> Cameras, string Folder, long? FreeBytes, long UsedBytes, double? RemainingDays, string? StorageProblem)
{
    public long ProtectedBytes { get; init; }
    public CompactionStatus Compaction { get; init; } = CompactionStatus.Empty;
    public BackfillStatus Backfill { get; init; } = BackfillStatus.Empty;
    /// <summary>A data do computador não combina com a última conhecida; a limpeza por idade espera a confirmação.</summary>
    public string? ClockProblem { get; init; }
    /// <summary>O problema de disco é o HD de gravação que não está montado.</summary>
    public bool DiskMissing { get; init; }
    public static RecordingSnapshot Empty { get; } = new([], "", null, 0, null, null);
    public int Wanted => Cameras.Count(c => c.Wanted);
    public int Recording => Cameras.Count(c => c.Wanted && c.Status.State == RecorderState.Recording);
    public bool HasProblem => StorageProblem is not null || Cameras.Any(c => c.HasProblem);
    public CameraRecordingStatus? Find(long device, ushort channel) => Cameras.FirstOrDefault(c => c.Device == device && c.Channel == channel);
}

/// <summary>
/// Coordena a gravação local: quem grava agora (contínua, agenda ou manual), espaço em disco e limpeza.
/// Não depende da interface nem dos vídeos abertos na tela, para também servir a uma versão sem janela.
/// </summary>
public sealed class RecordingService : IAsyncDisposable
{
    private sealed record Key(long Device, ushort Channel);
    private sealed class Entry
    {
        public required CameraRecorder Recorder { get; init; }
        public required string Signature { get; init; }
        public required bool Hd { get; init; }
        public DateTime NotRecordingSince { get; set; }
    }

    private const long Gb = 1024L * 1024 * 1024;
    private readonly Func<long, string?> _password;
    private readonly Func<string> _ffmpegPath;
    private readonly int _rtspPort;
    private readonly RecordingPolicy _policy;
    private readonly Func<DateTime> _now;
    private readonly Func<string, long?> _freeBytes;
    private readonly bool _shareLive;
    private readonly RecordingCompactor _compactor;
    private readonly RecordingBackfiller _backfiller;
    private readonly RecordingMemory _memory;
    private readonly Func<string, string?> _mount;
    private Dictionary<Key, Entry> _published = [];
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly HashSet<Key> _manual = [];
    private readonly Dictionary<long, int> _deviceVersions = [];
    private RecordingSettings _settings = new();
    private List<Device> _devices = [];
    private Task? _loop;
    private RecordingSnapshot _snapshot = RecordingSnapshot.Empty;
    private List<RecordingFile> _files = [];
    private long? _free;
    private string? _storageProblem;
    private string? _clockProblem;
    private bool _diskMissing;
    private volatile bool _confirmClock, _acceptDisk;
    private string? _checkedFolder;
    private DateTime _spaceCheckedAt = DateTime.MinValue;
    /// <summary>Pedido de verificação já. Separado da hora acima, que uma verificação em andamento sobrescreve ao terminar.</summary>
    private bool _recheck;
    private DateTime _cleanedAt = DateTime.MinValue;
    /// <summary>Já estava sem espaço na verificação anterior; evita varrer a biblioteca a cada minuto enquanto o disco não volta.</summary>
    private bool _wasLow;

    public RecordingService(Func<long, string?> password, Func<string> ffmpegPath, int rtspPort = 554, RecordingPolicy? policy = null, Func<DateTime>? now = null, Func<string, long?>? freeBytes = null, bool shareLive = false, string? memoryPath = null, Func<string, string?>? mount = null,
        Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>>? backfillArchive = null,
        Func<GapPiece, Device, string, string, CancellationToken, Task>? backfillDownloader = null)
    {
        _shareLive = shareLive;
        _password = password; _ffmpegPath = ffmpegPath; _rtspPort = rtspPort;
        _policy = policy ?? RecordingPolicy.Default; _now = now ?? (() => DateTime.Now); _freeBytes = freeBytes ?? RecordingLibrary.FreeBytes;
        _compactor = new RecordingCompactor(password, ffmpegPath, _now, _policy.CompactInterval, _policy.AnalysisPriority) { Hold = true };
        _backfiller = new RecordingBackfiller(password, ffmpegPath, _freeBytes, rtspPort, _now, _policy.BackfillInterval, backfillArchive, backfillDownloader);
        _backfiller.Changed += Wake;
        _backfiller.Completed += () => { lock (_gate) _recheck = true; Wake(); };
        _memory = new RecordingMemory(memoryPath); _mount = mount ?? RecordingLibrary.MountOf;
    }

    /// <summary>Disparado numa thread de fundo a cada verificação.</summary>
    public event Action<RecordingSnapshot>? Updated;
    public RecordingSnapshot Snapshot => Volatile.Read(ref _snapshot);
    /// <summary>Gravações vistas na última leitura da pasta, no máximo um minuto atrás. A lista é trocada inteira, nunca alterada.</summary>
    public IReadOnlyList<RecordingFile> Files => Volatile.Read(ref _files);

    /// <summary>
    /// Vídeo da gravação desta câmera, se ela já grava na qualidade pedida. Com <paramref name="connecting"/>,
    /// aceita também uma gravação que está conectando.
    /// </summary>
    public LiveFeed? Feed(long device, ushort channel, bool hd, bool connecting)
    {
        if (!Volatile.Read(ref _published).TryGetValue(new Key(device, channel), out var entry) || entry.Hd != hd) return null;
        var state = entry.Recorder.Status.State;
        return state == RecorderState.Recording || (connecting && state == RecorderState.Connecting) ? entry.Recorder.Feed : null;
    }

    /// <summary>Aplica configuração e cadastro. Câmeras que não mudaram continuam gravando sem corte.</summary>
    public void Apply(RecordingSettings settings, IReadOnlyList<Device> devices)
    {
        lock (_gate) { _settings = settings.Clone(); _devices = [.. devices]; _recheck = true; _compactor.Update(_settings, _devices); _backfiller.Update(_settings, _devices); }
        Start();
    }

    /// <summary>Troca só a configuração, mantendo o cadastro atual.</summary>
    public void ApplySettings(RecordingSettings settings)
    {
        lock (_gate) { _settings = settings.Clone(); _recheck = true; _compactor.Update(_settings, _devices); _backfiller.Update(_settings, _devices); }
        Start();
    }

    public void UpdateDevices(IReadOnlyList<Device> devices)
    {
        lock (_gate)
        {
            _devices = [.. devices];
            _manual.RemoveWhere(k => devices.All(d => d.Id != k.Device));
            _compactor.Update(_settings, _devices);
            _backfiller.Update(_settings, _devices);
        }
        Wake();
    }

    /// <summary>Reinicia as gravações do dispositivo: endereço, usuário ou senha podem ter mudado.</summary>
    public void RestartDevice(long device)
    {
        lock (_gate) { _deviceVersions[device] = _deviceVersions.GetValueOrDefault(device) + 1; _compactor.Update(_settings, _devices, device); _backfiller.Update(_settings, _devices, device); }
        Wake();
    }

    /// <summary>Liga ou desliga a gravação manual, válida até ser desligada ou o app fechar.</summary>
    public void SetManual(long device, ushort channel, bool on)
    {
        lock (_gate) { if (on) _manual.Add(new Key(device, channel)); else _manual.Remove(new Key(device, channel)); }
        Start();
    }

    /// <summary>A pessoa conferiu a data do computador: a limpeza por idade volta a valer.</summary>
    public void ConfirmClock() { _confirmClock = true; CheckSoon(); }

    /// <summary>Gravar na pasta mesmo sem o disco de antes.</summary>
    public void AcceptDisk() { _acceptDisk = true; CheckSoon(); }

    /// <summary>Procura agora no DVR os trechos que faltam na gravação local.</summary>
    public void BackfillNow() => _backfiller.BackfillNow();

    private void CheckSoon() { lock (_gate) _recheck = true; Start(); }

    public bool IsManual(long device, ushort channel) { lock (_gate) return _manual.Contains(new Key(device, channel)); }

    private void Start()
    {
        lock (_gate) if (!_cts.IsCancellationRequested) _loop ??= Task.Run(() => LoopAsync(_cts.Token));
        Wake();
    }

    private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { } }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await StepAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { AppLog.Error("Falha ao coordenar a gravação local.", ex); }
            try { await _wake.WaitAsync(_policy.Tick, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task StepAsync(CancellationToken ct)
    {
        RecordingSettings settings; List<Device> devices; HashSet<Key> manual; Dictionary<long, int> versions;
        lock (_gate) { settings = _settings; devices = _devices; manual = [.. _manual]; versions = new(_deviceVersions); if (_recheck) { _recheck = false; _spaceCheckedAt = DateTime.MinValue; } }
        var now = _now();
        var root = settings.EffectiveFolder();
        var wanted = new Dictionary<Key, (Device Device, Channel Channel, bool Hd, bool Manual)>();
        foreach (var device in devices)
            foreach (var channel in device.Config.Channels)
            {
                var key = new Key(device.Id, channel.Number);
                var camera = settings.Cameras.FirstOrDefault(c => c.Device == key.Device && c.Channel == key.Channel);
                var isManual = manual.Contains(key);
                if (isManual || camera?.ShouldRecord(now) == true) wanted[key] = (device, channel, camera?.Hd ?? true, isManual);
            }

        // Sem câmera para gravar, a pasta não é criada; se já existir, a limpeza por dias continua valendo.
        if (wanted.Count > 0 || Directory.Exists(root)) CheckStorage(settings, root, now, wanted.Count > 0, ct);
        else { _files = []; _free = null; _storageProblem = null; _clockProblem = null; _diskMissing = false; _memory.CheckClock(now, _files); _compactor.Hold = false; _backfiller.Hold = false; }

        string SignatureOf((Device Device, Channel Channel, bool Hd, bool Manual) w)
        {
            var c = w.Device.Config;
            return string.Join('\n', root, settings.SegmentMinutes, w.Hd, c.Name, c.Address, c.Username, w.Channel.Name, versions.GetValueOrDefault(w.Device.Id));
        }
        var stopping = _entries.Where(e => _storageProblem is not null || !wanted.TryGetValue(e.Key, out var w) || SignatureOf(w) != e.Value.Signature).ToList();
        foreach (var (key, _) in stopping) _entries.Remove(key);
        await Task.WhenAll(stopping.Select(e => e.Value.Recorder.DisposeAsync().AsTask())).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_storageProblem is null)
            foreach (var (key, w) in wanted)
            {
                if (_entries.ContainsKey(key)) continue;
                var info = new RecordingFolderInfo(key.Device, key.Channel, w.Device.Config.Name, w.Channel.Name);
                _entries[key] = new Entry
                {
                    Signature = SignatureOf(w), Hd = w.Hd, NotRecordingSince = now,
                    Recorder = new CameraRecorder(_ffmpegPath, token => UrlAsync(w.Device, key.Channel, w.Hd, token), root, info, settings.SegmentMinutes * 60, _policy, _now, _shareLive),
                };
            }

        if (_shareLive) Volatile.Write(ref _published, new(_entries));

        var cameras = new List<CameraRecordingStatus>();
        foreach (var (key, w) in wanted)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                cameras.Add(new(key.Device, key.Channel, true, w.Manual, new(RecorderState.DiskError, _storageProblem ?? "Parada"), true));
                continue;
            }
            var status = entry.Recorder.Status;
            if (status.State == RecorderState.Recording || entry.NotRecordingSince > now) entry.NotRecordingSince = now;
            var problem = status.State is RecorderState.AuthenticationRefused || now - entry.NotRecordingSince >= _policy.AlertAfter;
            cameras.Add(new(key.Device, key.Channel, true, w.Manual, status, problem));
        }
        var snapshot = new RecordingSnapshot(cameras, root, _free, _files.Sum(f => f.Bytes), EstimateDays(settings, now), wanted.Count > 0 ? _storageProblem : null) { ProtectedBytes = _files.Where(f => f.Protected).Sum(f => f.Bytes), Compaction = _compactor.Status, Backfill = _backfiller.Status, ClockProblem = _clockProblem, DiskMissing = _diskMissing && wanted.Count > 0 };
        LogTransitions(Snapshot, snapshot);
        Volatile.Write(ref _snapshot, snapshot);
        try { Updated?.Invoke(snapshot); } catch (Exception ex) { AppLog.Error("Falha ao informar o estado da gravação.", ex); }
    }

    private async Task<string> UrlAsync(Device device, ushort channel, bool hd, CancellationToken ct)
    {
        var password = _password(device.Id) ?? throw new MediaException("Equipamento não encontrado no cadastro.");
        var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
        return RtspUrls.Live(new IPEndPoint(ip, _rtspPort), device.Config.Username, password, channel, hd);
    }

    private void CheckStorage(RecordingSettings settings, string root, DateTime now, bool willRecord, CancellationToken ct)
    {
        // Relógio que voltou no tempo também dispara a verificação.
        static bool Due(DateTime last, DateTime now, TimeSpan interval) => now < last || now - last >= interval;
        if (root == _checkedFolder && !Due(_spaceCheckedAt, now, _policy.SpaceCheckInterval)) return;
        try
        {
            // Antes de criar a pasta: sem o disco, ela nasceria no disco do sistema.
            var mount = _mount(root);
            if (_acceptDisk) { _acceptDisk = false; _memory.AcceptDisk(root, mount); }
            _diskMissing = _memory.DiskMissing(root, mount);
            if (_diskMissing)
            {
                _files = []; _free = null; _checkedFolder = root; _spaceCheckedAt = now; _wasLow = false;
                _backfiller.Hold = true;
                _storageProblem = "O disco das gravações não está conectado, e a gravação está parada. Ligue o disco de novo ou escolha outra pasta.";
                return;
            }
            if (willRecord) Directory.CreateDirectory(root);
            _free = _freeBytes(root);
            var low = _free is { } free && free < settings.MinFreeGb * Gb;
            // Ao cruzar o limite de espaço, limpa na hora; enquanto continuar abaixo do mínimo, tenta de novo
            // a cada CleanupInterval (5 min), e não a cada SpaceCheckInterval (1 min) varrendo tudo de novo.
            var cleanDue = root != _checkedFolder || _spaceCheckedAt == DateTime.MinValue || Due(_cleanedAt, now, _policy.CleanupInterval);
            var clean = cleanDue || (low && !_wasLow);
            _wasLow = low;
            if (clean) _files = RecordingLibrary.Scan(root, ct);
            if (_confirmClock) { _confirmClock = false; _memory.TrustClock(now); AppLog.Info("Gravação: a data do computador foi confirmada."); }
            _clockProblem = _memory.CheckClock(now, _files);
            _compactor.Hold = _clockProblem is not null;
            _backfiller.Hold = _clockProblem is not null || _diskMissing;
            if (clean)
            {
                // Com a data em dúvida, só a falta de espaço apaga: a idade de cada arquivo pode estar errada.
                var limits = settings;
                if (_clockProblem is not null) { limits = settings.Clone(); limits.RetentionDays = 0; }
                var plan = RecordingLibrary.PlanCleanup(_files, limits, now, _free, ProtectRecent(settings));
                if (plan.Count > 0)
                {
                    var (count, bytes) = RecordingLibrary.Delete(plan, out var deleted);
                    AppLog.Info($"Gravação: limpeza apagou {count} arquivo(s) antigos, {bytes / (double)Gb:0.00} GB.");
                    RecordingLibrary.RemoveEmptyDays(root, now);
                    // O índice já está em memória: tira só o que saiu, sem varrer a biblioteca inteira de novo.
                    var gone = deleted.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
                    _files = [.. _files.Where(f => !gone.Contains(f.Path))];
                    _free = _freeBytes(root);
                }
                _cleanedAt = now;
            }
            _storageProblem = _free is { } left && left < settings.MinFreeGb * Gb
                ? $"Disco quase cheio: {left / (double)Gb:0.0} GB livres, abaixo do mínimo de {settings.MinFreeGb} GB. A gravação está parada.{(_files.Any(f => f.Protected) ? $" As gravações protegidas ocupam {_files.Where(f => f.Protected).Sum(f => f.Bytes) / (double)Gb:0.0} GB." : "")}"
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _free = null;
            _wasLow = false;
            _storageProblem = $"Não foi possível usar a pasta de gravação: {ex.Message}";
        }
        _spaceCheckedAt = now; _checkedFolder = root;
    }

    /// <summary>Folga para nunca apagar o arquivo que ainda está sendo gravado.</summary>
    public static TimeSpan ProtectRecent(RecordingSettings settings) => TimeSpan.FromMinutes(Math.Max(10, settings.SegmentMinutes * 2));

    /// <summary>Quantos dias de gravação cabem ao ritmo das últimas 24 h, já contando o que existe e os limites.</summary>
    private double? EstimateDays(RecordingSettings settings, DateTime now)
    {
        var recent = _files.Where(f => f.Start > now.AddDays(-1) && f.Start <= now).ToList();
        if (_free is not { } free || recent.Count == 0) return null;
        var hours = (now - recent[0].Start).TotalHours;
        if (hours < 1) return null;
        var perDay = recent.Sum(f => f.Bytes) / hours * 24;
        if (perDay <= 0) return null;
        double capacity = Math.Max(0, free - settings.MinFreeGb * Gb) + _files.Where(f => !f.Protected).Sum(f => f.Bytes);
        if (settings.MaxGb > 0) capacity = Math.Min(capacity, settings.MaxGb * (double)Gb);
        return capacity / perDay;
    }

    private static void LogTransitions(RecordingSnapshot before, RecordingSnapshot after)
    {
        if (before.StorageProblem != after.StorageProblem)
        {
            if (after.StorageProblem is { } problem) AppLog.Error("Gravação: " + problem);
            else AppLog.Info("Gravação: a pasta de destino voltou a funcionar.");
        }
        if (before.ClockProblem is null && after.ClockProblem is { } clock) AppLog.Warn("Gravação: " + clock);
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_gate) { if (_cts.IsCancellationRequested) return; _cts.Cancel(); loop = _loop; }
        await _compactor.DisposeAsync().ConfigureAwait(false);
        await _backfiller.DisposeAsync().ConfigureAwait(false);
        if (loop is not null) await loop.ConfigureAwait(false);
        await Task.WhenAll(_entries.Values.Select(e => e.Recorder.DisposeAsync().AsTask())).ConfigureAwait(false);
        _entries.Clear();
    }
}
