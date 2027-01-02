using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using Microsoft.Data.Sqlite;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Recording;

namespace DvrNext.App.ViewModels;

/// <summary>Estado principal da janela: cadastro, navegação, mosaico ao vivo, preferências e diálogos.</summary>
public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    public const string Version = "0.56.0";
    private readonly AppOptions _options;
    private readonly IFilePickerService _filePicker;
    private readonly StartupService _startup;
    private readonly DeviceSessionManager _manager;
    private readonly SleepInhibitor _sleepInhibitor;
    private readonly LiveStreamPolicy _livePolicy;
    private readonly SortedSet<int> _heldSlots = [];
    private CancellationTokenSource? _minimizedCts;
    private bool _windowMinimized;
    private readonly string _executablePath;
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    private readonly string? _mediaError;
    private readonly IChannelProbe _channelProbe;
    private readonly CameraPhotoService _photoService;
    private CancellationTokenSource? _photoMessageCts;
    internal static TimeSpan PhotoMessageDuration { get; set; } = TimeSpan.FromSeconds(3);
    private readonly DecoderCache _decoderCache = new();
    private readonly object _scanGate = new();
    private readonly Dictionary<long, ChannelScanState> _channelScans = [];
    private readonly Dictionary<(long Device, ushort Channel), ChannelProbeResult> _channelHealth = [];
    private const int ScanConcurrency = 4;
    private static readonly TimeSpan LiveCheckTimeout = TimeSpan.FromSeconds(12);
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
    private readonly Dictionary<long, string> _stateDetails = [];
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
    public ExportDevicesViewModel ExportDevices { get; }

    [ObservableProperty] private string _page = "view";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _busy = true;
    [ObservableProperty] private string _status = "Carregando cadastro local…";
    [ObservableProperty] private string _total = "0 equipamentos";
    [ObservableProperty] private int _selectedIndex = -1;
    [ObservableProperty] private bool _treeExpanded = true;
    [ObservableProperty] private string _connectionMessage = "Selecione um equipamento para conectar.";

    [ObservableProperty] private int _globalQualityIndex;
    [ObservableProperty] private string _liveSummary = "Nenhuma câmera ao vivo";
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
    [ObservableProperty] private bool _isShortcutsOpen;
    [ObservableProperty] private string _photoMessage = "";
    [ObservableProperty] private bool _isPhotoMessageVisible;
    [ObservableProperty] private bool _isPhotoMessageError;
    /// <summary>Texto do botão do aviso; vazio quando o aviso só informa.</summary>
    [ObservableProperty] private string _toastActionText = "";
    private Action? _toastAction;
    private Func<Task>? _toastAsyncAction;
    private bool _savingOptions;

    /// <summary>Itens do menu de navegação (Fluent NavigationView).</summary>
    public ObservableCollection<NavMenuItemViewModel> NavMenuItems { get; } = [];

    /// <summary>Item selecionado no NavigationView.</summary>
    [ObservableProperty] private NavMenuItemViewModel? _selectedNavItem;

    public bool IsInitialized { get; private set; }
    public string? InitializationError { get; private set; }
    public string AppVersion => "v" + Version;
    public IReadOnlyList<string> QualityOptions { get; } = ["Economia (SD)", "Boa (HD)", "Máxima (HD+)", "Automática"];
    public IReadOnlyList<string> ThemeOptions { get; } = ["Sistema", "Claro", "Escuro", "Sparxie"];
    public string EffectiveTheme => NormalizeTheme(_options.Theme ?? _preferences.Theme);

    public bool IsViewPage => Page == "view";
    public bool IsPlaybackPage => Page == "playback";
    public bool IsDevicesPage => Page == "devices";
    public bool IsOptionsPage => Page == "options";
    public bool IsRecordingPage => Page == "recording";
    /// <summary>Gravação local no PC; independente dos vídeos abertos no mosaico.</summary>
    public RecordingViewModel LocalRecording { get; }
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
    public string ChannelScanButtonText => IsSelectedDeviceScanning ? "Parar teste" : "Testar câmeras";
    public bool CanScanChannels => !Busy && SelectedRow is not null;
    public string ChannelScanSummary => BuildChannelScanSummary();
    public DeviceRowViewModel? SelectedRow => SelectedIndex >= 0 && SelectedIndex < Devices.Count ? Devices[SelectedIndex] : null;
    public string SelectedName => SelectedRow?.Name ?? "";
    public string SelectedManufacturer => SelectedRow is { } row ? (row.Device.Config.IsServer ? "Servidor DvrNext" : row.Device.Config.Manufacturer == Manufacturer.Dahua ? "Intelbras / Dahua" : "Jufeng / Xiongmai") : "";
    public bool IsCustomLayout => LayoutIndex == Layouts.CustomPreset;
    public int LayoutSize => IsCustomLayout ? Layouts.CustomCount(CustomColumns, CustomRows) : Layouts.Counts[Math.Clamp(LayoutIndex, 0, Layouts.Counts.Length - 1)];
    public int ActiveVideos => Slots.Count(s => s.IsAssigned && s.Index < LayoutSize);
    public LiveSlotViewModel SelectedStream => Slots[Math.Clamp(SelectedSlot, 0, Slots.Count - 1)];
    public bool CanCloseSelected => SelectedSlot >= 0 && SelectedSlot < Layouts.Capacity && Slots[SelectedSlot].IsAssigned;
    public bool CanToggleExpand => TileExpanded || CanCloseSelected;
    public bool CanStopAll => ActiveVideos > 0;
    public string ExpandButtonText => TileExpanded ? "Ver todas" : "Ampliar";
    public LayoutPresetViewModel CurrentLayout => LayoutPresets[Math.Clamp(LayoutIndex, 0, LayoutPresets.Count - 1)];
    public IReadOnlyList<TileRect> CurrentLayoutCells => IsCustomLayout ? Layouts.CustomRectangles(CustomColumns, CustomRows) : CurrentLayout.Cells;
    public IReadOnlyList<TileRect> CustomLayoutCells => Layouts.CustomRectangles(CustomColumns, CustomRows);
    public bool CanDecreaseColumns => CustomColumns > 1;
    public bool CanIncreaseColumns => CustomColumns < 8;
    public bool CanDecreaseRows => CustomRows > 1;
    public bool CanIncreaseRows => CustomRows < 8;
    public bool CanEditSelected => !Busy && SelectedRow is not null;
    public string DeleteConfirmationText => $"Excluir “{SelectedName}”? As câmeras dele saem da tela e param de ser gravadas neste computador. Os vídeos já gravados não são apagados.";
    public string VersionNote => _mediaError is null ? "" : "Mídia indisponível: " + _mediaError;
    public string StartupTitle => "Iniciar com o sistema";
    public string StartupDescription => OperatingSystem.IsWindows()
        ? "Abre o DvrNext ao entrar neste usuário do Windows."
        : OperatingSystem.IsMacOS()
            ? "Adiciona um LaunchAgent para abrir o DvrNext ao entrar no macOS."
            : "Adiciona o DvrNext à inicialização automática da sessão (autostart XDG).";
    public string GpuDescription => OperatingSystem.IsWindows()
        ? "Usa D3D11VA ou, em placas antigas, DXVA2 para decodificar H.264/H.265. Se a placa não aceitar o vídeo, usa a CPU."
        : "Usa VAAPI ou NVDEC (Linux) ou VideoToolbox (macOS), e a CPU se a placa não aceitar o vídeo. Avançado: DVRNEXT_HWACCEL=auto|vaapi|cuda|qsv|none.";
    /// <summary>O que foi detectado neste computador; preenchido ao abrir Opções.</summary>
    [ObservableProperty] private string _gpuStatus = "";

    private async Task RefreshGpuStatusAsync()
    {
        if (_ffmpegPath.Length == 0) return;
        try { var text = await Task.Run(() => HardwareAcceleration.Describe(_ffmpegPath)); UiDispatch.Post(() => GpuStatus = text); }
        catch (Exception ex) { AppLog.Warn("Não foi possível detectar a aceleração de vídeo.", ex); }
    }
    public string CredentialNote => OperatingSystem.IsWindows()
        ? "Cadastro em SQLite; senhas protegidas pelo Windows (DPAPI)."
        : "Cadastro em SQLite; senhas em AES-256-GCM, com uma chave local restrita ao usuário.";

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

    public MainWindowViewModel(AppOptions options, IFilePickerService filePicker, StartupService? startup = null, IChannelProbe? channelProbe = null, CameraPhotoService? photoService = null, LiveStreamPolicy? livePolicy = null, ISleepInhibitorBackend? sleepBackend = null, RecordingPolicy? recordingPolicy = null)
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
        try { _ffmpegPath = FfmpegLocator.FindFfmpeg(); }
        catch (Exception ex) { _mediaError = ex.Message; _ffmpegPath = ""; AppLog.Warn("Não foi possível localizar o FFmpeg.", ex); }
        // Só salvar vídeo usa o ffprobe; sem ele, as câmeras continuam funcionando.
        try { _ffprobePath = FfmpegLocator.FindFfprobe(); }
        catch (Exception ex) { _mediaError ??= "não dá para salvar vídeo. " + ex.Message; _ffprobePath = ""; AppLog.Warn("Não foi possível localizar o ffprobe.", ex); }
        _executablePath = ResolveExecutablePath();
        _channelProbe = channelProbe ?? new RtspChannelProbe(GetPassword, () => _ffmpegPath, options.RtspPort);
        for (var i = 0; i < Layouts.Counts.Length; i++) LayoutPresets.Add(new LayoutPresetViewModel(i, ChooseLayout));
        LayoutPresets[1].IsSelected = true;

        // Inicializar itens do menu de navegação (Fluent NavigationView)
        NavMenuItems.Add(new NavMenuItemViewModel("Ao vivo", "view", "Ver as câmeras agora (Ctrl+1)", FASymbol.Video));
        NavMenuItems.Add(new NavMenuItemViewModel("Gravações", "playback", "Assistir e salvar o que já foi gravado (Ctrl+2)", FASymbol.Play));
        NavMenuItems.Add(new NavMenuItemViewModel("Gravar", "recording", "Gravar as câmeras neste computador (Ctrl+3)", FASymbol.Video));
        NavMenuItems.Add(new NavMenuItemViewModel("Câmeras", "devices", "Adicionar ou editar DVRs e câmeras (Ctrl+4)", FASymbol.Camera));
        NavMenuItems.Add(new NavMenuItemViewModel("Ajustes", "options", "Aparência, inicialização e vídeo (Ctrl+5)", FASymbol.Settings));

        var context = new LiveStreamContext(_manager, GetPassword, () => _ffmpegPath, () => _gpuEnabled, _options.RtspPort, livePolicy, IsChannelRegistered, _decoderCache);
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            var slot = new LiveSlotViewModel(i, context);
            slot.PictureAvailable += OnSlotPictureAvailable;
            slot.PropertyChanged += OnSlotPropertyChanged;
            Slots.Add(slot);
        }
        DeviceDialog = new DeviceFormViewModel(this);
        ImportDialog = new ImportDialogViewModel(this);
        ExportDevices = new ExportDevicesViewModel(this);
        Playback = new PlaybackViewModel(GetPassword, _ffmpegPath, _ffprobePath, (name, path) => _filePicker.PickSaveMp4Async(name, path), () => _gpuEnabled, () => LocalRecording!.Archive, _options.RtspPort, _decoderCache);
        LocalRecording = new RecordingViewModel(_options.DatabasePath, _filePicker,
            new RecordingService(GetPassword, () => _ffmpegPath, _options.RtspPort, recordingPolicy, memoryPath: Path.ChangeExtension(_options.DatabasePath, ".gravacao.json")), NotifyRecording);
        LocalRecording.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(RecordingViewModel.IsActive)) UpdateSleepInhibition(); };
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
            InitializationError = null; _registryDamaged = false; CanRestoreCopy = false;
            _preferences = loaded.Preferences;
            _allDevices = loaded.Devices;
            _gpuEnabled = _preferences.Gpu;
            PanelWidth = ClampPanelWidth(_preferences.View.PanelWidth);
            IsPanelVisible = _preferences.View.PanelVisible;
            CustomColumns = Math.Clamp(_preferences.View.CustomColumns, 1, 8);
            CustomRows = Math.Clamp(_preferences.View.CustomRows, 1, 8);
            StartupSupported = _startup.IsSupported;
            _savedStartup = StartupSupported && TryStartupEnabled();
            ResetOptions();
            ApplyCameraNameOption();
            ApplyTheme();
            Status = loaded.Status;
            RefreshDevices(null);
            Playback.UpdateDevices(_allDevices);
            LocalRecording.Initialize(loaded.Recording, _allDevices);
            LoadViews(loaded.Views);
            UpdateLiveTargets();
            if (_preferences.Restore && !_options.SkipRestore)
            {
                RestoreView(_preferences.View);
                if (_views.Rotate && CanRotate) StartRotation();
                _secondScreenWanted = loaded.SecondScreen;
                ApplySecondScreen();
            }
            UpdateSleepInhibition();
            Busy = false;
            if (_allDevices.Count == 0) await FindCopiesAsync(offer: loaded.Blank); else _ = KeepCopyAsync();
        }
        catch (Exception ex)
        {
            InitializationError = ex.Message;
            _registryDamaged = DatabaseBackup.IsDamage(ex);
            Status = _registryDamaged ? "O arquivo do cadastro está com defeito." : $"Não foi possível abrir o cadastro: {ex.Message}";
            AppLog.Error("Não foi possível inicializar o cadastro local.", ex);
            Busy = false;
            if (_registryDamaged) await FindCopiesAsync(offer: true);
        }
        finally { IsInitialized = true; OnPropertyChanged(nameof(EmptyListText)); RaiseStartCard(); }
    }

    private (Preferences Preferences, RecordingSettings Recording, SavedViewSettings Views, bool SecondScreen, List<Device> Devices, string Status, bool Blank) LoadInitial()
    {
        var blank = DatabaseBackup.IsBlank(_options.DatabasePath);
        using var store = DvrNextStore.Open(_options.DatabasePath);
        store.EnsureHealthy();
        Preferences preferences;
        var status = "";
        try { preferences = Preferences.Parse(store.GetSetting("preferences")); }
        catch (Exception ex) { preferences = new Preferences(); status = "As preferências salvas são inválidas; usando os padrões."; AppLog.Warn("As preferências salvas são inválidas; usando os padrões.", ex); }
        // Adianta o teste da placa enquanto o cadastro abre e o DVR conecta; as câmeras aproveitam o resultado.
        if (preferences.Gpu && _ffmpegPath.Length > 0) _ = Task.Run(() => HardwareAcceleration.WorkingChoices(_ffmpegPath));
        RecordingSettings recording;
        try { recording = RecordingLibrary.FirstSettings(store.GetSetting(RecordingSettings.StoreKey)); }
        catch (Exception ex) { recording = RecordingLibrary.FirstSettings(null); status = "A configuração de gravação salva é inválida; nada será gravado até salvar de novo."; AppLog.Error("A configuração de gravação salva é inválida.", ex); }
        SavedViewSettings views;
        try { views = SavedViewSettings.Parse(store.GetSetting(SavedViewSettings.StoreKey)); }
        catch (Exception ex) { views = new SavedViewSettings(); status = "As telas salvas são inválidas e não foram carregadas."; AppLog.Warn("As telas salvas são inválidas.", ex); }
        // Vale já na abertura das câmeras; ChooseSmallVideoDecoderAsync confere depois se a placa ainda é a mesma.
        _smallOnCpu = store.GetSetting(SmallVideoKey)?.EndsWith("=cpu", StringComparison.Ordinal) == true;
        _compactFrames = Playback.CompactFrames = store.GetSetting(CompactFramesKey) == "1" && Environment.GetEnvironmentVariable("DVRNEXT_NV12") != "0";
        return (preferences, recording, views, store.GetSetting(SecondScreenKey) == "1", store.List(), status, blank);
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
        var cameras = _allDevices.Sum(d => d.Config.Channels.Count);
        Total = $"{_allDevices.Count} {(_allDevices.Count == 1 ? "equipamento" : "equipamentos")} · {cameras} {(cameras == 1 ? "câmera" : "câmeras")}";
        OnPropertyChanged(nameof(HasNoDevices));
        RaiseStartCard();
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
        else ConnectionMessage = "Selecione um equipamento para conectar.";
    }

    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedRow));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedManufacturer));
        OnPropertyChanged(nameof(DeleteConfirmationText));
        OnPropertyChanged(nameof(CanEditSelected));
        OnPropertyChanged(nameof(HasSelectedDevice));
        RaiseStartCard();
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

    partial void OnBusyChanged(bool value) { DeviceDialog.RefreshCommands(); OnPropertyChanged(nameof(CanEditSelected)); OnPropertyChanged(nameof(CanScanChannels)); RaiseStartCard(); }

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
        StopRotation(restore: false);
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
        EditDevice(row);
    }

    /// <summary>Derruba e refaz a conexão com o equipamento e com as câmeras dele que estão na tela.</summary>
    public async Task ReconnectDeviceAsync(DeviceRowViewModel row)
    {
        OnDeviceRowClicked(row);
        await DisconnectDeviceAsync(row.Id);
        var slots = Enumerable.Range(0, _slotStates.Length).Where(i => _slotStates[i].Binding?.Device == row.Id).ToList();
        if (slots.Count == 0) { await OpenDeviceAsync(row); return; }
        foreach (var slot in slots) ReconnectSlot(slot);
    }

    private async Task OpenDeviceAsync(DeviceRowViewModel row)
    {
        StopRotation(restore: false);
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
        if (SelectedRow is not { } row) return "Escolha um equipamento para testar as câmeras.";
        var total = row.Channels.Count;
        if (total == 0) return "Nenhuma câmera encontrada.";
        ChannelScanState? scan;
        lock (_scanGate) _channelScans.TryGetValue(row.Id, out scan);
        if (scan is not null && scan.Running)
        {
            lock (scan)
            {
                var suffix = scan.Failed > 0 ? $" · {scan.Failed} com falha" : "";
                return $"Testando: {scan.Done} de {scan.Total} · {scan.Ok} ok{suffix}";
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
            return total == 1 ? (failed == 0 ? "A câmera está funcionando." : "A câmera está sem vídeo.") : failed == 0 ? $"Todas as {total} câmeras funcionando." : $"{ok} de {total} câmeras funcionando · {failed} sem vídeo.";
        }
        return checkedCount > 0
            ? $"{ok} de {checkedCount} câmeras funcionando · teste incompleto."
            : $"{total} câmeras · ainda não testadas.";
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

    /// <summary>
    /// Câmera que já está no mosaico não precisa de outra conexão com o DVR: a imagem ao vivo prova que ela funciona.
    /// Devolve null quando não há vídeo ao vivo dela ou ele não abriu; aí vale o teste separado.
    /// </summary>
    private async Task<ChannelProbeResult?> CheckLiveSlotAsync(long deviceId, ushort channel, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var slot = Slots.FirstOrDefault(s => s.IsStreaming && _slotStates[s.Index].Binding is { } binding && binding.Device == deviceId && binding.Channel == channel);
            if (slot is null) return null;
            if (slot.IsPlaying) return ChannelProbeResult.Success("Em exibição ao vivo.");
            if (slot.ConnectionState == LiveSlotConnectionState.NoSignal || Stopwatch.GetElapsedTime(started) >= LiveCheckTimeout) return null;
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Testa todos os canais informados (em paralelo limitado) e marca quais entregam vídeo.</summary>
    private async Task StartChannelScanAsync(long deviceId, IReadOnlyList<Channel> channels, int? autoFillLimit)
    {
        if (channels.Count == 0) return;
        var device = _allDevices.FirstOrDefault(d => d.Id == deviceId) ?? FindRow(deviceId)?.Device;
        if (device is null) return;
        var layoutBeforeScan = CaptureSlotBindings();
        var epoch = _layoutEpoch;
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
            using var probes = new SemaphoreSlim(ScanConcurrency);
            async Task CheckAsync(Channel channel)
            {
                ChannelProbeResult result;
                try
                {
                    if (await CheckLiveSlotAsync(deviceId, channel.Number, cts.Token) is { } live) result = live;
                    else
                    {
                        await probes.WaitAsync(cts.Token);
                        try { result = await _channelProbe.ProbeAsync(device, channel, cts.Token); }
                        finally { probes.Release(); }
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { AppLog.Warn("Falha inesperada ao verificar um canal.", ex); result = ChannelProbeResult.Failure(FriendlyError.Text(ex)); }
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
            await Task.WhenAll(queue.Select(CheckAsync).ToArray());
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
                    isWorking = true;
                }
                if (isWorking) workingSet.Add(channel.Number);
            }
            lock (state) { state.Ok = workingSet.Count; state.Failed = state.Total - state.Ok; }
            RaiseChannelScanUi();
            var working = queue.Where(c => workingSet.Contains(c.Number)).ToList();
            if (autoFillLimit is { } limit && working.Count > 0 && epoch == _layoutEpoch)
            {
                var latest = _allDevices.FirstOrDefault(d => d.Id == deviceId) ?? device;
                ApplyScanResultsToLayout(deviceId, latest, working, limit, layoutBeforeScan);
            }
            if (FindRow(deviceId)?.State == DeviceConnectionState.Online)
                ResumeStoppedSlotsForDevice(deviceId, workingSet);
            var name = FindRow(deviceId)?.Name ?? device.Config.Name;
            Status = $"{name}: {state.Ok} de {state.Total} câmeras funcionando.";
            RaiseChannelScanUi();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status = $"Falha ao testar as câmeras: {ex.Message}"; AppLog.Warn("Falha ao verificar canais.", ex); }
        finally
        {
            state.Running = false;
            var stillOwner = false;
            lock (_scanGate)
            {
                if (ReferenceEquals(_channelScans.GetValueOrDefault(deviceId), state)) { _channelScans.Remove(deviceId); stillOwner = true; }
            }
            // Cancelar, falhar ou ser substituído não pode deixar canais presos em "Testando câmera…".
            if (stillOwner) ClearPendingChannelChecks(deviceId, channels);
            cts.Dispose();
            RaiseChannelScanUi();
        }
    }

    private void ClearPendingChannelChecks(long deviceId, IReadOnlyList<Channel> channels)
    {
        if (FindRow(deviceId) is not { } row) return;
        var numbers = channels.Select(c => c.Number).ToHashSet();
        SidebarChannelViewModel[] pending;
        lock (_scanGate)
            pending = [.. row.Channels.Where(c => numbers.Contains(c.Number) && !_channelHealth.ContainsKey((deviceId, c.Number)))];
        foreach (var channel in pending) channel.SetUnknown();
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
            Status = "Aguarde a lista de câmeras do equipamento.";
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

    /// <summary>Chamado pela janela. Minimizada por mais de MinimizedSuspendAfter, encerra os vídeos ao vivo; ao restaurar, retoma.</summary>
    public void SetWindowMinimized(bool minimized)
    {
        if (_windowMinimized == minimized) return;
        _windowMinimized = minimized;
        UpdateLiveNeed();
        UpdateSleepInhibition();
    }

    /// <summary>Único ponto que liga um vídeo ao vivo. Se a posição está parada por não aparecer, guarda o pedido para quando ela voltar.</summary>
    private void StartSlot(int index, Device device, Binding binding, QualityMode mode, long generation)
    {
        if (_idleSlots[index])
        {
            _heldSlots.Add(index);
            Slots[index].Attach(binding, "Pausado enquanto não aparece na tela.");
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
        if (_slotStates[slot.Index].Binding is not { } binding) return;
        MarkChannelLive(binding.Device, binding.Channel);
        ResumeStoppedSlotsForDevice(binding.Device);
        NoticeHeavyCodec(slot);
    }

    /// <summary>Câmera com imagem na tela está funcionando, mesmo que o último teste tenha falhado.</summary>
    private void MarkChannelLive(long deviceId, ushort channel)
    {
        var result = ChannelProbeResult.Success("Em exibição ao vivo.");
        lock (_scanGate)
        {
            if (_channelHealth.TryGetValue((deviceId, channel), out var known) && known.Ok) return;
            _channelHealth[(deviceId, channel)] = result;
        }
        ApplyChannelHealth(deviceId, channel, result);
        RaiseChannelScanUi();
    }

    private void AssignSlotInternal(Device device, ushort channelNumber, int slot, QualityMode? qualityOverride = null)
    {
        if (slot is < 0 or >= Layouts.Capacity) return;
        var channel = device.Config.Channels.FirstOrDefault(c => c.Number == channelNumber);
        if (channel is null) { Status = "Câmera não encontrada no cadastro."; return; }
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
    /// <summary>Câmera do tile, para o menu de gravação no PC.</summary>
    public (long Device, ushort Channel)? SlotCamera(int slotIndex) =>
        slotIndex is >= 0 and < Layouts.Capacity && _slotStates[slotIndex].Binding is { } binding ? (binding.Device, binding.Channel) : null;

    public void OpenRecordingForSlot(int slotIndex, DateTime? localNow = null)
    {
        if (slotIndex is < 0 or >= Layouts.Capacity) return;
        var state = _slotStates[slotIndex];
        if (state.Binding is not { } binding) return;
        var device = _allDevices.FirstOrDefault(d => d.Id == binding.Device);
        if (device is null) return;
        OpenRecording(device, binding.Channel, localNow);
    }

    public void OpenRecording(Device device, ushort channel, DateTime? localNow = null)
    {
        if (IsTvMode) IsTvMode = false;
        ShowPlayback();
        Playback.UpdateDevices(_allDevices);
        _ = Playback.OpenRecordingAsync(device, channel, localNow);
    }

    private void CloseSlotInternal(int slot)
    {
        if (slot is < 0 or >= Layouts.Capacity) return;
        _pendingBulk = null;
        _slotStates[slot].Clear();
        Slots[slot].Stop();
        if (TileExpanded && slot == SelectedSlot) TileExpanded = false;
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
    }

    public void CloseSlot(int slot)
    {
        StopRotation(restore: false);
        CloseSlotInternal(slot);
        OnPropertyChanged(nameof(ActiveVideos)); OnPropertyChanged(nameof(CanStopAll)); OnPropertyChanged(nameof(CanCloseSelected));
    }

    [RelayCommand] private void CloseSelected() => CloseSlot(SelectedSlot);

    [RelayCommand]
    private void StopAllSlots()
    {
        StopRotation(restore: false);
        _pendingBulk = null;
        for (var i = 0; i < Layouts.Capacity; i++) { _slotStates[i].Clear(); Slots[i].Stop(); }
        TileExpanded = false;
        UpdateVisibility(); UpdateSelection(); RaiseLiveDerived();
        OnPropertyChanged(nameof(ActiveVideos)); OnPropertyChanged(nameof(CanStopAll)); OnPropertyChanged(nameof(CanCloseSelected));
    }

    public void CloseSlotsForDevice(long deviceId)
    {
        for (var i = 0; i < Layouts.Capacity; i++)
            if (_slotStates[i].Binding is { } binding && binding.Device == deviceId) CloseSlotInternal(i);
        OnPropertyChanged(nameof(ActiveVideos)); OnPropertyChanged(nameof(CanStopAll)); OnPropertyChanged(nameof(CanCloseSelected));
    }

    public void SelectSlot(int slot)
    {
        if (slot is < 0 or >= Layouts.Capacity) return;
        SelectedSlot = slot;
    }

    /// <summary>Fecha o diálogo/overlay mais recente com Esc; retorna true se algo foi fechado.</summary>
    public bool HandleEscape()
    {
        if (IsRecoveryOpen) { IsRecoveryOpen = false; return true; }
        if (IsShortcutsOpen) { IsShortcutsOpen = false; return true; }
        if (IsTvMode) { IsTvMode = false; return true; }
        if (IsLayoutChooserOpen) { IsLayoutChooserOpen = false; return true; }
        if (IsViewsOpen) { IsViewsOpen = false; return true; }
        if (DeleteDialogOpen) { DeleteDialogOpen = false; return true; }
        if (ImportDialog.IsOpen) { ImportDialog.Close(); return true; }
        if (ExportDevices.IsOpen) { ExportDevices.Close(); return true; }
        if (DeviceDialog.IsOpen) { DeviceDialog.Cancel(); return true; }
        if (Playback.Export.IsOpen) { Playback.Export.CloseOrCancelCommand.Execute(null); return true; }
        if (Playback.Calendar.IsOpen) { Playback.Calendar.Close(); return true; }
        return false;
    }

    public bool HasOpenDialog => IsLayoutChooserOpen || IsViewsOpen || Playback.Calendar.IsOpen || HasModalDialog;

    /// <summary>Janela que precisa de resposta antes de voltar ao resto do app.</summary>
    public bool HasModalDialog => DeleteDialogOpen || IsShortcutsOpen || IsRecoveryOpen || ImportDialog.IsOpen || ExportDevices.IsOpen || DeviceDialog.IsOpen || Playback.Export.IsOpen;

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
            ShowPhotoMessage($"Foto salva: {path}", false, "Abrir pasta", () => OpenPhotoFolder(path));
        }
        catch (Exception ex)
        {
            ShowPhotoMessage($"Não foi possível salvar a foto: {ex.Message}", true);
        }
    }

    private void OpenPhotoFolder(string path)
    {
        try { _filePicker.OpenFolder(Path.GetDirectoryName(path)!); }
        catch (Exception ex)
        {
            AppLog.Warn("Não foi possível abrir a pasta das fotos.", ex);
            ShowPhotoMessage($"Não foi possível abrir a pasta: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task RunToastAction()
    {
        var action = _toastAction;
        var asyncAction = _toastAsyncAction;
        CancelPhotoMessage();
        if (asyncAction is not null) await asyncAction();
        else action?.Invoke();
    }

    private void ShowPhotoMessage(string message, bool error) => ShowPhotoMessage(message, error, "", null);

    private void ShowPhotoMessage(string message, bool error, string actionText, Action? action)
        => ShowPhotoMessageCore(message, error, actionText, action, null);

    private void ShowPhotoMessageAsync(string message, bool error, string actionText, Func<Task>? asyncAction)
        => ShowPhotoMessageCore(message, error, actionText, null, asyncAction);

    private void ShowPhotoMessageCore(string message, bool error, string actionText, Action? action, Func<Task>? asyncAction)
    {
        ToastActionText = actionText;
        _toastAction = action;
        _toastAsyncAction = asyncAction;
        var previous = _photoMessageCts;
        _photoMessageCts = null;
        if (previous is not null) { try { previous.Cancel(); } catch { } previous.Dispose(); }
        PhotoMessage = message;
        IsPhotoMessageError = error;
        IsPhotoMessageVisible = true;
        var cts = new CancellationTokenSource();
        _photoMessageCts = cts;
        // Com botão, o aviso fica mais tempo, para dar tempo de clicar.
        // Erros ficam mais tempo na tela: quem opera precisa de tempo para ler e agir.
        var duration = error ? PhotoMessageDuration * 4 : action is null && asyncAction is null ? PhotoMessageDuration : PhotoMessageDuration * 3;
        _ = ClearPhotoMessageAsync(cts, duration);
    }

    private async Task ClearPhotoMessageAsync(CancellationTokenSource cts, TimeSpan duration)
    {
        try { await Task.Delay(duration, cts.Token).ConfigureAwait(false); }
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
        _toastAction = null;
        _toastAsyncAction = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
        IsPhotoMessageVisible = false;
    }

    [RelayCommand]
    private void ToggleExpand()
    {
        if (!TileExpanded && !CanCloseSelected) return;
        TileExpanded = !TileExpanded;
    }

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
        UpdateLiveTargets();
        UpdateLiveNeed();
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
        OnPropertyChanged(nameof(CanToggleExpand));
        OnPropertyChanged(nameof(CanStopAll));
        OnPropertyChanged(nameof(ExpandButtonText));
        RaiseStartCard();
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
        OnPropertyChanged(nameof(IsOtherLayout));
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
        StopRotation(restore: false);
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
        OnPropertyChanged(nameof(ShowStatusBar));
        RaiseStartCard();
        UpdateSleepInhibition();
        if (!value) return;
        IsLayoutChooserOpen = false;
        IsViewsOpen = false;
        TileExpanded = false;
        if (Page != "view") Page = "view";
    }

    // ---------- Ajustes mudados e ainda não salvos ----------

    private bool _savedStartup;

    /// <summary>Alguma opção da página Ajustes está diferente do que foi salvo.</summary>
    public bool HasUnsavedOptions => IsInitialized && (OptionRestore != _preferences.Restore || OptionStartup != _savedStartup
        || OptionAutoReopen != _preferences.AutoReopen || OptionPreventSleep != _preferences.PreventSleep || OptionGpu != _preferences.Gpu
        || OptionLiteModeIndex != LiteModeIndex(_preferences.LiteMode) || OptionThemeIndex != ThemeIndex(_preferences.Theme)
        || OptionShowCameraName != _preferences.View.ShowCameraName || OptionUpdatesIndex != UpdateModeIndex(_preferences.Updates));
    public string OptionsNotice => HasUnsavedOptions ? "Há mudanças que ainda não foram salvas." : OptionsMessage;

    partial void OnOptionRestoreChanged(bool value) => RaiseOptions();
    partial void OnOptionStartupChanged(bool value) => RaiseOptions();
    partial void OnOptionAutoReopenChanged(bool value) => RaiseOptions();
    partial void OnOptionPreventSleepChanged(bool value) => RaiseOptions();
    partial void OnOptionGpuChanged(bool value) => RaiseOptions();
    partial void OnOptionLiteModeIndexChanged(int value) => RaiseOptions();
    partial void OnOptionThemeIndexChanged(int value) => RaiseOptions();
    partial void OnOptionShowCameraNameChanged(bool value) => RaiseOptions();
    partial void OnOptionsMessageChanged(string value) => OnPropertyChanged(nameof(OptionsNotice));

    private void RaiseOptions()
    {
        if (HasUnsavedOptions) OptionsMessage = "";
        OnPropertyChanged(nameof(HasUnsavedOptions));
        OnPropertyChanged(nameof(OptionsNotice));
    }

    /// <summary>Volta a página Ajustes ao que está salvo.</summary>
    [RelayCommand]
    private void ResetOptions()
    {
        OptionRestore = _preferences.Restore;
        OptionAutoReopen = _preferences.AutoReopen;
        OptionPreventSleep = _preferences.PreventSleep;
        OptionGpu = _preferences.Gpu;
        OptionLiteModeIndex = LiteModeIndex(_preferences.LiteMode);
        OptionShowCameraName = _preferences.View.ShowCameraName;
        OptionThemeIndex = ThemeIndex(_preferences.Theme);
        OptionUpdatesIndex = UpdateModeIndex(_preferences.Updates);
        OptionStartup = _savedStartup;
    }

    private void OnSlotPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LiveSlotViewModel.IsStreaming) or nameof(LiveSlotViewModel.IsAssigned))
            UpdateSleepInhibition();
        if (e.PropertyName is nameof(LiveSlotViewModel.IsAssigned)) OnPropertyChanged(nameof(ShowStartCard));
        if (e.PropertyName is nameof(LiveSlotViewModel.IsZoomed)) UpdateLiveTargets();
    }

    /// <summary>Mantém o PC acordado enquanto alguma câmera do layout está aberta, mesmo reconectando; tela só no modo TV ou com as câmeras no segundo monitor.</summary>
    private void UpdateSleepInhibition()
    {
        // Vídeo parado só por não aparecer (outra página do app) ainda conta; com a janela minimizada, não.
        var active = _preferences.PreventSleep && (Slots.Any(s => s.IsAssigned && s.IsStreaming && s.Index < LayoutSize) || (!_windowMinimized && _heldSlots.Any(i => Slots[i].IsAssigned)));
        _sleepInhibitor.Update(active || (_preferences.PreventSleep && LocalRecording.IsActive), active && (IsTvMode || IsSecondScreenOpen));
    }

    /// <summary>Linha de saúde periódica (uma por hora no app): memória, handles, FFmpeg e câmeras com imagem.</summary>
    public string BuildHealthLine()
    {
        long memory = 0; var handles = 0;
        try { using var process = Process.GetCurrentProcess(); memory = process.WorkingSet64; handles = process.HandleCount; } catch { }
        var ffmpeg = FfmpegProcess.ActiveCount;
        var withImage = Slots.Count(s => s.IsAssigned && s.IsPlaying && s.Index < LayoutSize);
        return $"Saúde: memória {memory / (1024d * 1024d):0.0} MB, handles {handles}, processos FFmpeg {ffmpeg}, câmeras com imagem {withImage}/{ActiveVideos}, gravação: {LocalRecording.Summary}";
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
        foreach (var slot in Slots) slot.ShowCameraName = _preferences.View.ShowCameraName;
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
        UpdateSystemSummary();
        var active = Slots.Where(s => s.IsVisible && s.IsAssigned).ToList();
        if (active.Count == 0) { LiveSummary = "Nenhuma câmera ao vivo"; return; }
        var playing = active.Where(s => s.IsPlaying).ToList();
        var fps = playing.Sum(s => s.CurrentFps);
        var kbps = playing.Sum(s => s.CurrentBitrateKbps);
        var parts = new List<string> { $"{playing.Count}/{active.Count} ao vivo" };
        if (fps > 0.5) parts.Add($"{fps:0} fps");
        if (kbps > 1) parts.Add(kbps >= 1000 ? $"{kbps / 1000:0.0} Mbps" : $"{kbps:0} kbps");
        if (active.Count > playing.Count) parts.Add($"{active.Count - playing.Count} sem imagem");
        LiveSummary = string.Join(" · ", parts);
    }

    private void UpdateSelectedStreamStatus()
    {
        if (Slots.Count == 0) return;
        var slot = Slots[Math.Clamp(SelectedSlot, 0, Slots.Count - 1)];
        UpdateSelectedStreamTexts(slot);
        UpdateStatusFields(slot);
    }

    private void UpdateSelectedStreamTexts(LiveSlotViewModel slot)
    {
        IsSelectedStreamLive = slot.IsPlaying;
        if (!slot.IsAssigned)
        {
            SelectedStreamState = "Livre";
            SelectedStreamTitle = $"Posição {slot.Index + 1} · sem câmera";
            SelectedStreamTechnical = "Clique num vídeo para ver os dados da transmissão.";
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

    /// <summary>O que será reaberto na próxima vez. Durante o rodízio, vale a tela de antes dele, não o grupo do momento.</summary>
    private ViewPreferences SnapshotView()
    {
        if (!IsRotating || RotationHome() is not { } home) return SnapshotCurrent();
        home.PanelWidth = ClampPanelWidth(PanelWidth);
        home.PanelVisible = IsPanelVisible;
        home.ShowCameraName = _preferences.View.ShowCameraName;
        return home;
    }

    private ViewPreferences SnapshotCurrent()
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
            ShowCameraName = _preferences.View.ShowCameraName,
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
    private async Task SaveOptions() => await SaveOptionsCoreAsync();

    private async Task<bool> SaveOptionsCoreAsync()
    {
        if (_savingOptions) return false;
        _savingOptions = true;
        try
        {
            var next = new Preferences { Restore = OptionRestore, Startup = StartupSupported && OptionStartup, Gpu = OptionGpu, Theme = ThemeName(OptionThemeIndex), View = SnapshotView(), AutoReopen = OptionAutoReopen, PreventSleep = OptionPreventSleep, LiteMode = LiteModeName(OptionLiteModeIndex), Updates = UpdateModeName(OptionUpdatesIndex) };
            next.View.ShowCameraName = OptionShowCameraName;
            // O I/O (registro/arquivo de autostart e SQLite) roda fora da thread da UI.
            await Task.Run(() =>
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
            });
            if (next.LiteMode != _preferences.LiteMode) _governor.Reset();
            _preferences = next;
            _savedStartup = next.Startup;
            if (_updates is not null) _updates.Mode = next.Updates;
            ApplyCameraNameOption();
            ApplyGpu(next.Gpu);
            UpdateLiveTargets();
            ApplyTheme();
            UpdateSleepInhibition();
            RaiseOptions();
            OptionsMessage = "Ajustes salvos. As câmeras abertas serão lembradas ao fechar.";
            return true;
        }
        catch (Exception ex) { OptionsMessage = $"Não foi possível salvar as opções: {ex.Message}"; AppLog.Warn("Não foi possível salvar as opções.", ex); return false; }
        finally { _savingOptions = false; }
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

    private static string NormalizeTheme(string? value) => value is "light" or "dark" or "sparxie" ? value : "system";
    private static string ThemeName(int index) => index switch { 1 => "light", 2 => "dark", 3 => "sparxie", _ => "system" };
    private static int ThemeIndex(string? value) => NormalizeTheme(value) switch { "light" => 1, "dark" => 2, "sparxie" => 3, _ => 0 };

    /// <summary>Aplica o tema efetivo (a linha de comando tem prioridade sobre a preferência salva).</summary>
    private void ApplyTheme()
    {
        App.ApplyTheme(EffectiveTheme);
    }

    // ---------- Navegação ----------

    partial void OnPageChanged(string? oldValue, string newValue)
    {
        var value = newValue;
        if (oldValue == "options" && HasUnsavedOptions) ShowPhotoMessageAsync("Os ajustes que você mudou não foram salvos.", false, "Salvar agora", SaveOptionsFromToastAsync);
        if (oldValue == "recording" && LocalRecording.HasUnsavedChanges) ShowPhotoMessageAsync("As mudanças na gravação não foram salvas.", false, "Salvar agora", SaveRecordingFromToastAsync);
        OnPropertyChanged(nameof(ShowStatusBar));
        OnPropertyChanged(nameof(IsViewPage)); OnPropertyChanged(nameof(IsPlaybackPage)); OnPropertyChanged(nameof(IsDevicesPage)); OnPropertyChanged(nameof(IsOptionsPage)); OnPropertyChanged(nameof(IsRecordingPage));
        IsLayoutChooserOpen = false;
        IsViewsOpen = false;
        UpdateLiveNeed();
        if (value == "options") _ = RefreshGpuStatusAsync();
        if (value != "playback") Playback.Calendar.Close();
    }

    private async Task SaveOptionsFromToastAsync()
    {
        var saved = await SaveOptionsCoreAsync();
        ShowPhotoMessage(saved ? "Ajustes salvos." : OptionsMessage, !saved);
    }

    private async Task SaveRecordingFromToastAsync()
    {
        try
        {
            await LocalRecording.SaveCommand.ExecuteAsync(null);
            var saved = !LocalRecording.HasUnsavedChanges;
            var text = LocalRecording.Message.Length > 0 ? LocalRecording.Message : saved ? "Gravação salva." : "As mudanças na gravação não foram salvas.";
            ShowPhotoMessage(text, !saved);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Não foi possível salvar a gravação pelo aviso.", ex);
            ShowPhotoMessage($"Não foi possível salvar a gravação: {ex.Message}", true);
        }
    }

    private void SetPage(string page) => Page = page;
    [RelayCommand] private void ShowView() => SetPage("view");
    [RelayCommand] private void ShowPlayback() => SetPage("playback");
    [RelayCommand] private void ShowDevices() => SetPage("devices");
    [RelayCommand] private void ShowRecording() => SetPage("recording");
    [RelayCommand] private void ShowOptions() => SetPage("options");

    partial void OnSelectedNavItemChanged(NavMenuItemViewModel? value)
    {
        if (value?.Tag is string tag)
        {
            SetPage(tag);
        }
    }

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

    public void EditDevice(DeviceRowViewModel row)
    {
        OnDeviceRowClicked(row);
        EditSelected();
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
        Playback.StopForDevice(id);
        CloseSlotsForDevice(id);
        await DisconnectDeviceAsync(id);
        ClearChannelHealth(id);
        Busy = true; Status = "Excluindo…";
        try
        {
            await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); store.Delete(id); });
            _discovered.Remove(id); _states.Remove(id); _stateDetails.Remove(id);
            await LocalRecording.DeviceDeleted(id);
            var list = await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); return store.List(); });
            _allDevices = list;
            RefreshDevices(null);
            Playback.UpdateDevices(_allDevices);
            LocalRecording.UpdateDevices(_allDevices);
            Status = "Equipamento excluído do cadastro.";
            if (_allDevices.Count == 0) await FindCopiesAsync(offer: false); else _ = KeepCopyAsync(changed: true);
        }
        catch (Exception ex) { Status = FriendlyStorage(ex); AppLog.Warn("Não foi possível excluir o dispositivo do cadastro.", ex); }
        finally { Busy = false; }
    }

    [RelayCommand] private void CancelDelete() => DeleteDialogOpen = false;

    [RelayCommand] private void OpenShortcuts() { if (!HasModalDialog) IsShortcutsOpen = true; }
    [RelayCommand] private void CloseShortcuts() => IsShortcutsOpen = false;

    private static string DeviceCount(int count) => count == 1 ? "1 equipamento" : $"{count} equipamentos";

    public async Task DisconnectDeviceAsync(long id)
    {
        CancelChannelScan(id);
        try { await _manager.DisconnectAsync(id); }
        catch (Exception ex) { Status = $"Não foi possível desconectar: {ex.Message}"; AppLog.Warn("Não foi possível desconectar o dispositivo.", ex); }
    }

    public async Task<bool> SaveDeviceAsync(long? editId, NewDevice device)
    {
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
            // Só derruba a sessão e os vídeos depois que o cadastro foi salvo de fato.
            if (editId is { } oldId)
            {
                Playback.StopForDevice(oldId);
                CloseSlotsForDevice(oldId);
                await DisconnectDeviceAsync(oldId);
                _discovered.Remove(oldId);
                ClearChannelHealth(oldId);
            }
            RefreshDevices(editId);
            _ = KeepCopyAsync(changed: true);
            if (editId is { } edited) LocalRecording.DeviceChanged(edited);
            Playback.UpdateDevices(_allDevices);
            LocalRecording.UpdateDevices(_allDevices);
            Status = count == 1 ? "1 equipamento salvo." : $"{count} equipamentos salvos.";
            return true;
        }
        catch (Exception ex) { Status = FriendlyStorage(ex); AppLog.Warn("Não foi possível salvar o dispositivo no cadastro.", ex); return false; }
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
        if (path.Length == 0) { Status = "Selecione o arquivo."; return; }
        var password = ImportDialog.Password;
        ImportDialog.Password = "";
        Busy = true; Status = "Salvando cadastro local…";
        try
        {
            var (count, repeated) = await Task.Run(() =>
            {
                var copy = path.EndsWith(".dvrnext", StringComparison.OrdinalIgnoreCase);
                var devices = copy ? DeviceTransfer.Import(File.ReadAllText(path), password) : SimNextZip.Import(path, password);
                using var store = DvrNextStore.Open(_options.DatabasePath);
                if (!copy) return (store.InsertBatch(devices), 0);
                // Ao voltar uma cópia, é normal que parte dos equipamentos ainda esteja aqui.
                var added = 0;
                foreach (var device in devices) try { added += store.InsertBatch([device]); } catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { }
                return (added, devices.Count - added);
            });
            var list = await Task.Run(() => { using var store = DvrNextStore.Open(_options.DatabasePath); return store.List(); });
            _allDevices = list;
            RefreshDevices(null);
            Playback.UpdateDevices(_allDevices);
            LocalRecording.UpdateDevices(_allDevices);
            ImportDialog.Close();
            _ = KeepCopyAsync(changed: true);
            Status = (count == 1 ? "1 equipamento salvo." : $"{count} equipamentos salvos.") + (repeated > 0 ? $" {repeated} já estava(m) no cadastro." : "");
        }
        catch (Exception ex) { Status = FriendlyStorage(ex); AppLog.Warn("Não foi possível importar o cadastro.", ex); }
        finally { Busy = false; }
    }

    [RelayCommand]
    private void OpenExportDevices()
    {
        if (Busy) return;
        if (_allDevices.Count == 0) { Status = "Cadastre um equipamento antes de salvar a cópia."; return; }
        DeviceDialog.Cancel(); DeleteDialogOpen = false; ImportDialog.Close();
        ExportDevices.Open();
    }

    [RelayCommand] private void CancelExportDevices() => ExportDevices.Close();

    /// <summary>Gera o arquivo que o DvrNext Server importa. As senhas dos DVRs vão cifradas com a senha escolhida.</summary>
    [RelayCommand]
    private async Task ExportDevicesAsync()
    {
        if (Busy) return;
        var password = ExportDevices.Password;
        if (password.Length < DeviceTransfer.MinimumPassword) { ExportDevices.Error = $"Use uma senha de {DeviceTransfer.MinimumPassword} letras ou mais."; return; }
        if (password != ExportDevices.Repeat) { ExportDevices.Error = "As senhas não são iguais."; return; }
        ExportDevices.Error = "";
        Busy = true;
        try
        {
            var path = await _filePicker.PickSaveDevicesAsync("dvrs.dvrnext");
            if (string.IsNullOrWhiteSpace(path)) return;
            var count = await Task.Run(() =>
            {
                using var store = DvrNextStore.Open(_options.DatabasePath);
                var devices = store.List().Select(d => Core.NewDevice.Create(d.Config, store.Password(d.Id))).ToList();
                File.WriteAllText(path, DeviceTransfer.Export(devices, password));
                return devices.Count;
            });
            ExportDevices.Close();
            Status = $"{DeviceCount(count)} na cópia. Guarde o arquivo em outro disco ou importe na página do servidor.";
        }
        catch (Exception ex) { ExportDevices.Error = "Não foi possível salvar a cópia: " + FriendlyStorage(ex); AppLog.Warn("Não foi possível exportar o cadastro.", ex); }
        finally { Busy = false; }
    }

    [RelayCommand] private void CancelImport() { if (!Busy) ImportDialog.Close(); }

    private static string FriendlyStorage(Exception ex) => ex switch
    {
        DeviceValidationException validation => validation.Message,
        ImportException import => import.Message,
        DeviceTransferException transfer => transfer.Message,
        InvalidOperationException invalid => invalid.Message,
        SqliteException { SqliteErrorCode: 19 } => "Já existe um equipamento com estes dados (endereço, porta, usuário e fabricante).",
        _ => ex.Message,
    };

    // ---------- Eventos da sessão de dispositivos ----------

    private void OnManagerStateChanged(DeviceStateChange change) => UiDispatch.Post(() => ApplyDeviceState(change));

    private void ApplyDeviceState(DeviceStateChange change)
    {
        var hadPrevious = _states.TryGetValue(change.Id, out var previous);
        var changed = !hadPrevious || previous.State != change.State || !string.Equals(previous.Message, change.Message, StringComparison.Ordinal);
        var device = _allDevices.FirstOrDefault(d => d.Id == change.Id);
        if (changed && device?.Config.IsServer == true)
        {
            var serverName = device.Config.Name;
            if (change.State == DeviceConnectionState.Reconnecting && hadPrevious && previous.State == DeviceConnectionState.Online)
                ShowPhotoMessage($"O servidor {serverName} saiu do ar. Tentando conectar de novo…", true);
            else if (change.State == DeviceConnectionState.Error && (!hadPrevious || previous.State != DeviceConnectionState.Error))
                ShowPhotoMessage(previous.State == DeviceConnectionState.Online && !change.Message.Contains("Autenticação", StringComparison.OrdinalIgnoreCase)
                    ? $"O servidor {serverName} saiu do ar. {change.Message}"
                    : $"Sem conexão com o servidor {serverName}: {change.Message}", true);
            else if (change.State == DeviceConnectionState.Online && hadPrevious && previous.State is DeviceConnectionState.Reconnecting or DeviceConnectionState.Error)
                ShowPhotoMessage($"O servidor {serverName} voltou.", false);
        }
        _states[change.Id] = (change.State, change.Message);
        if (change.Detail.Length > 0) _stateDetails[change.Id] = change.Detail; else _stateDetails.Remove(change.Id);
        var row = Devices.FirstOrDefault(r => r.Id == change.Id);
        row?.ApplyState(change.State, change.Message);
        if (changed)
        {
            var name = row?.Name ?? _allDevices.FirstOrDefault(d => d.Id == change.Id)?.Config.Name ?? $"#{change.Id}";
            AppLog.Info($"Dispositivo '{name}' (id {change.Id}): estado {change.State} — {(change.Detail.Length > 0 ? change.Detail : change.Message)}");
        }
        if (change.State is DeviceConnectionState.Error or DeviceConnectionState.Offline && _pendingBulk is { } pending && pending.DeviceId == change.Id)
            _pendingBulk = null;
        if (SelectedRow?.Id == change.Id) ConnectionMessage = change.Message;
        RaiseStartCard();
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
            LocalRecording.UpdateDevices(_allDevices);
        }
        catch (Exception ex) { Status = $"Não foi possível atualizar a lista de câmeras: {ex.Message}"; AppLog.Warn("Não foi possível sincronizar canais.", ex); }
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
        _closed = true;
        WaitForPendingWrites(TimeSpan.FromSeconds(2));
        CancelRotation();
        CancelPhotoMessage();
        _minimizedCts?.Cancel();
        try
        {
            var next = new Preferences { Restore = _preferences.Restore, Startup = _preferences.Startup, AutoReopen = _preferences.AutoReopen, PreventSleep = _preferences.PreventSleep, LiteMode = _preferences.LiteMode, Updates = _preferences.Updates, Gpu = _preferences.Gpu, Theme = _preferences.Theme, View = SnapshotView() };
            using var store = DvrNextStore.Open(_options.DatabasePath);
            store.SetSetting("preferences", next.Serialize());
        }
        catch (Exception ex) { AppLog.Warn("Não foi possível salvar as preferências ao fechar.", ex); }
        CancelAllChannelScans();
        foreach (var slot in Slots) slot.CancelStreaming();
        _sleepInhibitor.Dispose();
        _ = Playback.DisposeAsync().AsTask();
        _ = _manager.DisposeAsync().AsTask();
        // Dá tempo de o FFmpeg fechar o último arquivo; se não der, o MP4 fragmentado continua legível.
        try { Task.Run(() => LocalRecording.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(4)); }
        catch (AggregateException ex) { AppLog.Warn("Falha ao encerrar a gravação.", ex); }
    }

    public async ValueTask DisposeAsync()
    {
        CancelRotation();
        CancelPhotoMessage();
        _minimizedCts?.Cancel();
        CancelAllChannelScans();
        await FlushPendingWritesAsync().ConfigureAwait(false);
        foreach (var slot in Slots) { slot.PropertyChanged -= OnSlotPropertyChanged; slot.Dispose(); }
        _sleepInhibitor.Dispose();
        _decoderCache.Dispose();
        await LocalRecording.DisposeAsync().ConfigureAwait(false);
        await _manager.DisposeAsync().ConfigureAwait(false);
        await Playback.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Espera as gravações de tela/segundo monitor iniciadas em segundo plano (chamado ao fechar).</summary>
    private void WaitForPendingWrites(TimeSpan timeout)
    {
        try { Task.WhenAll(_viewsWrite, _secondScreenWrite).Wait(timeout); }
        catch (Exception ex) { AppLog.Warn("Não foi possível concluir gravações pendentes ao fechar.", ex); }
    }

    private async Task FlushPendingWritesAsync()
    {
        try { await Task.WhenAll(_viewsWrite, _secondScreenWrite).ConfigureAwait(false); }
        catch (Exception ex) { AppLog.Warn("Não foi possível concluir gravações pendentes.", ex); }
    }
}
