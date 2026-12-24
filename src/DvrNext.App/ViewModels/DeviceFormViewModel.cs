using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

public sealed partial class DeviceFormViewModel : ObservableObject
{
    private sealed record ProbeSnapshot(long? Existing, ConnectionMode? Connection, string Address, string? Serial, int Port, string Username, Manufacturer Manufacturer, string Password);

    private readonly MainWindowViewModel _owner;
    private CancellationTokenSource? _probeCts;
    private ProbeSnapshot? _testedInput;
    private IReadOnlyList<Channel>? _testedChannels;

    public DeviceFormViewModel(MainWindowViewModel owner) => _owner = owner;
    public MainWindowViewModel Owner => _owner;
    public IReadOnlyList<string> ManufacturerOptions { get; } = ["Intelbras / Dahua", "Jufeng / Xiongmai"];
    public string TestButtonText => TestingDevice ? "Testando…" : "Testar conexão";
    public string SaveButtonText => _owner.Busy ? "Aguarde…" : "Salvar";
    public bool HasProbeMessage => ProbeMessage.Length > 0;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _title = "Novo dispositivo";
    [ObservableProperty] private long? _editId;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private string _serial = "";
    [ObservableProperty] private string _port = "37777";
    [ObservableProperty] private int _manufacturerIndex;
    [ObservableProperty] private string _username = "admin";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _channelCount = "16";
    [ObservableProperty] private bool _useIp;
    [ObservableProperty] private bool _useSerial = true;
    [ObservableProperty] private bool _testingDevice;
    [ObservableProperty] private string _probeMessage = "";
    [ObservableProperty] private string _passwordPlaceholder = "Senha do dispositivo";

    public bool ShowIpField => UseIp;
    public bool ShowSerialField => UseSerial;
    public bool ShowNoConnectionHint => !UseIp && !UseSerial;
    public bool CanTest => IsOpen && !_owner.Busy && !TestingDevice && (UseIp || UseSerial);
    public bool CanSave => IsOpen && !_owner.Busy && !TestingDevice && (UseIp || UseSerial);
    public bool IsBothConnection => UseIp && UseSerial;

    private int ConnectionModeIndex => UseIp ? (UseSerial ? 2 : 0) : (UseSerial ? 1 : -1);
    private Manufacturer Maker => ManufacturerIndex == 0 ? Manufacturer.Dahua : Manufacturer.Jufeng;

    partial void OnUseIpChanged(bool value) => NotifyFormState();
    partial void OnUseSerialChanged(bool value) => NotifyFormState();
    partial void OnTestingDeviceChanged(bool value) => NotifyFormState();
    partial void OnIsOpenChanged(bool value) => NotifyFormState();
    partial void OnProbeMessageChanged(string value) => OnPropertyChanged(nameof(HasProbeMessage));

    private void NotifyFormState()
    {
        OnPropertyChanged(nameof(ShowIpField));
        OnPropertyChanged(nameof(ShowSerialField));
        OnPropertyChanged(nameof(ShowNoConnectionHint));
        OnPropertyChanged(nameof(IsBothConnection));
        OnPropertyChanged(nameof(CanTest));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(TestButtonText));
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
        EditId = null; IsEditing = false; Title = "Novo dispositivo";
        Name = ""; Address = ""; Serial = ""; Port = "37777"; ManufacturerIndex = 0;
        Username = "admin"; Password = ""; ChannelCount = "16";
        UseIp = false; UseSerial = true;
        PasswordPlaceholder = "Senha do dispositivo"; ProbeMessage = "";
        IsOpen = true; NotifyFormState();
    }

    public void OpenEdit(Device device)
    {
        CancelProbe();
        EditId = device.Id; IsEditing = true; Title = "Editar dispositivo";
        Name = device.Config.Name;
        Address = device.Config.Connection == ConnectionMode.P2p ? "" : device.Config.Address;
        Serial = device.Config.Connection == ConnectionMode.P2p ? device.Config.Address : device.Config.Serial ?? "";
        Port = device.Config.Port.ToString(CultureInfo.InvariantCulture);
        ManufacturerIndex = device.Config.Manufacturer == Manufacturer.Dahua ? 0 : 1;
        Username = device.Config.Username; Password = "";
        ChannelCount = Math.Max(1, device.Config.Channels.Count).ToString(CultureInfo.InvariantCulture);
        UseIp = device.Config.Connection == ConnectionMode.Address;
        UseSerial = device.Config.Connection == ConnectionMode.P2p || device.Config.Serial is not null;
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
            Serial = mode == 2 ? serialText : null,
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
        if (error is not null || draft is null || snapshot is null) { ProbeMessage = error ?? "Confira os dados do dispositivo."; return; }
        var password = Password;
        if (password.Length == 0 && EditId is { } existingId)
        {
            try { password = _owner.GetPassword(existingId) ?? ""; }
            catch (Exception ex) { AppLog.Warn("Não foi possível ler a senha do dispositivo para o teste.", ex); ProbeMessage = $"Falha no teste: {DeviceSessionManager.Friendly(ex)}"; return; }
        }
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        TestingDevice = true;
        ProbeMessage = "Testando conexão e consultando canais…";
        try
        {
            var result = await Task.Run(() => DeviceProbe.ProbeAsync(draft, password, cts.Token), cts.Token);
            if (_probeCts != cts || !IsOpen) return;
            TestingDevice = false;
            var (_, current, _) = ReadProbeInput();
            if (current != snapshot) { _testedInput = null; _testedChannels = null; ProbeMessage = "Os dados foram alterados. Teste a conexão novamente."; return; }
            _testedInput = snapshot;
            _testedChannels = result.Channels;
            ChannelCount = result.Channels.Count.ToString(CultureInfo.InvariantCulture);
            ProbeMessage = DeviceProbe.Message(result.Channels.Count, result.Route);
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
            ProbeMessage = $"Falha no teste: {DeviceSessionManager.Friendly(ex)}";
        }
        finally
        {
            if (_probeCts == cts) { _probeCts = null; cts.Dispose(); }
        }
    }

    [RelayCommand]
    private void CancelTest() => CancelProbe();

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_owner.Busy || TestingDevice) return;
        var mode = ConnectionModeIndex;
        if (mode < 0) { _owner.Status = "Marque IP, serial ou ambos para continuar."; return; }
        if (!ushort.TryParse(Port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0 ||
            !ushort.TryParse(ChannelCount.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 1024)
        {
            _owner.Status = "Confira a porta (1–65535) e o número de canais (1–1024).";
            return;
        }
        var existing = EditId is { } id ? _owner.FindDevice(id) : null;
        var channels = new List<Channel>(count);
        for (var number = 0; number < count; number++)
        {
            var local = existing?.Config.Channels.FirstOrDefault(c => c.Number == number);
            channels.Add(new Channel((ushort)number, local?.Name ?? $"Canal {number + 1:00}"));
        }
        var draft = new DeviceDraft
        {
            Serial = mode == 2 ? Serial.Trim() : null,
            Connection = mode == 1 ? ConnectionMode.P2p : ConnectionMode.Address,
            Name = Name.Trim(),
            Address = (mode == 1 ? Serial : Address).Trim(),
            Port = port,
            Username = Username.Trim(),
            Manufacturer = Maker,
            Channels = channels,
        };
        var (_, currentSnapshot, _) = ReadProbeInput();
        if (_testedInput is not null && currentSnapshot == _testedInput && _testedChannels is { } tested && tested.Count == count)
        {
            draft.Channels = tested.Select(channel =>
            {
                var local = existing?.Config.Channels.FirstOrDefault(c => c.Number == channel.Number);
                return new Channel(channel.Number, local?.Name ?? channel.Name);
            }).ToList();
        }
        try { draft.Validate(); }
        catch (DeviceValidationException ex) { _owner.Status = ex.Message; return; }
        var newDevice = NewDevice.Create(draft, Password);
        var editingId = EditId;
        CancelProbe();
        IsOpen = false; Password = "";
        await _owner.SaveDeviceAsync(editingId, newDevice);
    }
}
