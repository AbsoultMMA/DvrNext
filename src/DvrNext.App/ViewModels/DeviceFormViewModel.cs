using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

/// <summary>Uma câmera na lista de canais do cadastro do equipamento.</summary>
public sealed partial class ChannelEditRow : ObservableObject
{
    public ChannelEditRow(ushort number, string name)
    {
        Number = number;
        _name = name;
    }

    public ushort Number { get; }
    public string Label => $"{Number + 1:00}";
    public string AutomationName => $"Nome da câmera {Number + 1}";
    [ObservableProperty] private string _name;
}

public sealed partial class DeviceFormViewModel : ObservableObject
{
    private sealed record ProbeSnapshot(long? Existing, ConnectionMode? Connection, string Address, string? Serial, int Port, string Username, Manufacturer Manufacturer, string Password);

    private readonly MainWindowViewModel _owner;
    private readonly Dictionary<ushort, string> _channelNames = [];
    private bool _updatingChannels;
    private bool _countEditedByUser;
    private CancellationTokenSource? _probeCts;
    private ProbeSnapshot? _testedInput;
    private IReadOnlyList<Channel>? _testedChannels;

    public DeviceFormViewModel(MainWindowViewModel owner) => _owner = owner;
    public MainWindowViewModel Owner => _owner;
    public IReadOnlyList<string> ManufacturerOptions { get; } = ["Intelbras / Dahua", "Jufeng / Xiongmai", "Servidor DvrNext"];
    public string TestButtonText => TestingDevice ? "Testando…" : "Testar conexão";
    public string SaveButtonText => _owner.Busy ? "Aguarde…" : "Salvar";
    public bool HasProbeMessage => ProbeMessage.Length > 0;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _title = "Adicionar DVR ou câmera";
    [ObservableProperty] private long? _editId;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private string _serial = "";
    [ObservableProperty] private string _port = "37777";
    [ObservableProperty] private int _manufacturerIndex;
    [ObservableProperty] private string _username = "admin";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _channelCount = "16";
    [ObservableProperty] private bool _useIp = true;
    [ObservableProperty] private bool _useSerial;
    /// <summary>O acesso por serial (nuvem) não conecta; só aparece em cadastro importado que já tem um, para não perder o dado.</summary>
    [ObservableProperty] private bool _hasSerial;
    [ObservableProperty] private bool _testingDevice;
    [ObservableProperty] private string _probeMessage = "";
    [ObservableProperty] private string _passwordPlaceholder = "Senha do equipamento";
    public ObservableCollection<ChannelEditRow> ChannelRows { get; } = [];

    /// <summary>Um DvrNext Server: sempre por endereço, e as câmeras vêm dele.</summary>
    public bool IsServer => ManufacturerIndex == 2;
    public bool IsDvr => !IsServer;
    public bool ShowNoChannelRows => IsDvr && ChannelRows.Count == 0;
    public string PortLabel => IsServer ? "Porta" : "Porta de serviço";
    public bool ShowIpField => UseIp || IsServer;
    public bool ShowConnectionChoice => HasSerial && !IsServer;
    public bool ShowSerialField => UseSerial && !IsServer;
    public bool ShowNoConnectionHint => !UseIp && !UseSerial && !IsServer;
    public bool CanTest => IsOpen && !_owner.Busy && !TestingDevice && (UseIp || UseSerial || IsServer);
    public bool CanSave => IsOpen && !_owner.Busy && !TestingDevice && (UseIp || UseSerial || IsServer);
    public bool IsBothConnection => UseIp && UseSerial;

    private int ConnectionModeIndex => IsServer ? 0 : UseIp ? (UseSerial ? 2 : 0) : (UseSerial ? 1 : -1);
    private Manufacturer Maker => ManufacturerIndex != 1 ? Manufacturer.Dahua : Manufacturer.Jufeng;

    partial void OnManufacturerIndexChanged(int oldValue, int newValue)
    {
        // Só troca a porta se ela ainda for a sugerida pelo fabricante anterior.
        string[] suggested = ["37777", "34567", "8080"];
        if (newValue is >= 0 and < 3 && oldValue is >= 0 and < 3 && string.Equals(Port.Trim(), suggested[oldValue], StringComparison.Ordinal))
            Port = suggested[newValue];
        if (newValue != 2 && ChannelRows.Count == 0) PrepareDefaultChannels(ParseCount(ChannelCount) ?? 16);
        NotifyFormState();
    }
    partial void OnUseIpChanged(bool value) => NotifyFormState();
    partial void OnUseSerialChanged(bool value) => NotifyFormState();
    partial void OnTestingDeviceChanged(bool value) => NotifyFormState();
    partial void OnIsOpenChanged(bool value) => NotifyFormState();
    partial void OnProbeMessageChanged(string value) => OnPropertyChanged(nameof(HasProbeMessage));
    partial void OnChannelCountChanged(string value)
    {
        if (_updatingChannels) return;
        _countEditedByUser = true;
        if (IsDvr) ReconcileChannelRows(value);
    }

    private void NotifyFormState()
    {
        OnPropertyChanged(nameof(IsServer)); OnPropertyChanged(nameof(IsDvr)); OnPropertyChanged(nameof(PortLabel));
        OnPropertyChanged(nameof(ShowIpField));
        OnPropertyChanged(nameof(ShowConnectionChoice));
        OnPropertyChanged(nameof(ShowSerialField));
        OnPropertyChanged(nameof(ShowNoConnectionHint));
        OnPropertyChanged(nameof(IsBothConnection));
        OnPropertyChanged(nameof(CanTest));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(TestButtonText));
        OnPropertyChanged(nameof(ShowNoChannelRows));
    }

    public void RefreshCommands()
    {
        OnPropertyChanged(nameof(CanTest));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveButtonText));
    }

    public void OpenNew()
    {
        CancelProbe();
        _channelNames.Clear(); ChannelRows.Clear();
        _owner.Status = "";
        EditId = null; IsEditing = false; Title = "Adicionar DVR ou câmera";
        Name = ""; Address = ""; Serial = ""; ManufacturerIndex = 0; Port = "37777";
        Username = "admin"; Password = ""; ChannelCount = "16";
        UseIp = true; UseSerial = false; HasSerial = false;
        PasswordPlaceholder = "Senha do equipamento"; ProbeMessage = "";
        if (IsDvr) PrepareDefaultChannels(16);
        _countEditedByUser = false;
        IsOpen = true; NotifyFormState();
    }

    public void OpenEdit(Device device)
    {
        CancelProbe();
        _channelNames.Clear(); ChannelRows.Clear();
        _owner.Status = "";
        EditId = device.Id; IsEditing = true; Title = "Editar DVR ou câmera";
        Name = device.Config.Name;
        Address = device.Config.Connection == ConnectionMode.P2p ? "" : device.Config.Address;
        Serial = device.Config.Connection == ConnectionMode.P2p ? device.Config.Address : device.Config.IsServer ? "" : device.Config.Serial ?? "";
        ManufacturerIndex = device.Config.IsServer ? 2 : device.Config.Manufacturer == Manufacturer.Dahua ? 0 : 1;
        Port = device.Config.Port.ToString(CultureInfo.InvariantCulture);
        Username = device.Config.Username; Password = "";
        if (IsDvr) ResetChannels(device.Config.Channels);
        else ChannelCount = Math.Max(1, device.Config.Channels.Count).ToString(CultureInfo.InvariantCulture);
        _countEditedByUser = false;
        UseIp = device.Config.Connection == ConnectionMode.Address;
        UseSerial = device.Config.Connection == ConnectionMode.P2p || (device.Config.Serial is not null && !device.Config.IsServer);
        HasSerial = UseSerial;
        PasswordPlaceholder = "Vazio mantém a senha atual"; ProbeMessage = "";
        IsOpen = true; NotifyFormState();
    }

    public void Cancel()
    {
        CancelProbe();
        Password = ""; IsOpen = false; NotifyFormState();
    }

    [RelayCommand] private void CancelDialog() => Cancel();

    private void CancelProbe()
    {
        if (_probeCts is { } cts) { try { cts.Cancel(); } catch { } cts.Dispose(); }
        _probeCts = null; _testedInput = null; _testedChannels = null;
        TestingDevice = false; ProbeMessage = "";
    }

    private (DeviceDraft? Draft, ProbeSnapshot? Snapshot, string? Error) ReadProbeInput()
    {
        if (!UseIp && !UseSerial) return (null, null, "Marque IP, serial ou ambos para testar.");
        if (!ushort.TryParse(Port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort))
            return (null, null, "Confira a porta de serviço (1–65535).");
        var mode = ConnectionModeIndex;
        var serialText = Serial.Trim();
        var draft = new DeviceDraft
        {
            Name = "Teste de conexão",
            Connection = mode == 1 ? ConnectionMode.P2p : ConnectionMode.Address,
            Address = mode == 1 ? serialText : Address.Trim(),
            Serial = IsServer ? DeviceDraft.ServerMark : mode == 2 ? serialText : null,
            Port = parsedPort,
            Username = Username.Trim(),
            Manufacturer = Maker,
            Channels = [],
        };
        draft.NormalizeSerials();
        try { draft.Validate(); }
        catch (DeviceValidationException ex) { return (null, null, ex.Message); }
        var snapshot = new ProbeSnapshot(EditId, mode is 1 ? ConnectionMode.P2p : ConnectionMode.Address, draft.Address, draft.Serial, draft.Port, draft.Username, draft.Manufacturer, Password);
        return (draft, snapshot, null);
    }

    [RelayCommand]
    private async Task TestAsync()
    {
        if (_owner.Busy || TestingDevice) return;
        CancelProbe();
        var (draft, snapshot, error) = ReadProbeInput();
        if (error is not null || draft is null || snapshot is null) { ProbeMessage = error ?? "Confira os dados do equipamento."; return; }
        var password = Password;
        var existingId = EditId;
        var cts = new CancellationTokenSource();
        var probeToken = cts.Token;
        _probeCts = cts;
        TestingDevice = true;
        ProbeMessage = "Testando a conexão e procurando as câmeras…";
        try
        {
            string? passwordError = null;
            List<Channel>? probedChannels = null;
            var probedRoute = "";
            await Task.Run(async () =>
            {
                var pass = password;
                if (pass.Length == 0 && existingId is { } id)
                {
                    try { pass = _owner.GetPassword(id) ?? ""; }
                    catch (Exception ex)
                    {
                        AppLog.Warn("Não foi possível ler a senha do dispositivo para o teste.", ex);
                        passwordError = FriendlyError.Text(ex);
                        return;
                    }
                }
                var probed = await DeviceProbe.ProbeAsync(draft, pass, probeToken).ConfigureAwait(false);
                probedChannels = probed.Channels;
                probedRoute = probed.Route;
            }, probeToken);
            if (_probeCts != cts || !IsOpen) return;
            TestingDevice = false;
            if (passwordError is not null) { ProbeMessage = passwordError; return; }
            if (probedChannels is null) { ProbeMessage = "Confira os dados do equipamento."; return; }
            var (_, current, _) = ReadProbeInput();
            if (current != snapshot) { _testedInput = null; _testedChannels = null; ProbeMessage = "Os dados foram alterados. Teste a conexão novamente."; return; }
            _testedInput = snapshot;
            _testedChannels = probedChannels;
            if (IsDvr) MergeProbedChannels(probedChannels);
            else ChannelCount = probedChannels.Count.ToString(CultureInfo.InvariantCulture);
            ProbeMessage = DeviceProbe.Message(probedChannels.Count, probedRoute);
        }
        catch (OperationCanceledException)
        {
            // O testador foi cancelado ou substituído; a interface já foi limpa em CancelProbe.
        }
        catch (Exception ex)
        {
            if (_probeCts != cts || !IsOpen) return;
            AppLog.Warn("Falha no teste de conexão do dispositivo.", ex);
            TestingDevice = false;
            ProbeMessage = $"{FriendlyError.Text(ex)}\nPara o T.I.: {FriendlyError.Technical(ex)}";
        }
        finally
        {
            if (_probeCts == cts) { _probeCts = null; cts.Dispose(); }
        }
    }

    [RelayCommand]
    private void CancelTest() => CancelProbe();

    private static int? ParseCount(string? value) =>
        int.TryParse((value ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 1024 ? count : null;

    private void AddRow(ushort number, string name)
    {
        var row = new ChannelEditRow(number, name);
        row.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ChannelEditRow.Name)) _channelNames[row.Number] = row.Name; };
        ChannelRows.Add(row);
    }

    private void CaptureRows()
    {
        foreach (var row in ChannelRows) _channelNames[row.Number] = row.Name;
    }

    private void PrepareDefaultChannels(int count)
    {
        _updatingChannels = true;
        try
        {
            _channelNames.Clear(); ChannelRows.Clear();
            for (var number = 0; number < count; number++)
            {
                var id = (ushort)number;
                var name = ChannelNames.Default(id);
                _channelNames[id] = name;
                AddRow(id, name);
            }
            ChannelCount = Math.Max(1, count).ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(ShowNoChannelRows));
        }
        finally { _updatingChannels = false; }
    }

    private void ReconcileChannelRows(string? value)
    {
        if (_updatingChannels || ParseCount(value) is not { } count) return;
        CaptureRows();
        _updatingChannels = true;
        try
        {
            ChannelRows.Clear();
            for (var number = 0; number < count; number++)
            {
                var id = (ushort)number;
                var name = _channelNames.TryGetValue(id, out var existing) && !string.IsNullOrWhiteSpace(existing) ? existing : ChannelNames.Default(id);
                _channelNames[id] = name;
                AddRow(id, name);
            }
            OnPropertyChanged(nameof(ShowNoChannelRows));
        }
        finally { _updatingChannels = false; }
    }

    private void ResetChannels(IReadOnlyList<Channel> channels)
    {
        _updatingChannels = true;
        try
        {
            _channelNames.Clear(); ChannelRows.Clear();
            foreach (var channel in channels.OrderBy(c => c.Number))
            {
                var name = ChannelNames.Clean(channel.Name, channel.Number);
                _channelNames[channel.Number] = name;
                AddRow(channel.Number, name);
            }
            ChannelCount = Math.Max(1, channels.Count).ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(ShowNoChannelRows));
        }
        finally { _updatingChannels = false; }
    }

    /// <summary>Nomes do teste do DVR entram nos canais genéricos; nomes escolhidos pelo usuário continuam.</summary>
    private void MergeProbedChannels(IReadOnlyList<Channel> channels)
    {
        CaptureRows();
        _updatingChannels = true;
        try
        {
            var probedCount = Math.Max(1, channels.Count);
            // Num cadastro novo, o teste preenche a quantidade do DVR enquanto o usuário não a mudou;
            // num cadastro existente vale a quantidade já escolhida, para o teste não recriar canais removidos.
            var target = !_countEditedByUser && !IsEditing ? probedCount : ParseCount(ChannelCount) ?? probedCount;
            var byNumber = channels.GroupBy(c => c.Number).ToDictionary(g => g.Key, g => g.First());
            ChannelRows.Clear();
            for (var number = 0; number < target; number++)
            {
                var id = (ushort)number;
                var dvrName = byNumber.TryGetValue(id, out var channel) ? ChannelNames.Clean(channel.Name, id) : ChannelNames.Default(id);
                var local = _channelNames.TryGetValue(id, out var existing) ? existing : null;
                var name = local is not null && !ChannelNames.IsPlaceholder(local, id) ? local.Trim() : dvrName;
                _channelNames[id] = name;
                AddRow(id, name);
            }
            ChannelCount = target.ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(ShowNoChannelRows));
        }
        finally { _updatingChannels = false; }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_owner.Busy || TestingDevice) return;
        var mode = ConnectionModeIndex;
        if (mode < 0) { _owner.Status = "Marque IP, serial ou ambos para continuar."; return; }
        ushort count = 0;
        if (!ushort.TryParse(Port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0 ||
            (!IsServer && (!ushort.TryParse(ChannelCount.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out count) || count is < 1 or > 1024)))
        {
            _owner.Status = "Confira a porta (1–65535) e a quantidade de câmeras (1–1024).";
            return;
        }
        var existing = EditId is { } id ? _owner.FindDevice(id) : null;
        // As câmeras de um servidor vêm do teste ou da primeira conexão, com os números que ele usa.
        var sameServer = existing is { Config.IsServer: true };
        List<Channel> channels;
        if (IsServer)
        {
            channels = sameServer ? [.. existing!.Config.Channels] : [];
            var (_, currentSnapshot, _) = ReadProbeInput();
            if (!sameServer && _testedInput is not null && currentSnapshot == _testedInput && _testedChannels is { } tested)
                channels = [.. tested];
        }
        else
        {
            CaptureRows();
            channels = new List<Channel>(count);
            for (var number = 0; number < count; number++)
            {
                var channelNumber = (ushort)number;
                var name = _channelNames.TryGetValue(channelNumber, out var typed) && !string.IsNullOrWhiteSpace(typed)
                    ? typed.Trim()
                    : existing?.Config.Channels.FirstOrDefault(c => c.Number == channelNumber)?.Name ?? ChannelNames.Default(channelNumber);
                channels.Add(new Channel(channelNumber, name));
            }
        }
        var draft = new DeviceDraft
        {
            Serial = IsServer ? DeviceDraft.ServerMark : mode == 2 ? Serial.Trim() : null,
            Connection = mode == 1 ? ConnectionMode.P2p : ConnectionMode.Address,
            Name = Name.Trim(),
            Address = (mode == 1 ? Serial : Address).Trim(),
            Port = port,
            Username = Username.Trim(),
            Manufacturer = Maker,
            Channels = channels,
        };
        try { draft.Validate(); }
        catch (DeviceValidationException ex) { _owner.Status = ex.Message; return; }
        var newDevice = NewDevice.Create(draft, Password);
        var editingId = EditId;
        var saved = await _owner.SaveDeviceAsync(editingId, newDevice);
        if (!saved) return;
        CancelProbe();
        IsOpen = false; Password = "";
    }
}
