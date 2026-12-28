using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media.Recording;

namespace DvrNext.App.ViewModels;

/// <summary>Uma câmera na página Gravação.</summary>
public sealed partial class RecordingRowViewModel(long device, ushort channel) : ObservableObject
{
    public long Device { get; } = device;
    public ushort Channel { get; } = channel;
    public string[] ModeOptions { get; } = ["Não gravar", "Contínua", "Agenda"];
    public string[] QualityOptions { get; } = ["HD", "SD"];
    public string[] DayOptions { get; } = ["Todos os dias", "Segunda a sexta", "Fim de semana"];
    private static readonly int[] DayMasks = [RecordingCamera.EveryDay, RecordingCamera.WorkDays, RecordingCamera.Weekend];

    [ObservableProperty] private string _deviceName = "";
    [ObservableProperty] private string _channelName = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(IsSchedule))] private int _modeIndex;
    [ObservableProperty] private int _qualityIndex;
    [ObservableProperty] private int _dayIndex;
    [ObservableProperty] private string _start = "18:00";
    [ObservableProperty] private string _end = "06:00";
    [ObservableProperty] private string _statusText = "Não grava";
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private bool _isProblem;
    public bool IsSchedule => ModeIndex == (int)RecordingMode.Schedule;

    public void Load(RecordingCamera? camera)
    {
        if (camera is null) return;
        ModeIndex = (int)camera.Mode;
        QualityIndex = camera.Hd ? 0 : 1;
        DayIndex = Math.Max(0, Array.IndexOf(DayMasks, camera.Days));
        Start = Format(camera.StartMinute);
        End = Format(camera.EndMinute);
    }

    /// <summary>Devolve null quando o horário da agenda é inválido.</summary>
    public RecordingCamera? ToCamera()
    {
        var start = ParseTime(Start); var end = ParseTime(End);
        if (IsSchedule && (start is null || end is null)) return null;
        return new RecordingCamera
        {
            Device = Device, Channel = Channel, Mode = (RecordingMode)Math.Clamp(ModeIndex, 0, 2), Hd = QualityIndex == 0,
            Days = DayMasks[Math.Clamp(DayIndex, 0, DayMasks.Length - 1)], StartMinute = start ?? 18 * 60, EndMinute = end ?? 6 * 60,
        };
    }

    public void ApplyStatus(CameraRecordingStatus? status, RecordingMode savedMode)
    {
        IsRecording = status?.Status.State == RecorderState.Recording;
        IsProblem = status?.HasProblem == true;
        StatusText = status switch
        {
            null => savedMode == RecordingMode.Schedule ? "Aguardando o horário" : "Não grava",
            { Status.State: RecorderState.Recording, Manual: true } => "Gravando (manual)",
            _ => status.Status.Message,
        };
    }

    private static string Format(int minute) => $"{minute / 60:00}:{minute % 60:00}";
    private static int? ParseTime(string text) =>
        TimeOnly.TryParseExact(text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time.Hour * 60 + time.Minute : null;
}

/// <summary>Página Gravação: escolhe câmeras, limites e pasta, e mostra o que o serviço está fazendo.</summary>
public sealed partial class RecordingViewModel : ObservableObject, IAsyncDisposable
{
    private readonly string _databasePath;
    private readonly IFilePickerService _picker;
    private readonly RecordingService _service;
    private readonly Action<string, bool> _notify;
    private readonly Func<DateTime> _now;
    private RecordingSettings _saved = new();
    private string? _confirmedCleanup;
    private bool _hadProblem;

    public RecordingViewModel(string databasePath, IFilePickerService picker, RecordingService service, Action<string, bool> notify, Func<DateTime>? now = null)
    {
        _databasePath = databasePath; _picker = picker; _service = service; _notify = notify; _now = now ?? (() => DateTime.Now);
        _service.Updated += OnServiceUpdated;
        LoadFields();
    }

    /// <summary>Pasta em uso e duração normal de cada arquivo, para a página Gravações.</summary>
    public (string Folder, TimeSpan Segment) Archive => (_saved.EffectiveFolder(), TimeSpan.FromMinutes(_saved.SegmentMinutes));

    public ObservableCollection<RecordingRowViewModel> Rows { get; } = [];
    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private string _retentionDays = "";
    [ObservableProperty] private string _maxGb = "";
    [ObservableProperty] private string _minFreeGb = "";
    [ObservableProperty] private string _compactDays = "";
    [ObservableProperty] private string _backfillDays = "0";
    [ObservableProperty] private bool _compactAnalyze = true;
    [ObservableProperty] private bool _keepInTray = true;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _backfillText = "";
    [ObservableProperty] private string _storageText = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasStorageProblem))] private string _storageProblem = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasClockProblem))] private string _clockProblem = "";
    [ObservableProperty] private bool _isDiskMissing;
    public bool HasClockProblem => ClockProblem.Length > 0;
    [ObservableProperty] private string _summary = "";
    /// <summary>Versão curta para o cabeçalho da Visualização, que é estreito.</summary>
    [ObservableProperty] private string _shortSummary = "";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _hasProblem;
    public bool HasStorageProblem => StorageProblem.Length > 0;
    public bool HasNoRows => Rows.Count == 0;
    public bool TraySupported => OperatingSystem.IsWindows();
    /// <summary>Fechar a janela deve só escondê-la: há câmera para gravar e a opção está ligada.</summary>
    public bool ShouldKeepInTray => TraySupported && _saved.KeepInTray && (IsActive || _saved.Cameras.Any(c => c.Mode != RecordingMode.Off && Rows.Any(r => r.Device == c.Device && r.Channel == c.Channel)));
    /// <summary>Algum campo ou câmera da página Gravar está diferente do que foi salvo.</summary>
    public bool HasUnsavedChanges
    {
        get
        {
            var folder = Folder.Trim().Trim('"');
            if ((folder.Length > 0 ? folder : RecordingSettings.DefaultFolder()) != _saved.EffectiveFolder()) return true;
            if (!Number(RetentionDays, 0, 3650, out var days) || days != _saved.RetentionDays) return true;
            if (!Number(MaxGb, 0, 1_000_000, out var max) || max != _saved.MaxGb) return true;
            if (!Number(MinFreeGb, RecordingSettings.MinimumFreeGbFloor, 1_000_000, out var free) || free != _saved.MinFreeGb) return true;
            if (!Number(CompactDays, 0, 3650, out var compact) || compact != _saved.CompactAfterDays) return true;
            if (!Number(BackfillDays, 0, 365, out var backfill) || backfill != _saved.BackfillDays) return true;
            if (CompactAnalyze != _saved.CompactAnalyze || KeepInTray != _saved.KeepInTray) return true;
            var saved = new Dictionary<(long Device, ushort Channel), RecordingCamera>();
            foreach (var camera in _saved.Cameras) saved[(camera.Device, camera.Channel)] = camera;
            foreach (var row in Rows)
            {
                if (row.ToCamera() is not { } camera) return true;
                if (saved.Remove((row.Device, row.Channel), out var stored))
                {
                    if (!SameCamera(camera, stored)) return true;
                }
                else if (!IsDefaultCamera(camera)) return true;
            }
            return false;
        }
    }
    /// <summary>Mensagem da página: validação/salvamento na frente do aviso de mudanças não salvas.</summary>
    public string Notice => Message.Length > 0 ? Message : HasUnsavedChanges ? "Há mudanças que ainda não foram salvas." : "";

    public void Initialize(RecordingSettings settings, IReadOnlyList<Device> devices)
    {
        devices = Recordable(devices);
        _saved = settings;
        LoadFields();
        SyncRows(devices);
        _service.Apply(_saved, devices);
        OnPropertyChanged(nameof(ShouldKeepInTray));
        RaiseUnsavedChanged(false);
    }

    public void UpdateDevices(IReadOnlyList<Device> devices)
    {
        devices = Recordable(devices);
        SyncRows(devices);
        _service.UpdateDevices(devices);
        OnPropertyChanged(nameof(ShouldKeepInTray));
    }

    /// <summary>Câmeras vistas por um servidor DvrNext já são gravadas por ele.</summary>
    private static List<Device> Recordable(IReadOnlyList<Device> devices) => [.. devices.Where(d => !d.Config.IsServer)];

    public void DeviceChanged(long device) => _service.RestartDevice(device);

    /// <summary>Esquece as câmeras do equipamento excluído. Os vídeos ficam.</summary>
    public async Task DeviceDeleted(long device)
    {
        if (_saved.Cameras.RemoveAll(c => c.Device == device) == 0) return;
        var snapshot = _saved.Clone();
        _service.ApplySettings(_saved);
        try { await Task.Run(() => Persist(snapshot)); }
        catch (Exception ex) { AppLog.Warn("Não foi possível atualizar a configuração de gravação.", ex); }
        RaiseUnsavedChanged(false);
    }

    private void LoadFields()
    {
        Folder = _saved.EffectiveFolder();
        RetentionDays = _saved.RetentionDays.ToString(CultureInfo.InvariantCulture);
        MaxGb = _saved.MaxGb.ToString(CultureInfo.InvariantCulture);
        MinFreeGb = _saved.MinFreeGb.ToString(CultureInfo.InvariantCulture);
        CompactDays = _saved.CompactAfterDays.ToString(CultureInfo.InvariantCulture);
        BackfillDays = _saved.BackfillDays.ToString(CultureInfo.InvariantCulture);
        CompactAnalyze = _saved.CompactAnalyze;
        KeepInTray = _saved.KeepInTray;
    }

    /// <summary>Atualiza a lista preservando edições ainda não salvas.</summary>
    private void SyncRows(IReadOnlyList<Device> devices)
    {
        var previous = Rows.ToDictionary(r => (r.Device, r.Channel));
        Rows.Clear();
        foreach (var device in devices)
            foreach (var channel in device.Config.Channels)
            {
                if (!previous.TryGetValue((device.Id, channel.Number), out var row))
                {
                    row = new RecordingRowViewModel(device.Id, channel.Number);
                    row.Load(SavedCamera(device.Id, channel.Number));
                    row.PropertyChanged += OnRowPropertyChanged;
                }
                row.DeviceName = device.Config.Name; row.ChannelName = channel.Name;
                Rows.Add(row);
            }
        ApplySnapshot(_service.Snapshot);
        OnPropertyChanged(nameof(HasNoRows));
        RaiseUnsavedChanged(false);
    }

    private RecordingCamera? SavedCamera(long device, ushort channel) => _saved.Cameras.FirstOrDefault(c => c.Device == device && c.Channel == channel);

    private void OnServiceUpdated(RecordingSnapshot snapshot) => UiDispatch.Post(() => ApplySnapshot(snapshot));

    private void ApplySnapshot(RecordingSnapshot snapshot)
    {
        foreach (var row in Rows)
            row.ApplyStatus(snapshot.Find(row.Device, row.Channel), SavedCamera(row.Device, row.Channel)?.Mode ?? RecordingMode.Off);
        IsActive = snapshot.Wanted > 0;
        HasProblem = snapshot.HasProblem;
        Summary = snapshot.Wanted == 0 ? "Nenhuma câmera gravando" : $"Gravando {snapshot.Recording} de {snapshot.Wanted}";
        ShortSummary = $"REC {snapshot.Recording}/{snapshot.Wanted}";
        StorageProblem = snapshot.StorageProblem ?? "";
        IsDiskMissing = snapshot.DiskMissing;
        var clockWasFine = !HasClockProblem;
        ClockProblem = snapshot.ClockProblem ?? "";
        if (clockWasFine && HasClockProblem) _notify(ClockProblem, true);
        const double gb = 1024d * 1024 * 1024;
        var parts = new List<string> { $"{snapshot.UsedBytes / gb:0.0} GB gravados" };
        if (snapshot.FreeBytes is { } free) parts.Add($"{free / gb:0.0} GB livres no disco");
        if (snapshot.Compaction.Files > 0) parts.Add($"{snapshot.Compaction.SavedBytes / gb:0.0} GB economizados na compactação desde a abertura");
        if (snapshot.RemainingDays is { } days) parts.Add($"cabem cerca de {days:0.#} dias neste ritmo");
        StorageText = string.Join(" · ", parts);
        BackfillText = snapshot.Backfill.Message.Length > 0 ? snapshot.Backfill.Message : _saved.BackfillDays > 0 ? "Procurando falhas…" : "Desligado.";
        if (snapshot.HasProblem != _hadProblem)
        {
            _hadProblem = snapshot.HasProblem;
            var failing = snapshot.Cameras.FirstOrDefault(c => c.HasProblem);
            var name = Rows.FirstOrDefault(r => failing is not null && r.Device == failing.Device && r.Channel == failing.Channel) is { } row ? $"{row.DeviceName} · {row.ChannelName}: " : "";
            if (_hadProblem)
            {
                var text = snapshot.StorageProblem ?? $"{name}{failing?.Status.Message}";
                AppLog.Warn("Gravação com problema. " + text);
                _notify("Gravação com problema. " + text, true);
            }
            else if (snapshot.Wanted > 0) { AppLog.Info("Gravação normalizada."); _notify("Gravação normalizada.", false); }
        }
    }

    public bool IsManual(long device, ushort channel) => _service.IsManual(device, channel);
    /// <summary>A câmera já grava por configuração (contínua ou agenda no horário), sem depender do menu.</summary>
    public bool IsAutomatic(long device, ushort channel) => SavedCamera(device, channel)?.ShouldRecord(_now()) == true;

    public void ToggleManual(long device, ushort channel)
    {
        var on = !_service.IsManual(device, channel);
        _service.SetManual(device, channel, on);
        _notify(on ? "Gravação manual iniciada no PC. Ela para ao clicar de novo ou ao encerrar o DvrNext." : "Gravação manual encerrada.", false);
    }

    [RelayCommand] private void ConfirmClock() { ClockProblem = ""; _service.ConfirmClock(); }
    [RelayCommand] private void AcceptDisk() => _service.AcceptDisk();

    [RelayCommand]
    private void BackfillNow()
    {
        if (_saved.BackfillDays <= 0) { Message = "Ative “Completar falhas do DVR (dias)” e salve para completar falhas."; return; }
        Message = "";
        _service.BackfillNow();
    }

    [RelayCommand]
    private void RecordAll() { foreach (var row in Rows) row.ModeIndex = (int)RecordingMode.Continuous; }

    [RelayCommand]
    private void RecordNone() { foreach (var row in Rows) row.ModeIndex = (int)RecordingMode.Off; }

    [RelayCommand]
    private async Task ChooseFolderAsync()
    {
        try { if (await _picker.PickFolderAsync(Folder) is { Length: > 0 } picked) Folder = picked; }
        catch (Exception ex) { Message = $"Não foi possível escolher a pasta: {ex.Message}"; }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            var folder = _saved.EffectiveFolder();
            if (!Directory.Exists(folder)) { Message = "A pasta será criada quando a primeira gravação começar."; return; }
            _picker.OpenFolder(folder);
        }
        catch (Exception ex) { Message = $"Não foi possível abrir a pasta: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (BuildSettings() is not { } next) return;
        try
        {
            // Limites menores podem apagar vídeo na hora: avisa e pede um segundo clique com os mesmos valores.
            var plan = await Task.Run(() =>
            {
                var folder = next.EffectiveFolder();
                return Directory.Exists(folder)
                    ? RecordingLibrary.PlanCleanup(RecordingLibrary.Scan(folder), next, _now(), RecordingLibrary.FreeBytes(folder), RecordingService.ProtectRecent(next))
                    : [];
            });
            var key = $"{next.Folder}|{next.RetentionDays}|{next.MaxGb}|{next.MinFreeGb}|{next.CompactAfterDays}";
            if (next.CompactAfterDays > 0 && (_saved.CompactAfterDays == 0 || next.CompactAfterDays < _saved.CompactAfterDays) && _confirmedCleanup != key)
            {
                _confirmedCleanup = key;
                var cleanup = plan.Count > 0 && LimitsChanged(next) ? $"Com esses limites, {plan.Count} arquivo(s) antigos serão apagados para sempre. " : "";
                Message = $"{cleanup}Gravações com mais de {next.CompactAfterDays} dia(s) ficarão sem o vídeo dos momentos parados, só com fotos, e isso não tem volta. Clique em Salvar de novo para confirmar.";
                return;
            }
            if (plan.Count > 0 && LimitsChanged(next) && _confirmedCleanup != key)
            {
                _confirmedCleanup = key;
                Message = $"Com esses limites, {plan.Count} arquivo(s) antigos ({plan.Sum(f => f.Bytes) / (1024d * 1024 * 1024):0.0} GB) serão apagados para sempre. Clique em Salvar de novo para confirmar.";
                return;
            }
            _confirmedCleanup = null;
            await Task.Run(() => Persist(next));
            _saved = next;
            ApplySaved();
            Message = next.Cameras.Any(c => c.Mode != RecordingMode.Off) ? "Gravação salva." : "Salvo. Nenhuma câmera está marcada para gravar.";
        }
        catch (Exception ex) { Message = $"Não foi possível salvar a gravação: {ex.Message}"; AppLog.Warn("Não foi possível salvar a gravação.", ex); }
    }

    private bool LimitsChanged(RecordingSettings next) =>
        next.EffectiveFolder() != _saved.EffectiveFolder() || next.RetentionDays != _saved.RetentionDays || next.MaxGb != _saved.MaxGb || next.MinFreeGb != _saved.MinFreeGb;

    private void ApplySaved()
    {
        LoadFields();
        _service.ApplySettings(_saved);
        ApplySnapshot(_service.Snapshot);
        OnPropertyChanged(nameof(ShouldKeepInTray));
        RaiseUnsavedChanged(false);
    }

    private RecordingSettings? BuildSettings()
    {
        var folder = Folder.Trim().Trim('"');
        if (folder.Length > 0 && !Path.IsPathFullyQualified(folder)) { Message = "Informe o caminho completo da pasta."; return null; }
        if (!Number(RetentionDays, 0, 3650, out var days)) { Message = "Dias para manter: use um número de 0 a 3650."; return null; }
        if (!Number(MaxGb, 0, 1_000_000, out var maximum)) { Message = "Tamanho máximo: use um número em GB, ou 0 para não limitar."; return null; }
        if (!Number(MinFreeGb, RecordingSettings.MinimumFreeGbFloor, 1_000_000, out var free)) { Message = $"Espaço livre mínimo: use {RecordingSettings.MinimumFreeGbFloor} GB ou mais."; return null; }
        if (!Number(CompactDays, 0, 3650, out var compact)) { Message = "Compactar depois de: use um número de 0 a 3650 dias."; return null; }
        if (!Number(BackfillDays, 0, 365, out var backfill)) { Message = "Completar falhas do DVR: use um número de 0 a 365 dias."; return null; }
        var next = _saved.Clone();
        next.CompactAfterDays = compact; next.CompactAnalyze = CompactAnalyze;
        next.BackfillDays = backfill;
        next.Folder = folder == RecordingSettings.DefaultFolder() ? "" : folder;
        next.RetentionDays = days; next.MaxGb = maximum; next.MinFreeGb = free; next.KeepInTray = KeepInTray;
        foreach (var row in Rows)
        {
            if (row.ToCamera() is not { } camera) { Message = $"{row.DeviceName} · {row.ChannelName}: use horários no formato 18:00."; return null; }
            next.Cameras.RemoveAll(c => c.Device == row.Device && c.Channel == row.Channel);
            next.Cameras.Add(camera);
        }
        next.Normalize();
        return next;
    }

    private static bool Number(string text, int minimum, int maximum, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= minimum && value <= maximum;

    private static bool SameCamera(RecordingCamera current, RecordingCamera saved) =>
        current.Mode == saved.Mode && current.Hd == saved.Hd && current.Days == saved.Days
        && current.StartMinute == saved.StartMinute && current.EndMinute == saved.EndMinute;

    private static bool IsDefaultCamera(RecordingCamera camera) =>
        camera.Mode == RecordingMode.Off && camera.Hd && camera.Days == RecordingCamera.EveryDay
        && camera.StartMinute == 18 * 60 && camera.EndMinute == 6 * 60;

    partial void OnFolderChanged(string value) => OnEditableFieldChanged();
    partial void OnRetentionDaysChanged(string value) => OnEditableFieldChanged();
    partial void OnMaxGbChanged(string value) => OnEditableFieldChanged();
    partial void OnMinFreeGbChanged(string value) => OnEditableFieldChanged();
    partial void OnCompactDaysChanged(string value) => OnEditableFieldChanged();
    partial void OnBackfillDaysChanged(string value) => OnEditableFieldChanged();
    partial void OnCompactAnalyzeChanged(bool value) => OnEditableFieldChanged();
    partial void OnKeepInTrayChanged(bool value) => OnEditableFieldChanged();
    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(Notice));

    private void OnEditableFieldChanged() => RaiseUnsavedChanged(true);

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(RecordingRowViewModel.ModeIndex) or nameof(RecordingRowViewModel.QualityIndex)
            or nameof(RecordingRowViewModel.DayIndex) or nameof(RecordingRowViewModel.Start) or nameof(RecordingRowViewModel.End))) return;
        OnEditableFieldChanged();
    }

    private void RaiseUnsavedChanged(bool clearMessage)
    {
        if (clearMessage && Message.Length > 0) Message = "";
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(Notice));
    }

    private void Persist(RecordingSettings settings)
    {
        using var store = DvrNextStore.Open(_databasePath);
        store.SetSetting(RecordingSettings.StoreKey, settings.Serialize());
    }

    public async ValueTask DisposeAsync()
    {
        _service.Updated -= OnServiceUpdated;
        await _service.DisposeAsync().ConfigureAwait(false);
    }
}
