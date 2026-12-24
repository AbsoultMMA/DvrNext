using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App.ViewModels;

/// <summary>Estado principal da janela: cadastro, navegação, mosaico ao vivo, preferências e diálogos.</summary>
public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    public const string Version = "0.34.0";
    private readonly AppOptions _options;
    private readonly IFilePickerService _filePicker;
    private readonly StartupService _startup;
    private readonly DeviceSessionManager _manager;
    private readonly SleepInhibitor _sleepInhibitor;
    private readonly LiveStreamPolicy _livePolicy;
    private readonly SortedSet<int> _heldSlots = [];
    private CancellationTokenSource? _minimizedCts;
    private bool _windowMinimized;
    private bool _liveSuspended;
    private readonly string _executablePath;
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    private readonly string? _mediaError;
    private readonly IChannelProbe _channelProbe;
    private readonly CameraPhotoService _photoService;
    private CancellationTokenSource? _photoMessageCts;
    internal static TimeSpan PhotoMessageDuration { get; set; } = TimeSpan.FromSeconds(3);
    private readonly object _scanGate = new();
    private readonly Dictionary<long, ChannelScanState> _channelScans = [];
    private readonly Dictionary<(long Device, ushort Channel), ChannelProbeResult> _channelHealth = [];
    private const int ScanConcurrency = 4;
    private sealed class ChannelScanState
    {
        public CancellationTokenSource Cts { get; set; } = new();
        public int Total;
        public int Done;
        public int Ok;
        public int Failed;
        public bool Running;
    }
    private List<Device> _allDevices = [];
    private readonly Dictionary<long, (DeviceConnectionState State, string Message)> _states = [];
    private readonly Dictionary<long, IReadOnlyList<Channel>> _discovered = [];
    private Preferences _preferences = new();
    private (long DeviceId, int Limit)? _pendingBulk;
    private bool _gpuEnabled;
    private DateTime _lastSummaryAt;
    private readonly MosaicSlot[] _slotStates = Enumerable.Range(0, Layouts.Capacity).Select(_ => new MosaicSlot()).ToArray();

    public ObservableCollection<DeviceRowViewModel> Devices { get; } = [];
    public ObservableCollection<LayoutPresetViewModel> LayoutPresets { get; } = [];
    public ObservableCollection<LiveSlotViewModel> Slots { get; } = [];
    public PlaybackViewModel Playback { get; }
    public DeviceFormViewModel DeviceDialog { get; }
    public ImportDialogViewModel ImportDialog { get; }

    [ObservableProperty] private string _page = "view";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _busy = true;
    [ObservableProperty] private string _status = "Carregando cadastro local…";
    [ObservableProperty] private string _total = "0 dispositivos";
    [ObservableProperty] private int _selectedIndex = -1;
    [ObservableProperty] private bool _treeExpanded = true;
    [ObservableProperty] private string _connectionMessage = "Selecione um dispositivo para conectar.";

    [ObservableProperty] private int _globalQualityIndex;
    [ObservableProperty] private string _liveSummary = "Nenhum canal ao vivo";
    [ObservableProperty] private string _selectedStreamState = "Livre";
    [ObservableProperty] private string _selectedStreamTitle = "Nenhum canal selecionado";
    [ObservableProperty] private string _selectedStreamTechnical = "";
    [ObservableProperty] private bool _isSelectedStreamLive;
    [ObservableProperty] private double _panelWidth = 224;
    [ObservableProperty] private bool _isPanelVisible = true;
    [ObservableProperty] private bool _isTvMode;
    [ObservableProperty] private int _customColumns = 3;
    [ObservableProperty] private int _customRows = 3;
    [ObservableProperty] private int _layoutIndex = 1;
    [ObservableProperty] private int _selectedSlot;
    [ObservableProperty] private bool _tileExpanded;
    [ObservableProperty] private bool _isLayoutChooserOpen;

    [ObservableProperty] private bool _optionRestore = true;
    [ObservableProperty] private bool _optionStartup;
    [ObservableProperty] private bool _optionAutoReopen;
    [ObservableProperty] private bool _optionPreventSleep = true;
    [ObservableProperty] private bool _optionGpu = true;
    [ObservableProperty] private bool _optionShowCameraName = true;
    [ObservableProperty] private int _optionThemeIndex;
    [ObservableProperty] private bool _startupSupported;
    [ObservableProperty] private string _optionsMessage = "";
    [ObservableProperty] private bool _deleteDialogOpen;
    [ObservableProperty] private string _photoMessage = "";
    [ObservableProperty] private bool _isPhotoMessageVisible;
    [ObservableProperty] private bool _isPhotoMessageError;

    public bool IsInitialized { get; private set; }
    public string? InitializationError { get; private set; }
    public string AppVersion => "v" + Version;
    public IReadOnlyList<string> QualityOptions { get; } = ["SD", "HD", "HD+", "Auto"];
    public IReadOnlyList<string> ThemeOptions { get; } = ["Sistema", "Claro", "Escuro"];
    public string EffectiveTheme => NormalizeTheme(_options.Theme ?? _preferences.Theme);

    public bool IsViewPage => Page == "view";
    public bool IsPlaybackPage => Page == "playback";
    public bool IsDevicesPage => Page == "devices";
    public bool IsOptionsPage => Page == "options";
    public bool HasNoDevices => Devices.Count == 0;
    public bool HasSelectedDevice => SelectedRow is not null;
    public bool IsSelectedDeviceScanning
    {
        get
        {
            if (SelectedRow is not { } row) return false;
            lock (_scanGate) return _channelScans.TryGetValue(row.Id, out var scan) && scan.Running;
        }
    }
    public string ChannelScanButtonText => IsSelectedDeviceScanning ? "Parar verificação" : "Verificar canais";
    public bool CanScanChannels => !Busy && SelectedRow is not null;
    public string ChannelScanSummary => BuildChannelScanSummary();
    public DeviceRowViewModel? SelectedRow => SelectedIndex >= 0 && SelectedIndex < Devices.Count ? Devices[SelectedIndex] : null;
    public string SelectedName => SelectedRow?.Name ?? "";
    public string SelectedManufacturer => SelectedRow is { } row ? (row.Device.Config.Manufacturer == Manufacturer.Dahua ? "Intelbras / Dahua" : "Jufeng / Xiongmai") : "";
    public bool IsCustomLayout => LayoutIndex == Layouts.CustomPreset;
    public int LayoutSize => IsCustomLayout ? Layouts.CustomCount(CustomColumns, CustomRows) : Layouts.Counts[Math.Clamp(LayoutIndex, 0, Layouts.Counts.Length - 1)];
    public int ActiveVideos => Slots.Count(s => s.IsAssigned && s.Index < LayoutSize);
    public LiveSlotViewModel SelectedStream => Slots[Math.Clamp(SelectedSlot, 0, Slots.Count - 1)];
    public bool CanCloseSelected => SelectedSlot >= 0 && SelectedSlot < Layouts.Capacity && Slots[SelectedSlot].IsAssigned;
    public bool CanStopAll => ActiveVideos > 0;
    public string ExpandButtonText => TileExpanded ? "Mosaico" : "Ampliar";
    public LayoutPresetViewModel CurrentLayout => LayoutPresets[Math.Clamp(LayoutIndex, 0, LayoutPresets.Count - 1)];
    public IReadOnlyList<TileRect> CurrentLayoutCells => IsCustomLayout ? Layouts.CustomRectangles(CustomColumns, CustomRows) : CurrentLayout.Cells;
    public IReadOnlyList<TileRect> CustomLayoutCells => Layouts.CustomRectangles(CustomColumns, CustomRows);
    public bool CanDecreaseColumns => CustomColumns > 1;
    public bool CanIncreaseColumns => CustomColumns < 8;
    public bool CanDecreaseRows => CustomRows > 1;
    public bool CanIncreaseRows => CustomRows < 8;
    public string PanelToggleGlyph => IsPanelVisible ? "◧" : "◨";
    public bool CanEditSelected => !Busy && SelectedRow is not null;
    public string DeleteConfirmationText => $"Excluir “{SelectedName}” do cadastro? Os vídeos deste dispositivo serão encerrados.";
    public string VersionNote => _mediaError is null ? "" : "Mídia indisponível: " + _mediaError;
    public string StartupTitle => "Iniciar com o sistema";
    public string StartupDescription => OperatingSystem.IsWindows()
        ? "Abre o DvrNext ao entrar neste usuário do Windows."
        : OperatingSystem.IsMacOS()
            ? "Adiciona um LaunchAgent para abrir o DvrNext ao entrar no macOS."
            : "Adiciona o DvrNext à inicialização automática da sessão (autostart XDG).";
    public string GpuDescription => OperatingSystem.IsWindows()
        ? "Usa D3D11VA no FFmpeg para decodificar H.264/H.265. Se indisponível, usa CPU."
        : "Usa aceleração VAAPI/CUDA/QSV (Linux) ou VideoToolbox (macOS) no FFmpeg, com fallback para CPU. DVRNEXT_HWACCEL=auto|vaapi|cuda|qsv|none.";
    public string CredentialNote => OperatingSystem.IsWindows()
        ? "O cadastro fica salvo localmente em SQLite; as senhas usam a proteção do Windows (DPAPI)."
        : "O cadastro fica salvo localmente em SQLite; as senhas usam AES-256-GCM com uma chave local restrita ao usuário.";

    /// <summary>Perfil escolhido no seletor (índice do ComboBox, não o índice persistido).</summary>
    private QualityMode RequestedQuality => GlobalQualityIndex switch
    {
        1 => QualityMode.Hd,
        2 => QualityMode.HdFull,
        3 => QualityMode.Auto,
        _ => QualityMode.Sd,
    };

    private QualityMode EffectiveQuality => RequestedQuality.Resolve(LayoutSize);

    private static double ClampPanelWidth(double width) => double.IsFinite(width) ? Math.Clamp(width, 160, 460) : 224;

    public MainWindowViewModel(AppOptions options, IFilePickerService filePicker, StartupService? startup = null, IChannelProbe? channelProbe = null, CameraPhotoService? photoService = null, LiveStreamPolicy? livePolicy = null, ISleepInhibitorBackend? sleepBackend = null)
    {
        _options = options;
        _filePicker = filePicker;
        _startup = startup ?? new StartupService();
        _photoService = photoService ?? new CameraPhotoService(new PngPhotoWriter());
        _manager = new DeviceSessionManager(GetPassword);
        _sleepInhibitor = new SleepInhibitor(sleepBackend);
        _livePolicy = livePolicy ?? LiveStreamPolicy.Default;
        _manager.StateChanged += OnManagerStateChanged;
        _manager.ChannelsDiscovered += OnManagerChannelsDiscovered;
        try { _ffmpegPath = FfmpegLocator.FindFfmpeg(); _ffprobePath = FfmpegLocator.FindFfprobe(); }
        catch (Exception ex) { _mediaError = ex.Message; _ffmpegPath = ""; _ffprobePath = ""; AppLog.Warn("Não foi possível localizar FFmpeg/ffprobe.", ex); }
        _executablePath = ResolveExecutablePath();
        _channelProbe = channelProbe ?? new RtspChannelProbe(GetPassword, () => _ffmpegPath, options.RtspPort);
        for (var i = 0; i < Layouts.Counts.Length; i++) LayoutPresets.Add(new LayoutPresetViewModel(i, ChooseLayout));
        LayoutPresets[1].IsSelected = true;
        var context = new LiveStreamContext(_manager, GetPassword, () => _ffmpegPath, () => _gpuEnabled, _options.RtspPort, livePolicy, IsChannelRegistered);
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            var slot = new LiveSlotViewModel(i, context);
            slot.PictureAvailable += OnSlotPictureAvailable;
            slot.PropertyChanged += OnSlotPropertyChanged;
            Slots.Add(slot);
        }
        DeviceDialog = new DeviceFormViewModel(this);
        ImportDialog = new ImportDialogViewModel(this);
        Playback = new PlaybackViewModel(GetPassword, _ffmpegPath, _ffprobePath, (name, path) => _filePicker.PickSaveMp4Async(name, path), () => _gpuEnabled, _options.RtspPort);
        UpdateVisibility();
        UpdateSelection();
        UpdateSelectedStreamStatus();
        if (_options.TvMode) IsTvMode = true;
    }

    /// <summary>Prefere o apphost ao lado do assembly quando o app foi iniciado como `dotnet DvrNext.dll`.</summary>
    private static string ResolveExecutablePath()
    {
        var process = Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0];
        if (Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var apphost = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DvrNext.exe" : "DvrNext");
            if (File.Exists(apphost)) return apphost;
        }
        return process;
    }

    public async Task InitializeAsync()
    {
        try
        {
            var loaded = await Task.Run(LoadInitial);
            _preferences = loaded.Preferences;
            _allDevices = loaded.Devices;
            _gpuEnabled = _preferences.Gpu;
            PanelWidth = ClampPanelWidth(_preferences.View.PanelWidth);
            IsPanelVisible = _preferences.View.PanelVisible;
            CustomColumns = Math.Clamp(_preferences.View.CustomColumns, 1, 8);
            CustomRows = Math.Clamp(_preferences.View.CustomRows, 1, 8);
            OptionRestore = _preferences.Restore;
            OptionAutoReopen = _preferences.AutoReopen;
            OptionPreventSleep = _preferences.PreventSleep;
            OptionGpu = _preferences.Gpu;
            OptionShowCameraName = _preferences.View.ShowCameraName;
            ApplyCameraNameOption();
            OptionThemeIndex = ThemeIndex(_preferences.Theme);
            ApplyTheme();
            StartupSupported = _startup.IsSupported;
            OptionStartup = StartupSupported && TryStartupEnabled();
            Status = loaded.Status;
            RefreshDevices(null);
            Playback.UpdateDevices(_allDevices);
            if (_preferences.Restore && !_options.SkipRestore) RestoreView(_preferences.View);
            UpdateSleepInhibition();
            Busy = false;
        }
        catch (Exception ex)
        {
            InitializationError = ex.Message;
            Status = $"Não foi possível abrir o cadastro local: {ex.Message}";
            AppLog.Error("Não foi possível inicializar o cadastro local.", ex);
            Busy = false;
        }
        finally { IsInitialized = true; }
    }

    private (Preferences Preferences, List<Device> Devices, string Status) LoadInitial()
    {
        using var store = DvrNextStore.Open(_options.DatabasePath);
        Preferences preferences;
        var status = "Cadastro local pronto.";
        try { preferences = Preferences.Parse(store.GetSetting("preferences")); }
        catch (Exception ex) { preferences = new Preferences(); status = "As preferências salvas são inválidas; usando os padrões."; AppLog.Warn("As preferências salvas são inválidas; usando os padrões.", ex); }
        return (preferences, store.List(), status);
    }

    private bool TryStartupEnabled()
    {
        try { return _startup.IsEnabled(_executablePath, _options.DatabasePath); }
        catch (Exception ex) { AppLog.Warn("Não foi possível consultar a inicialização automática.", ex); return false; }
    }

    public string? GetPassword(long id)
    {
        using var store = DvrNextStore.Open(_options.DatabasePath);
        return store.Password(id);
    }

    public Device? FindDevice(long id) => _allDevices.FirstOrDefault(d => d.Id == id);
    private bool IsChannelRegistered(long id, ushort channel) =>
        _allDevices.Any(d => d.Id == id && d.Config.Channels.Any(c => c.Number == channel));

    // ---------- Cadastro / dispositivos ----------

    public void RefreshDevices(long? selectId)
    {
        var query = Search.Trim();
        var filtered = _allDevices.Where(d => query.Length == 0 ||
            d.Config.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            d.Config.Address.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (d.Config.Serial?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        var wanted = selectId ?? SelectedRow?.Id;
        Devices.Clear();
        for (var i = 0; i < filtered.Count; i++)
        {
            var row = new DeviceRowViewModel(filtered[i], i, showSerialInEndpoint: true);
            if (_states.TryGetValue(row.Id, out var state)) row.ApplyState(state.State, state.Message);
            foreach (var channel in row.Channels)
            {
                ChannelProbeResult? result = null;
                bool scanning;
                lock (_scanGate)
                {
                    _channelHealth.TryGetValue((row.Id, channel.Number), out result);
                    scanning = _channelScans.TryGetValue(row.Id, out var scan) && scan.Running;
                }
                if (result is not null) channel.ApplyResult(result);
                else if (scanning) channel.SetChecking();
            }
            Devices.Add(row);
        }
        var index = wanted is { } id ? Devices.ToList().FindIndex(r => r.Id == id) : -1;
        if (index < 0 && Devices.Count > 0) index = 0;
        SelectedIndex = index;
        Total = $"{_allDevices.Count} dispositivos · {_allDevices.Sum(d => d.Config.Channels.Count)} canais";
        OnPropertyChanged(nameof(HasNoDevices));
        RaiseChannelScanUi();
        UpdateRowsSelection();
        RaiseSelectionChanged();
    }

    private void UpdateRowsSelection()
    {
        for (var i = 0; i < Devices.Count; i++)
        {
            var row = Devices[i];
            var selected = i == SelectedIndex;
            row.IsSelected = selected;
            row.IsExpanded = selected && TreeExpanded;
        }
        if (SelectedRow is { } selectedRow && _states.TryGetValue(selectedRow.Id, out var state)) ConnectionMessage = state.Message;
        else ConnectionMessage = "Selecione um dispositivo para conectar.";
    }

    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedRow));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedManufacturer));
        OnPropertyChanged(nameof(DeleteConfirmationText));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(HasSelectedDevice));
        RaiseChannelScanUi();
    }

    private void RaiseChannelScanUi()
    {
        OnPropertyChanged(nameof(IsSelectedDeviceScanning));
        OnPropertyChanged(nameof(ChannelScanButtonText));
        OnPropertyChanged(nameof(CanScanChannels));
        OnPropertyChanged(nameof(ChannelScanSummary));
    }

    partial void OnSelectedIndexChanged(int value)
    {
        UpdateRowsSelection();
        RaiseSelectionChanged();
    }

    partial void OnTreeExpandedChanged(bool value) => UpdateRowsSelection();

    partial void OnSearchChanged(string value) => RefreshDevices(SelectedRow?.Id);

    partial void OnBusyChanged(bool value) { DeviceDialog.RefreshCommands(); OnPropertyChanged(nameof(CanEditSelected)); OnPropertyChanged(nameof(CanScanChannels)); }

    public void OnSidebarDeviceClicked(DeviceRowViewModel row)
    {
        var index = Devices.IndexOf(row);
        if (index < 0) return;
        SelectedIndex = index;
        TreeExpanded = true;
        UpdateRowsSelection();
        RaiseSelectionChanged();
        _ = OpenDeviceAsync(row);
    }

    public void OnSidebarChevronClicked(DeviceRowViewModel row)
    {
        var index = Devices.IndexOf(row);
        if (index < 0) return;
        if (SelectedIndex == index) TreeExpanded = !TreeExpanded;
        else { SelectedIndex = index; TreeExpanded = true; UpdateRowsSelection(); RaiseSelectionChanged(); }
    }

    public void OnSidebarChannelClicked(DeviceRowViewModel row, SidebarChannelViewModel channel)
    {
        PlaceSidebarChannel(row, channel, SelectedSlot);
    }

    /// <summary>Coloca o canal arrastado no tile de destino e o seleciona, substituindo o canal atual.</summary>
    public void DropSidebarChannel(DeviceRowViewModel row, SidebarChannelViewModel channel, int targetSlot)
    {
        PlaceSidebarChannel(row, channel, targetSlot);
    }

    private void PlaceSidebarChannel(DeviceRowViewModel row, SidebarChannelViewModel channel, int targetSlot)
    {
        if (targetSlot is < 0 or >= Layouts.Capacity || !row.Channels.Contains(channel)) return;
        var index = Devices.IndexOf(row);
        if (index >= 0 && SelectedIndex != index) { SelectedIndex = index; TreeExpanded = true; UpdateRowsSelection(); RaiseSelectionChanged(); }
        SelectSlot(targetSlot);
        AssignSlot(row.Device, channel.Number, targetSlot);
    }

    public void OnDeviceRowClicked(DeviceRowViewModel row)
    {
        var index = Devices.IndexOf(row);
        if (index >= 0) SelectedIndex = index;
    }

    public void OnDeviceRowDoubleClicked(DeviceRowViewModel row)
    {
        OnDeviceRowClicked(row);
        EditSelected();
    }

    private async Task OpenDeviceAsync(DeviceRowViewModel row)
    {
        if (row.State == DeviceConnectionState.Online || (_states.TryGetValue(row.Id, out var known) && known.State == DeviceConnectionState.Online))
        {
            var channels = _discovered.TryGetValue(row.Id, out var live) && live.Count > 0 ? live : row.Device.Config.Channels;
            _pendingBulk = null;
            if (HasSlotsForDevice(row.Id)) ResumeStoppedSlotsForDevice(row.Id);
            else FillLayout(row.Device, channels, LayoutSize);
            if (channels.Count > 0) await StartChannelScanAsync(row.Id, channels, LayoutSize);
            return;
        }
        _pendingBulk = (row.Id, LayoutSize);
        _manager.Connect(row.Device, userInitiated: true);
        await Task.CompletedTask;
    }

    // ---------- Auto-detecção e verificação dos canais ----------

    private string BuildChannelScanSummary()
    {
        if (SelectedRow is not { } row) return "Selecione um dispositivo e clique em Verificar canais.";
        var total = row.Channels.Count;
        if (total == 0) return "Nenhum canal cadastrado/detectado.";
        ChannelScanState? scan;
        lock (_scanGate) _channelScans.TryGetValue(row.Id, out scan);
        if (scan is not null && scan.Running)
        {
            lock (scan)
            {
                var suffix = scan.Failed > 0 ? $" · {scan.Failed} com falha" : "";
                return $"Verificando canais: {scan.Done} de {scan.Total} testados · {scan.Ok} ok{suffix}";
            }
        }
        var ok = 0;
        var checkedCount = 0;
        lock (_scanGate)
        {
            foreach (var channel in row.Channels)
            {
                if (!_channelHealth.TryGetValue((row.Id, channel.Number), out var result)) continue;
                checkedCount++;
                if (result.Ok) ok++;
            }
        }
        if (checkedCount == total)
        {
            var failed = total - ok;
            return failed == 0 ? $"Todos os {total} canais funcionando." : $"{ok} de {total} canais funcionando · {failed} sem vídeo.";
        }
        return checkedCount > 0
            ? $"{ok} de {checkedCount} canais funcionando · verificação incompleta."
            : $"{total} canais detectados · aguardando verificação.";
    }

    private DeviceRowViewModel? FindRow(long id) => Devices.FirstOrDefault(r => r.Id == id);

    private void ApplyChannelHealth(long deviceId, ushort channelNumber, ChannelProbeResult result)
    {
        var row = FindRow(deviceId);
        row?.Channels.FirstOrDefault(c => c.Number == channelNumber)?.ApplyResult(result);
    }

    private void CancelChannelScan(long deviceId)
    {
        ChannelScanState? state;
        lock (_scanGate)
        {
            if (!_channelScans.TryGetValue(deviceId, out state) || !state.Running) return;
            state.Running = false;
        }
        try { state.Cts.Cancel(); } catch { }
        RaiseChannelScanUi();
    }

    private void CancelAllChannelScans()
    {
        ChannelScanState[] states;
        lock (_scanGate)
        {
            states = [.. _channelScans.Values];
            foreach (var state in states) state.Running = false;
            _channelScans.Clear();
        }
        foreach (var state in states)
        {
            try { state.Cts.Cancel(); } catch { }
        }
    }

    private void ClearChannelHealth(long deviceId)
    {
        lock (_scanGate)
        {
            foreach (var key in _channelHealth.Keys.Where(k => k.Device == deviceId).ToList()) _channelHealth.Remove(key);
        }
        var row = FindRow(deviceId);
        if (row is null) return;
        foreach (var channel in row.Channels) channel.SetUnknown();
        RaiseChannelScanUi();
    }

    private Binding?[] CaptureSlotBindings()
    {
        var snapshot = new Binding?[Layouts.Capacity];
        for (var slot = 0; slot < Layouts.Capacity; slot++) snapshot[slot] = _slotStates[slot].Binding;
        return snapshot;
    }

    /// <summary>Conclui a verificação sem reiniciar tiles iguais, sem sobrescrever mudanças do usuário e preenchendo só posições livres.</summary>
    private void ApplyScanResultsToLayout(long deviceId, Device device, IReadOnlyList<Channel> working, int limit, Binding?[] before)
    {
        var max = Math.Min(limit, LayoutSize);
        if (max <= 0) return;
        var workingNumbers = working.Select(c => c.Number).ToHashSet();
        var protectedSlots = new bool[Layouts.Capacity];
        for (var slot = 0; slot < max; slot++)
        {
            var current = _slotStates[slot].Binding;
            protectedSlots[slot] = current != before[slot]; // mudança feita pelo usuário durante a verificação
            if (protectedSlots[slot]) continue;
            if (current is { } binding && binding.Device == deviceId && !workingNumbers.Contains(binding.Channel))
                CloseSlotInternal(slot);
        }
        var placed = new HashSet<ushort>();
        for (var slot = 0; slot < Layouts.Capacity; slot++)
            if (_slotStates[slot].Binding is { } binding && binding.Device == deviceId) placed.Add(binding.Channel);
        var remaining = working.Where(c => !placed.Contains(c.Number)).OrderBy(c => c.Number).ToList();
        var next = 0;
        for (var slot = 0; slot < max && next < remaining.Count; slot++)
        {
            if (protectedSlots[slot] || _slotStates[slot].IsAssigned) continue;
            AssignSlotInternal(device, remaining[next++].Number, slot);
        }
    }

    /// <summary>Testa todos os canais informados (em paralelo limitado) e marca quais entregam vídeo.</summary>
    private async Task StartChannelScanAsync(long deviceId, IReadOnlyList<Channel> channels, int? autoFillLimit)
    {
        if (channels.Count == 0) return;
        var device = _allDevices.FirstOrDefault(d => d.Id == deviceId) ?? FindRow(deviceId)?.Device;
        if (device is null) return;
        var layoutBeforeScan = CaptureSlotBindings();
        ChannelScanState? previous;
        lock (_scanGate) _channelScans.TryGetValue(deviceId, out previous);
        if (previous is not null && previous.Running)
        {
            previous.Running = false;
            try { previous.Cts.Cancel(); } catch { }
        }
        var cts = new CancellationTokenSource();
        var state = new ChannelScanState { Cts = cts, Total = channels.Count, Running = true };
        var numbers = channels.Select(c => c.Number).ToHashSet();
        lock (_scanGate)
        {
            _channelScans[deviceId] = state;
            foreach (var channel in channels) _channelHealth.Remove((deviceId, channel.Number));
        }
        if (FindRow(deviceId) is { } row)
        {
            foreach (var channel in row.Channels)
                if (numbers.Contains(channel.Number)) channel.SetChecking();
        }
        RaiseChannelScanUi();
        try
        {
            var queue = channels.OrderBy(c => c.Number).ToList();
            var next = -1;
            async Task WorkerAsync()
            {
                while (true)
                {
                    var index = Interlocked.Increment(ref next);
                    if (index >= queue.Count || cts.IsCancellationRequested) return;
                    var channel = queue[index];
                    ChannelProbeResult result;
                    try { result = await _channelProbe.ProbeAsync(device, channel, cts.Token); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { AppLog.Warn("Falha inesperada ao verificar um canal.", ex); result = ChannelProbeResult.Failure(DeviceSessionManager.Friendly(ex)); }
                    if (cts.IsCancellationRequested) return;
                    lock (_scanGate) _channelHealth[(deviceId, channel.Number)] = result;
                    lock (state)
                    {
                        state.Done++;
                        if (result.Ok) state.Ok++; else state.Failed++;
                    }
                    ApplyChannelHealth(deviceId, channel.Number, result);
                    RaiseChannelScanUi();
                }
            }
            var workers = Enumerable.Range(0, Math.Min(ScanConcurrency, queue.Count)).Select(_ => WorkerAsync()).ToArray();
            await Task.WhenAll(workers);
            if (cts.IsCancellationRequested) return;
            state.Running = false;
            var liveChannels = new HashSet<ushort>();
            for (var slot = 0; slot < Layouts.Capacity; slot++)
            {
                if (!Slots[slot].IsAssigned || !Slots[slot].IsPlaying) continue;
                if (_slotStates[slot].Binding is { } liveBinding && liveBinding.Device == deviceId) liveChannels.Add(liveBinding.Channel);
            }
            var workingSet = new HashSet<ushort>();
            foreach (var channel in queue)
            {
                ChannelProbeResult? existing;
                lock (_scanGate) _channelHealth.TryGetValue((deviceId, channel.Number), out existing);
                var isWorking = existing?.Ok == true;
                if (!isWorking && liveChannels.Contains(channel.Number))
                {
                    // Um canal que já está entregando imagem ao vivo está funcionando, mesmo que a sondagem tenha expirado.
                    var liveResult = ChannelProbeResult.Success("Em exibição ao vivo.");
                    lock (_scanGate) _channelHealth[(deviceId, channel.Number)] = liveResult;
                    ApplyChannelHealth(deviceId, channel.Number, liveResult);
                    if (existing is not null)
                    {
                        lock (state)
                        {
                            if (!existing.Ok) { if (state.Failed > 0) state.Failed--; state.Ok++; }
                        }
                    }
                    isWorking = true;
                }
                if (isWorking) workingSet.Add(channel.Number);
            }
            RaiseChannelScanUi();
            var working = queue.Where(c => workingSet.Contains(c.Number)).ToList();
            if (autoFillLimit is { } limit && working.Count > 0)
            {
                var latest = _allDevices.FirstOrDefault(d => d.Id == deviceId) ?? device;
                ApplyScanResultsToLayout(deviceId, latest, working, limit, layoutBeforeScan);
            }
            if (FindRow(deviceId)?.State == DeviceConnectionState.Online)
                ResumeStoppedSlotsForDevice(deviceId, workingSet);
            var name = FindRow(deviceId)?.Name ?? device.Config.Name;
            Status = $"{name}: {state.Ok} de {state.Total} canais funcionando.";
            RaiseChannelScanUi();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status = $"Falha ao verificar canais: {ex.Message}"; AppLog.Warn("Falha ao verificar canais.", ex); }
        finally
        {
            state.Running = false;
            lock (_scanGate)
            {
                if (ReferenceEquals(_channelScans.GetValueOrDefault(deviceId), state)) _channelScans.Remove(deviceId);
            }
            cts.Dispose();
            RaiseChannelScanUi();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ScanChannelsAsync()
    {
        if (SelectedRow is not { } row) return;
        bool running;
        lock (_scanGate) running = _channelScans.TryGetValue(row.Id, out var current) && current.Running;
        if (running)
        {
            CancelChannelScan(row.Id);
            return;
        }
        if (row.State != DeviceConnectionState.Error && _discovered.TryGetValue(row.Id, out var discovered) && discovered.Count > 0)
        {
            await StartChannelScanAsync(row.Id, discovered, LayoutSize);
            return;
        }
        if (row.State is DeviceConnectionState.Online or DeviceConnectionState.Connecting or DeviceConnectionState.Reconnecting)
        {
            Status = "Aguarde a detecção de canais do dispositivo.";
            return;
        }
        _pendingBulk ??= (row.Id, LayoutSize);
        _manager.Connect(row.Device, userInitiated: true);
    }

    private void FillLayout(Device device, IReadOnlyList<Channel> channels, int limit)
    {
        var effectiveLimit = Math.Min(limit, LayoutSize);
        var first = Mosaic.FirstChannels(channels, effectiveLimit);
        for (var slot = 0; slot < LayoutSize; slot++)
        {
            if (slot < first.Count) AssignSlotInternal(device, first[slot].Number, slot);
            else if (slot < Layouts.Capacity && _slotStates[slot].IsAssigned) CloseSlotInternal(slot);
        }
        RaiseLiveDerived();
    }

    // ---------- Janela minimizada ----------

    /// <summary>Fora da Visualização ou com a janela minimizada, os quadros ao vivo não são copiados nem desenhados.</summary>
    public bool ShouldDrawLive => IsViewPage && !_windowMinimized;
    public bool IsLiveSuspended => _liveSuspended;

    /// <summary>Chamado pela janela. Minimizada por mais de MinimizedSuspendAfter, encerra os vídeos ao vivo; ao restaurar, retoma.</summary>
    public void SetWindowMinimized(bool minimized)
    {
        if (_windowMinimized == minimized) return;
        _windowMinimized = minimized;
        _minimizedCts?.Cancel();
        _minimizedCts?.Dispose();
        _minimizedCts = null;
        if (!minimized) { ResumeLiveAfterMinimized(); return; }
        var cts = new CancellationTokenSource();
        _minimizedCts = cts;
        _ = SuspendLiveAfterDelayAsync(cts, cts.Token);
    }

    private async Task SuspendLiveAfterDelayAsync(CancellationTokenSource cts, CancellationToken ct)
    {
        try { await Task.Delay(_livePolicy.MinimizedSuspendAfter, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        UiDispatch.Post(() => { if (ReferenceEquals(_minimizedCts, cts) && _windowMinimized) SuspendLive(); });
    }

    private void SuspendLive()
    {
        if (_liveSuspended) return;
        _liveSuspended = true;
        for (var i = 0; i < Slots.Count; i++)
        {
            if (!Slots[i].IsStreaming) continue;
            _heldSlots.Add(i);
            Slots[i].Suspend();
        }
        AppLog.Info($"Janela minimizada: {_heldSlots.Count} vídeo(s) ao vivo suspenso(s).");
    }

    /// <summary>Religa só o que estava ativo ou foi pedido durante a suspensão; tiles parados por senha recusada continuam parados.</summary>
    private void ResumeLiveAfterMinimized()
    {
        if (!_liveSuspended) return;
        _liveSuspended = false;
        var held = _heldSlots.ToList();
        _heldSlots.Clear();
        var resumed = 0;
        foreach (var i in held)
        {
            var state = _slotStates[i];
            if (i >= LayoutSize || Slots[i].IsStreaming || state.Binding is not { } binding) continue;
            var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
            if (device is null) continue;
            state.SetQuality(state.QualityOverride ?? EffectiveQuality);
            StartSlot(i, device, binding, state.Mode, state.Generation);
            resumed++;
        }
        AppLog.Info($"Janela restaurada: {resumed} vídeo(s) ao vivo retomado(s).");
        RaiseLiveDerived();
    }

    /// <summary>Único ponto que liga um vídeo ao vivo. Com a janela suspensa, guarda o pedido para quando ela voltar.</summary>
    private void StartSlot(int index, Device device, Binding binding, QualityMode mode, long generation)
    {
        if (_liveSuspended)
        {
            _heldSlots.Add(index);
            Slots[index].Attach(binding, "Pausado enquanto a janela está minimizada.");
            return;
        }
        Slots[index].Start(device, binding, mode, generation);
    }

    private bool HasSlotsForDevice(long deviceId) =>
        _slotStates.Any(state => state.Binding?.Device == deviceId);

    /// <summary>Depois de um login bem-sucedido, religa apenas os tiles parados por autenticação, mantendo troca e qualidade.</summary>
    private bool ResumeStoppedSlotsForDevice(long deviceId, IReadOnlySet<ushort>? onlyChannels = null)
    {
        var device = _allDevices.FirstOrDefault(d => d.Id == deviceId);
        if (device is null) return false;
        var started = false;
        for (var i = 0; i < LayoutSize && i < Layouts.Capacity; i++)
        {
            var state = _slotStates[i];
            if (state.Binding is not { } binding || binding.Device != deviceId) continue;
            if (Slots[i].IsStreaming || !Slots[i].IsAssigned) continue;
            if (onlyChannels is not null && !onlyChannels.Contains(binding.Channel)) continue;
            if (device.Config.Channels.All(c => c.Number != binding.Channel)) continue;
            var mode = state.QualityOverride ?? EffectiveQuality;
            state.SetQuality(mode);
            StartSlot(i, device, binding, state.Mode, state.Generation);
            started = true;
        }
        if (started) RaiseLiveDerived();
        return started;
    }

    private void OnSlotPictureAvailable(LiveSlotViewModel slot)
    {
        if (slot.Index < 0 || slot.Index >= _slotStates.Length) return;
        if (_slotStates[slot.Index].Binding is { } binding) ResumeStoppedSlotsForDevice(binding.Device);
    }

    private void AssignSlotInternal(Device device, ushort channelNumber, int slot, QualityMode? qualityOverride = null)
    {
        if (slot is < 0 or >= Layouts.Capacity) return;
        var channel = device.Config.Channels.FirstOrDefault(c => c.Number == channelNumber);
        if (channel is null) { Status = "Canal não encontrado no cadastro."; return; }
        var state = _slotStates[slot];
        var binding = new Binding(device.Id, channel.Number, $"{device.Config.Name} · {channel.Name}");
        if (state.Binding != binding)
        {
            _pendingBulk = null;
            state.Assign(binding, EffectiveQuality, qualityOverride);
            if (slot < LayoutSize) { _manager.Connect(device); StartSlot(slot, device, binding, state.Mode, state.Generation); }
            else Slots[slot].Attach(binding);
        }
        else
        {
            var mode = state.QualityOverride ?? EffectiveQuality;
            var modeChanged = state.SetQuality(mode);
            if (slot >= LayoutSize)
            {
                if (!modeChanged && !Slots[slot].IsStreaming && Slots[slot].IsAssigned) return;
                Slots[slot].Attach(binding);
            }
            else
            {
                if (!modeChanged && Slots[slot].IsStreaming) return; // mesmo dispositivo, canal e qualidade: não reinicia
                _manager.Connect(device);
                StartSlot(slot, device, binding, state.Mode, state.Generation);
            }
        }
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
        OnPropertyChanged(nameof(ActiveVideos)); OnPropertyChanged(nameof(CanStopAll)); OnPropertyChanged(nameof(CanCloseSelected));
    }

    public void AssignSlot(Device device, ushort channelNumber, int slot) => AssignSlotInternal(device, channelNumber, slot);

    public QualityMode? SlotQualityOverride(int slot) =>
        slot is >= 0 and < Layouts.Capacity ? _slotStates[slot].QualityOverride : null;

    /// <summary>Aplica ou remove a exceção de qualidade de uma única câmera, sem tocar nas demais.</summary>
    public void SetSlotQuality(int slot, QualityMode? qualityOverride)
    {
        if (slot is < 0 or >= Layouts.Capacity) return;
        var state = _slotStates[slot];
        if (state.Binding is not { } binding) return;
        if (!state.SetQualityOverride(qualityOverride, EffectiveQuality)) return;
        if (slot >= LayoutSize) { Slots[slot].Attach(binding); return; }
        var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
        if (device is null) return;
        StartSlot(slot, device, binding, state.Mode, state.Generation);
    }

    /// <summary>Reinicia somente este tile e permite uma nova tentativa de login iniciada pelo usuário.</summary>
    public void ReconnectSlot(int slotIndex)
    {
        if (slotIndex is < 0 or >= Layouts.Capacity) return;
        var state = _slotStates[slotIndex];
        if (state.Binding is not { } binding) return;
        var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
        if (device is null) return;
        state.SetQualityOverride(state.QualityOverride, EffectiveQuality);
        state.Invalidate();
        _manager.Connect(device, userInitiated: true);
        if (slotIndex < LayoutSize) StartSlot(slotIndex, device, binding, state.Mode, state.Generation);
        else Slots[slotIndex].Attach(binding);
    }

    /// <summary>Abre a Reprodução na câmera atual, buscando o dia inteiro e iniciando perto da hora atual.</summary>
    public void OpenRecordingForSlot(int slotIndex, DateTime? localNow = null)
    {
        if (slotIndex is < 0 or >= Layouts.Capacity) return;
        var state = _slotStates[slotIndex];
        if (state.Binding is not { } binding) return;
        var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
        if (device is null) return;
        if (IsTvMode) IsTvMode = false;
        ShowPlayback();
        Playback.UpdateDevices(_allDevices);
        _ = Playback.OpenRecordingAsync(device, binding.Channel, localNow);
    }

    private void CloseSlotInternal(int slot)
    {
        if (slot is < 0 or >= Layouts.Capacity) return;
        _pendingBulk = null;
        _slotStates[slot].Clear();
        Slots[slot].Stop();
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
    }

    public void CloseSlot(int slot)
    {
        CloseSlotInternal(slot);
        OnPropertyChanged(nameof(ActiveVideos)); OnPropertyChanged(nameof(CanStopAll)); OnPropertyChanged(nameof(CanCloseSelected));
    }

    [RelayCommand] private void CloseSelected() => CloseSlot(SelectedSlot);

    [RelayCommand]
    private void StopAllSlots()
    {
        _pendingBulk = null;
        for (var i = 0; i < Layouts.Capacity; i++) { _slotStates[i].Clear(); Slots[i].Stop(); }
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
        OnPropertyChanged(nameof(ActiveVideos)); OnPropertyChanged(nameof(CanStopAll)); OnPropertyChanged(nameof(CanCloseSelected));
    }

    public void CloseSlotsForDevice(long deviceId)
    {
        for (var i = 0; i < Layouts.Capacity; i++)
            if (_slotStates[i].Binding is { } binding && binding.Device == deviceId) CloseSlot(i);
    }

    public void SelectSlot(int slot)
    {
        if (slot is < 0 or >= Layouts.Capacity) return;
        SelectedSlot = slot;
    }

    /// <summary>Fecha o diálogo/overlay mais recente com Esc; retorna true se algo foi fechado.</summary>
    public bool HandleEscape()
    {
        if (IsTvMode) { IsTvMode = false; return true; }
        if (IsLayoutChooserOpen) { IsLayoutChooserOpen = false; return true; }
        if (DeleteDialogOpen) { DeleteDialogOpen = false; return true; }
        if (ImportDialog.IsOpen) { ImportDialog.Close(); return true; }
        if (DeviceDialog.IsOpen) { DeviceDialog.Cancel(); return true; }
        if (Playback.Export.IsOpen) { Playback.Export.CloseOrCancelCommand.Execute(null); return true; }
        if (Playback.Calendar.IsOpen) { Playback.Calendar.Close(); return true; }
        return false;
    }

    public bool HasOpenDialog => IsLayoutChooserOpen || DeleteDialogOpen || ImportDialog.IsOpen
        || DeviceDialog.IsOpen || Playback.Export.IsOpen || Playback.Calendar.IsOpen;

    /// <summary>Atalho S: usa o tile selecionado na Visualização e a foto atual na Reprodução.</summary>
    public bool HandlePhotoShortcut()
    {
        if (HasOpenDialog) return false;
        if (IsViewPage) { _ = SaveLivePhotoAsync(SelectedSlot); return true; }
        if (IsPlaybackPage) { _ = SavePlaybackPhotoAsync(); return true; }
        return false;
    }

    /// <summary>Salva a imagem do tile indicado; o quadro é copiado antes de qualquer escrita em segundo plano.</summary>
    public async Task SaveLivePhotoAsync(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= Slots.Count) return;
        var frame = Slots[slotIndex].CapturePhoto();
        if (frame is null) { ShowPhotoMessage("Sem imagem para salvar.", true); return; }
        var binding = _slotStates[slotIndex].Binding;
        var device = binding is null ? null : _allDevices.FirstOrDefault(d => d.Id == binding.Device);
        var channel = device is null || binding is null ? null : device.Config.Channels.FirstOrDefault(c => c.Number == binding.Channel);
        var deviceName = device?.Config.Name ?? "Dispositivo";
        var channelName = channel?.Name ?? (binding is null ? "Canal" : $"Canal {binding.Channel + 1}");
        await SaveCapturedPhotoAsync(new CapturedPhoto(frame, deviceName, channelName, DateTime.Now));
    }

    /// <summary>Salva a imagem que a Reprodução está exibindo, com a data e o relógio da gravação.</summary>
    public async Task SavePlaybackPhotoAsync()
    {
        var photo = Playback.CapturePhoto();
        if (photo is null) { ShowPhotoMessage("Sem imagem para salvar.", true); return; }
        await SaveCapturedPhotoAsync(photo);
    }

    [RelayCommand] private Task SavePlaybackPhoto() => SavePlaybackPhotoAsync();

    internal async Task SaveCapturedPhotoAsync(CapturedPhoto photo)
    {
        try
        {
            var path = await _photoService.SaveAsync(photo.Frame, photo.DeviceName, photo.ChannelName, photo.TakenAt);
            ShowPhotoMessage($"Foto salva: {path}", false);
        }
        catch (Exception ex)
        {
            ShowPhotoMessage($"Não foi possível salvar a foto: {ex.Message}", true);
        }
    }

    private void ShowPhotoMessage(string message, bool error)
    {
        var previous = _photoMessageCts;
        _photoMessageCts = null;
        if (previous is not null) { try { previous.Cancel(); } catch { } previous.Dispose(); }
        PhotoMessage = message;
        IsPhotoMessageError = error;
        IsPhotoMessageVisible = true;
        var cts = new CancellationTokenSource();
        _photoMessageCts = cts;
        _ = ClearPhotoMessageAsync(cts);
    }

    private async Task ClearPhotoMessageAsync(CancellationTokenSource cts)
    {
        try { await Task.Delay(PhotoMessageDuration, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        UiDispatch.Post(() =>
        {
            if (!ReferenceEquals(_photoMessageCts, cts)) return;
            _photoMessageCts = null;
            IsPhotoMessageVisible = false;
            PhotoMessage = "";
            cts.Dispose();
        });
    }

    private void CancelPhotoMessage()
    {
        var cts = _photoMessageCts;
        _photoMessageCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
        IsPhotoMessageVisible = false;
    }

    [RelayCommand] private void ToggleExpand() => TileExpanded = !TileExpanded;

    partial void OnSelectedSlotChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedStream));
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
    }

    partial void OnTileExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandButtonText));
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
    }

    private void UpdateVisibility()
    {
        var compact = !TileExpanded && CurrentLayoutCells.Any(cell => cell.Width <= 1.0 / 7.0 + 0.0001);
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            Slots[i].IsVisible = TileExpanded ? i == SelectedSlot : i < LayoutSize;
            Slots[i].IsCompact = compact;
        }
    }

    /// <summary>Suspende posições fora do layout (mantendo o vínculo) e retoma as que voltaram a ficar dentro dele.</summary>
    private void SyncStreamingToLayout()
    {
        var mode = EffectiveQuality;
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            var state = _slotStates[i];
            if (!state.IsAssigned) continue;
            if (i >= LayoutSize)
            {
                Slots[i].Suspend();
                continue;
            }
            if (Slots[i].IsStreaming) continue;
            var binding = state.Binding!;
            var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
            if (device is null) continue;
            state.SetQuality(state.QualityOverride ?? mode);
            StartSlot(i, device, binding, state.Mode, state.Generation);
        }
    }

    private void UpdateSelection()
    {
        for (var i = 0; i < Layouts.Capacity; i++) Slots[i].IsSelected = i == SelectedSlot;
    }

    private void RaiseLiveDerived()
    {
        OnPropertyChanged(nameof(ActiveVideos));
        OnPropertyChanged(nameof(CanCloseSelected));
        OnPropertyChanged(nameof(CanStopAll));
        OnPropertyChanged(nameof(ExpandButtonText));
        UpdateSelectedStreamStatus();
    }

    // ---------- Qualidade, layouts e preferências da visualização ----------

    partial void OnGlobalQualityIndexChanged(int value)
    {
        var requested = RequestedQuality;
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            if (i >= LayoutSize) continue;
            var state = _slotStates[i];
            if (state.QualityOverride is not null) continue;
            var mode = requested.Resolve(LayoutSize);
            if (!state.SetQuality(mode) || state.Binding is not { } binding) continue;
            var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
            if (device is not null) StartSlot(i, device, binding, mode, state.Generation);
        }
    }

    partial void OnLayoutIndexChanged(int value)
    {
        foreach (var preset in LayoutPresets) preset.IsSelected = preset.Index == value;
        OnPropertyChanged(nameof(LayoutSize));
        OnPropertyChanged(nameof(CurrentLayout));
        OnPropertyChanged(nameof(IsCustomLayout));
        OnPropertyChanged(nameof(CurrentLayoutCells));
        UpdateVisibility(); SyncStreamingToLayout(); RaiseLiveDerived();
        if (RequestedQuality == QualityMode.Auto) RefreshAssignedQuality();
    }

    partial void OnCustomColumnsChanged(int value)
    {
        OnPropertyChanged(nameof(CanDecreaseColumns)); OnPropertyChanged(nameof(CanIncreaseColumns));
        OnPropertyChanged(nameof(CustomLayoutCells));
        if (IsCustomLayout) ApplyCustomLayoutChange();
    }

    partial void OnCustomRowsChanged(int value)
    {
        OnPropertyChanged(nameof(CanDecreaseRows)); OnPropertyChanged(nameof(CanIncreaseRows));
        OnPropertyChanged(nameof(CustomLayoutCells));
        if (IsCustomLayout) ApplyCustomLayoutChange();
    }

    partial void OnIsPanelVisibleChanged(bool value) => OnPropertyChanged(nameof(PanelToggleGlyph));

    private void ApplyCustomLayoutChange()
    {
        OnPropertyChanged(nameof(LayoutSize));
        OnPropertyChanged(nameof(CurrentLayoutCells));
        OnPropertyChanged(nameof(CustomLayoutCells));
        if (SelectedSlot >= LayoutSize) SelectedSlot = Math.Max(0, LayoutSize - 1);
        UpdateVisibility(); SyncStreamingToLayout(); RaiseLiveDerived();
        if (RequestedQuality == QualityMode.Auto) RefreshAssignedQuality();
    }

    private void RefreshAssignedQuality()
    {
        var requested = RequestedQuality;
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            if (i >= LayoutSize) continue;
            var state = _slotStates[i];
            if (state.Binding is not { } binding) continue;
            if (state.QualityOverride is not null) continue;
            var mode = requested.Resolve(LayoutSize);
            if (!state.SetQuality(mode)) continue;
            var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
            if (device is not null) StartSlot(i, device, binding, mode, state.Generation);
        }
    }

    /// <summary>Troca as câmeras de duas posições do mosaico (arrastar e soltar um tile sobre outro).</summary>
    public void SwapSlots(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= Layouts.Capacity || to >= Layouts.Capacity) return;
        if (!_slotStates[from].IsAssigned && !_slotStates[to].IsAssigned) return;
        (_slotStates[from], _slotStates[to]) = (_slotStates[to], _slotStates[from]);
        RestartSlot(from); RestartSlot(to);
        Status = "Câmeras trocadas de posição.";
        RaiseLiveDerived();
    }

    private void RestartSlot(int index)
    {
        var state = _slotStates[index];
        var slot = Slots[index];
        slot.Stop();
        if (state.Binding is not { } binding) return;
        var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
        if (device is null) return;
        var mode = state.QualityOverride ?? EffectiveQuality;
        state.SetQuality(mode);
        if (index < LayoutSize) StartSlot(index, device, binding, mode, state.Generation);
        else slot.Attach(binding);
    }

    [RelayCommand]
    private void ChooseLayout(int preset)
    {
        IsLayoutChooserOpen = false;
        if (preset < 0 || preset >= Layouts.Counts.Length) return;
        LayoutIndex = preset;
        if (SelectedSlot >= LayoutSize) SelectedSlot = 0;
        TileExpanded = false;
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
    }

    [RelayCommand]
    private void ChooseCustomLayout()
    {
        LayoutIndex = Layouts.CustomPreset;
        if (SelectedSlot >= LayoutSize) SelectedSlot = 0;
        TileExpanded = false;
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
    }

    [RelayCommand] private void DecreaseColumns() => CustomColumns = Math.Max(1, CustomColumns - 1);
    [RelayCommand] private void IncreaseColumns() => CustomColumns = Math.Min(8, CustomColumns + 1);
    [RelayCommand] private void DecreaseRows() => CustomRows = Math.Max(1, CustomRows - 1);
    [RelayCommand] private void IncreaseRows() => CustomRows = Math.Min(8, CustomRows + 1);
    [RelayCommand] private void TogglePanel() => IsPanelVisible = !IsPanelVisible;
    [RelayCommand] private void ToggleTvMode() => IsTvMode = !IsTvMode;

    partial void OnIsTvModeChanged(bool value)
    {
        foreach (var slot in Slots) slot.IsTvMode = value;
        UpdateSleepInhibition();
        if (!value) return;
        IsLayoutChooserOpen = false;
        TileExpanded = false;
        if (Page != "view") Page = "view";
    }

    partial void OnOptionShowCameraNameChanged(bool value) => ApplyCameraNameOption();

    private void OnSlotPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveSlotViewModel.IsStreaming) or nameof(LiveSlotViewModel.IsAssigned))
            UpdateSleepInhibition();
    }

    /// <summary>Mantém o PC acordado enquanto alguma câmera do layout está aberta, mesmo reconectando; tela só no modo TV.</summary>
    private void UpdateSleepInhibition()
    {
        var active = _preferences.PreventSleep && Slots.Any(s => s.IsAssigned && s.IsStreaming && s.Index < LayoutSize);
        _sleepInhibitor.Update(active, active && IsTvMode);
    }

    /// <summary>Linha de saúde periódica (uma por hora no app): memória, handles, FFmpeg e câmeras com imagem.</summary>
    public string BuildHealthLine()
    {
        long memory = 0; var handles = 0;
        try { using var process = Process.GetCurrentProcess(); memory = process.WorkingSet64; handles = process.HandleCount; } catch { }
        var ffmpeg = FfmpegProcess.ActiveCount;
        var withImage = Slots.Count(s => s.IsAssigned && s.IsPlaying && s.Index < LayoutSize);
        return $"Saúde: memória {memory / (1024d * 1024d):0.0} MB, handles {handles}, processos FFmpeg {ffmpeg}, câmeras com imagem {withImage}/{ActiveVideos}";
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            var directory = AppLog.DirectoryForDatabase(_options.DatabasePath);
            Directory.CreateDirectory(directory);
            _filePicker.OpenFolder(directory);
            OptionsMessage = "Pasta de registros aberta.";
        }
        catch (Exception ex)
        {
            OptionsMessage = $"Não foi possível abrir a pasta de registros: {ex.Message}";
            AppLog.Warn("Não foi possível abrir a pasta de registros.", ex);
        }
    }

    private void ApplyCameraNameOption()
    {
        foreach (var slot in Slots) slot.ShowCameraName = OptionShowCameraName;
    }

    [RelayCommand] private void OpenLayoutChooser() => IsLayoutChooserOpen = true;
    [RelayCommand] private void CloseLayoutChooser() => IsLayoutChooserOpen = false;

    /// <summary>Atualiza o resumo de status em tempo real do cabeçalho (chamado pelo timer da janela).</summary>
    public void UpdateLiveSummary(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && (now - _lastSummaryAt).TotalMilliseconds < 400) return;
        _lastSummaryAt = now;
        UpdateSelectedStreamStatus();
        var active = Slots.Where(s => s.IsVisible && s.IsAssigned).ToList();
        if (active.Count == 0) { LiveSummary = "Nenhum canal ao vivo"; return; }
        var playing = active.Where(s => s.IsPlaying).ToList();
        var fps = playing.Sum(s => s.CurrentFps);
        var kbps = playing.Sum(s => s.CurrentBitrateKbps);
        var parts = new List<string> { $"{playing.Count}/{active.Count} canais ao vivo" };
        if (fps > 0.5) parts.Add($"{fps:0} fps");
        if (kbps > 1) parts.Add(kbps >= 1000 ? $"{kbps / 1000:0.0} Mbps" : $"{kbps:0} kbps");
        if (active.Count > playing.Count) parts.Add($"{active.Count - playing.Count} sem imagem");
        LiveSummary = string.Join(" · ", parts);
    }

    private void UpdateSelectedStreamStatus()
    {
        if (Slots.Count == 0) return;
        var slot = Slots[Math.Clamp(SelectedSlot, 0, Slots.Count - 1)];
        IsSelectedStreamLive = slot.IsPlaying;
        if (!slot.IsAssigned)
        {
            SelectedStreamState = "Livre";
            SelectedStreamTitle = $"Posição {slot.Index + 1} · sem canal";
            SelectedStreamTechnical = "Selecione um tile para ver codec, resolução, fps, bitrate e backend.";
            return;
        }
        SelectedStreamTitle = slot.Title;
        if (slot.IsPlaying)
        {
            SelectedStreamState = "Ao vivo";
            SelectedStreamTechnical = slot.TechnicalDetails.Length > 0 ? slot.TechnicalDetails : "Aguardando estatísticas do FFmpeg…";
            return;
        }
        SelectedStreamState = slot.ConnectionState == LiveSlotConnectionState.NoSignal ? "Sem sinal" : "Conectando";
        SelectedStreamTechnical = slot.Status.Length > 0 ? slot.Status : "Aguardando conexão…";
    }

    private ViewPreferences SnapshotView()
    {
        var slots = new List<SavedSlot?>(Layouts.Capacity);
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            var state = _slotStates[i];
            var binding = state.Binding;
            if (binding is null) { slots.Add(null); continue; }
            var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
            if (device is null) { slots.Add(null); continue; }
            slots.Add(new SavedSlot { Device = binding.Device, Address = device.Config.Address, Channel = binding.Channel, Quality = state.Mode.SavedIndex(), QualityOverride = state.QualityOverride?.SavedIndex() });
        }
        return new ViewPreferences
        {
            Quality = RequestedQuality.SavedIndex(),
            Layout = LayoutSize,
            LayoutPreset = LayoutIndex,
            Selected = SelectedSlot,
            Expanded = TileExpanded,
            PanelWidth = ClampPanelWidth(PanelWidth),
            PanelVisible = IsPanelVisible,
            ShowCameraName = OptionShowCameraName,
            CustomColumns = Math.Clamp(CustomColumns, 1, 8),
            CustomRows = Math.Clamp(CustomRows, 1, 8),
            Slots = slots,
        };
    }

    private void RestoreView(ViewPreferences view)
    {
        CustomColumns = Math.Clamp(view.CustomColumns, 1, 8);
        CustomRows = Math.Clamp(view.CustomRows, 1, 8);
        PanelWidth = ClampPanelWidth(view.PanelWidth);
        IsPanelVisible = view.PanelVisible;
        GlobalQualityIndex = view.ResolvedQuality switch
        {
            QualityMode.Hd => 1,
            QualityMode.HdFull => 2,
            QualityMode.Auto => 3,
            _ => 0,
        };
        LayoutIndex = Math.Clamp(view.Preset(), 0, Layouts.CustomPreset);
        SelectedSlot = view.SelectedClamped();
        TileExpanded = view.Expanded;
        UpdateVisibility(); UpdateSelection();
        for (var i = 0; i < Math.Min(Layouts.Capacity, view.Slots.Count); i++)
        {
            var saved = view.Slots[i];
            if (saved is null) continue;
            var device = saved.Resolve(_allDevices);
            if (device is null) continue;
            var channel = device.Config.Channels.FirstOrDefault(c => c.Number == saved.Channel);
            if (channel is null) continue;
            var qualityOverride = saved.QualityOverride switch
            {
                1 => (QualityMode?)QualityMode.Sd,
                2 => QualityMode.Hd,
                3 => QualityMode.HdFull,
                _ => null,
            };
            AssignSlotInternal(device, channel.Number, i, qualityOverride);
        }
        RaiseLiveDerived();
    }

    [RelayCommand]
    private void SaveOptions()
    {
        var next = new Preferences { Restore = OptionRestore, Startup = StartupSupported && OptionStartup, Gpu = OptionGpu, Theme = ThemeName(OptionThemeIndex), View = SnapshotView(), AutoReopen = OptionAutoReopen, PreventSleep = OptionPreventSleep };
        try
        {
            var oldStartup = StartupSupported && TryStartupEnabled();
            var startupChanged = next.Startup != oldStartup;
            if (startupChanged) _startup.SetEnabled(next.Startup, _executablePath, _options.DatabasePath);
            try
            {
                using var store = DvrNextStore.Open(_options.DatabasePath);
                store.SetSetting("preferences", next.Serialize());
            }
            catch
            {
                if (startupChanged) _startup.SetEnabled(oldStartup, _executablePath, _options.DatabasePath);
                throw;
            }
            _preferences = next;
            ApplyGpu(next.Gpu);
            ApplyTheme();
            UpdateSleepInhibition();
            OptionsMessage = "Opções salvas. A visualização atual será lembrada ao fechar.";
        }
        catch (Exception ex) { OptionsMessage = $"Não foi possível salvar as opções: {ex.Message}"; AppLog.Warn("Não foi possível salvar as opções.", ex); }
    }

    private void ApplyGpu(bool enabled)
    {
        if (_gpuEnabled == enabled) return;
        _gpuEnabled = enabled;
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            if (i >= LayoutSize) continue;
            var state = _slotStates[i];
            if (state.Binding is not { } binding) continue;
            var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
            if (device is null) continue;
            if (!Slots[i].IsStreaming) continue;
            state.Invalidate();
            StartSlot(i, device, binding, state.Mode, state.Generation);
        }
    }

    private static string NormalizeTheme(string? value) => value is "light" or "dark" ? value : "system";
    private static string ThemeName(int index) => index switch { 1 => "light", 2 => "dark", _ => "system" };
    private static int ThemeIndex(string? value) => NormalizeTheme(value) switch { "light" => 1, "dark" => 2, _ => 0 };

    /// <summary>Aplica o tema efetivo (a linha de comando tem prioridade sobre a preferência salva).</summary>
    private void ApplyTheme()
    {
        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = EffectiveTheme switch
        {
            "dark" => ThemeVariant.Dark,
            "light" => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };
    }

    // ---------- Navegação ----------

    partial void OnPageChanged(string value)
    {
        OnPropertyChanged(nameof(IsViewPage)); OnPropertyChanged(nameof(IsPlaybackPage)); OnPropertyChanged(nameof(IsDevicesPage)); OnPropertyChanged(nameof(IsOptionsPage));
        IsLayoutChooserOpen = false;
        if (value != "playback") Playback.Calendar.Close();
    }

    private void SetPage(string page) => Page = page;
    [RelayCommand] private void ShowView() => SetPage("view");
    [RelayCommand] private void ShowPlayback() => SetPage("playback");
    [RelayCommand] private void ShowDevices() => SetPage("devices");
    [RelayCommand] private void ShowOptions() => SetPage("options");

    // ---------- Diálogo de dispositivo / exclusão / importação ----------

    [RelayCommand]
    private void NewDevice()
    {
        if (Busy) return;
        DeleteDialogOpen = false; ImportDialog.Close();
        DeviceDialog.OpenNew();
    }

    [RelayCommand]
    private void EditSelected()
    {
        if (Busy || SelectedRow is not { } row) return;
        DeleteDialogOpen = false; ImportDialog.Close();
        DeviceDialog.OpenEdit(row.Device);
    }

    [RelayCommand]
    private void RequestDelete()
    {
        if (Busy || SelectedRow is null) return;
        DeviceDialog.Cancel(); ImportDialog.Close();
        DeleteDialogOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        var row = SelectedRow;
        if (row is null || Busy) { DeleteDialogOpen = false; return; }
        DeleteDialogOpen = false;
        var id = row.Id;
        CloseSlotsForDevice(id);
        await DisconnectDeviceAsync(id);
        ClearChannelHealth(id);
        Busy = true; Status = "Salvando cadastro local…";
        try
        {
            await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); store.Delete(id); });
            _discovered.Remove(id); _states.Remove(id);
            var list = await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); return store.List(); });
            _allDevices = list;
            RefreshDevices(null);
            Playback.UpdateDevices(_allDevices);
            Status = "Dispositivo excluído do cadastro.";
        }
        catch (Exception ex) { Status = FriendlyStorage(ex); AppLog.Warn("Não foi possível excluir o dispositivo do cadastro.", ex); }
        finally { Busy = false; }
    }

    [RelayCommand] private void CancelDelete() => DeleteDialogOpen = false;

    public async Task DisconnectDeviceAsync(long id)
    {
        CancelChannelScan(id);
        try { await _manager.DisconnectAsync(id); }
        catch (Exception ex) { Status = $"Não foi possível desconectar: {ex.Message}"; AppLog.Warn("Não foi possível desconectar o dispositivo.", ex); }
    }

    public async Task SaveDeviceAsync(long? editId, NewDevice device)
    {
        if (editId is { } oldId)
        {
            CloseSlotsForDevice(oldId);
            await DisconnectDeviceAsync(oldId);
            _discovered.Remove(oldId);
            ClearChannelHealth(oldId);
        }
        Busy = true; Status = "Salvando cadastro local…";
        try
        {
            var count = await Task.Run(() =>
            {
                using var store = DvrNextStore.Open(_options.DatabasePath);
                return editId is { } id ? store.Update(id, device) : store.InsertBatch([device]);
            });
            var list = await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); return store.List(); });
            _allDevices = list;
            RefreshDevices(editId);
            Playback.UpdateDevices(_allDevices);
            Status = $"{count} dispositivo(s) salvo(s).";
        }
        catch (Exception ex) { Status = FriendlyStorage(ex); AppLog.Warn("Não foi possível salvar o dispositivo no cadastro.", ex); }
        finally { Busy = false; }
    }

    [RelayCommand]
    private async Task BrowseZipAsync()
    {
        if (Busy) return;
        string? picked;
        try { picked = await _filePicker.PickZipAsync(); }
        catch (Exception ex) { Status = $"Não foi possível abrir o seletor de arquivos: {ex.Message}"; return; }
        if (string.IsNullOrWhiteSpace(picked)) return;
        DeviceDialog.Cancel(); DeleteDialogOpen = false;
        ImportDialog.Open(picked);
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        if (Busy) return;
        var path = ImportDialog.Path.Trim().Trim('"');
        if (path.Length == 0) { Status = "Selecione o arquivo ZIP."; return; }
        var password = ImportDialog.Password;
        ImportDialog.Password = "";
        Busy = true; Status = "Salvando cadastro local…";
        try
        {
            var count = await Task.Run(() =>
            {
                var devices = SimNextZip.Import(path, password);
                using var store = DvrNextStore.Open(_options.DatabasePath);
                return store.InsertBatch(devices);
            });
            var list = await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); return store.List(); });
            _allDevices = list;
            RefreshDevices(null);
            Playback.UpdateDevices(_allDevices);
            ImportDialog.Close();
            Status = $"{count} dispositivo(s) salvo(s).";
        }
        catch (Exception ex) { Status = FriendlyStorage(ex); AppLog.Warn("Não foi possível importar o cadastro.", ex); }
        finally { Busy = false; }
    }

    [RelayCommand] private void CancelImport() { if (!Busy) ImportDialog.Close(); }

    private static string FriendlyStorage(Exception ex) => ex switch
    {
        DeviceValidationException validation => validation.Message,
        ImportException import => import.Message,
        InvalidOperationException invalid => invalid.Message,
        SqliteException { SqliteErrorCode: 19 } => "Já existe um dispositivo com estes dados (endereço, porta, usuário e fabricante).",
        _ => ex.Message,
    };

    // ---------- Eventos da sessão de dispositivos ----------

    private void OnManagerStateChanged(DeviceStateChange change) => UiDispatch.Post(() => ApplyDeviceState(change));

    private void ApplyDeviceState(DeviceStateChange change)
    {
        var hadPrevious = _states.TryGetValue(change.Id, out var previous);
        var changed = !hadPrevious || previous.State != change.State || !string.Equals(previous.Message, change.Message, StringComparison.Ordinal);
        _states[change.Id] = (change.State, change.Message);
        var row = Devices.FirstOrDefault(r => r.Id == change.Id);
        row?.ApplyState(change.State, change.Message);
        if (changed)
        {
            var name = row?.Name ?? _allDevices.FirstOrDefault(d => d.Id == change.Id)?.Config.Name ?? $"#{change.Id}";
            AppLog.Info($"Dispositivo '{name}' (id {change.Id}): estado {change.State} — {change.Message}");
        }
        if (change.State is DeviceConnectionState.Error or DeviceConnectionState.Offline && _pendingBulk is { } pending && pending.DeviceId == change.Id)
            _pendingBulk = null;
        if (SelectedRow?.Id == change.Id) ConnectionMessage = change.Message;
    }

    private void OnManagerChannelsDiscovered(long id, IReadOnlyList<Channel> channels) =>
        UiDispatch.Post(() => _ = HandleChannelsDiscoveredAsync(id, channels));

    /// <summary>Chamado quando o DVR informa a lista real de canais: sincroniza, preenche o mosaico e inicia a verificação.</summary>
    public async Task HandleChannelsDiscoveredAsync(long id, IReadOnlyList<Channel> channels)
    {
        _discovered[id] = channels;
        try
        {
            await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); store.SyncChannels(id, channels); });
            var list = await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); return store.List(); });
            var selected = SelectedRow?.Id;
            _allDevices = list;
            RefreshDevices(selected);
            Playback.UpdateDevices(_allDevices);
        }
        catch (Exception ex) { Status = $"Não foi possível sincronizar canais: {ex.Message}"; AppLog.Warn("Não foi possível sincronizar canais.", ex); }
        var autoFill = _pendingBulk is { } pending && pending.DeviceId == id ? pending.Limit : (int?)null;
        if (autoFill is not null) _pendingBulk = null;
        var device = _allDevices.FirstOrDefault(d => d.Id == id);
        if (autoFill is { } limit && device is not null && !HasSlotsForDevice(id))
        {
            FillLayout(device, channels, limit);
        }
        ResumeStoppedSlotsForDevice(id);
        if (autoFill is not null || SelectedRow?.Id == id)
            await StartChannelScanAsync(id, channels, autoFill);
    }

    // ---------- Salvamento ao fechar ----------

    public void Shutdown()
    {
        CancelPhotoMessage();
        _minimizedCts?.Cancel();
        try
        {
            var next = new Preferences { Restore = _preferences.Restore, Startup = _preferences.Startup, AutoReopen = _preferences.AutoReopen, PreventSleep = _preferences.PreventSleep, Gpu = _preferences.Gpu, Theme = _preferences.Theme, View = SnapshotView() };
            using var store = DvrNextStore.Open(_options.DatabasePath);
            store.SetSetting("preferences", next.Serialize());
        }
        catch (Exception ex) { AppLog.Warn("Não foi possível salvar as preferências ao fechar.", ex); }
        CancelAllChannelScans();
        foreach (var slot in Slots) slot.CancelStreaming();
        _sleepInhibitor.Dispose();
        _ = Playback.DisposeAsync().AsTask();
        _ = _manager.DisposeAsync().AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        CancelPhotoMessage();
        _minimizedCts?.Cancel();
        CancelAllChannelScans();
        foreach (var slot in Slots) { slot.PropertyChanged -= OnSlotPropertyChanged; slot.Dispose(); }
        _sleepInhibitor.Dispose();
        await _manager.DisposeAsync().ConfigureAwait(false);
        await Playback.DisposeAsync().ConfigureAwait(false);
    }
}
