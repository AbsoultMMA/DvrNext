using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Diagnostics;
using Avalonia;
using ICSharpCode.SharpZipLib.Zip;
using DvrNext.App;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.App.Views;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.Tests;

public partial class AppFlowTests
{
    private sealed class NullPicker : IFilePickerService
    {
        public Task<string?> PickZipAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickSaveMp4Async(string suggestedName, string? currentPath) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string? currentPath) => Task.FromResult<string?>(null);
        public string? SaveDevicesPath { get; set; }
        public Task<string?> PickSaveDevicesAsync(string suggestedName) => Task.FromResult(SaveDevicesPath);
        public List<string> OpenedFolders { get; } = [];
        public void OpenFolder(string path) => OpenedFolders.Add(path);
    }

    private static string TempDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "simneo-app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "dvrnext.db");
    }

    private static MainWindowViewModel NewVm(string db, bool skipRestore = true, ISleepInhibitorBackend? sleepBackend = null) =>
        new(new AppOptions(db, false, null, skipRestore), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)), sleepBackend: sleepBackend);

    private static MainWindowViewModel NewVm(string db, IChannelProbe probe, bool skipRestore = true, ISleepInhibitorBackend? sleepBackend = null) =>
        new(new AppOptions(db, false, null, skipRestore), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)), channelProbe: probe, sleepBackend: sleepBackend);

    private sealed class FakeChannelProbe : IChannelProbe
    {
        public Dictionary<ushort, ChannelProbeResult> Results { get; } = [];
        public List<ushort> Probed { get; } = [];

        public Task<ChannelProbeResult> ProbeAsync(Device device, Channel channel, CancellationToken ct)
        {
            lock (Probed) Probed.Add(channel.Number);
            return Task.FromResult(Results.TryGetValue(channel.Number, out var result) ? result : ChannelProbeResult.Failure("Sem vídeo."));
        }
    }

    private static async Task<MainWindowViewModel> LoadedVmAsync(string db)
    {
        var vm = NewVm(db);
        await vm.InitializeAsync();
        Assert.True(vm.IsInitialized);
        Assert.Null(vm.InitializationError);
        return vm;
    }

    private static DeviceDraft Draft(string name, string address, params string[] channelNames)
    {
        var draft = new DeviceDraft { Name = name, Address = address, Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua };
        for (var i = 0; i < channelNames.Length; i++) draft.Channels.Add(new Channel((ushort)i, channelNames[i]));
        return draft;
    }

    private static void Seed(string db, params (string Name, string Address, string Password, string[] Channels)[] devices)
    {
        using var store = DvrNextStore.Open(db);
        var list = devices.Select(d => NewDevice.Create(Draft(d.Name, d.Address, d.Channels), d.Password)).ToList();
        store.InsertBatch(list);
    }

    private static void SeedLocal(string db, int port, string password, params string[] channelNames)
    {
        using var store = DvrNextStore.Open(db);
        var draft = new DeviceDraft { Name = "DVR Local", Address = "127.0.0.1", Port = port, Username = "admin", Manufacturer = Manufacturer.Dahua };
        for (var i = 0; i < channelNames.Length; i++) draft.Channels.Add(new Channel((ushort)i, channelNames[i]));
        store.InsertBatch([NewDevice.Create(draft, password)]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "Condição não satisfeita no prazo.");
    }

    private static async Task PumpUntilAsync(Func<bool> condition, int timeoutMs = 10000, string? message = null)
    {
        await WaitUntilAsync(condition, timeoutMs);
    }

    /// <summary>Executa os posts da UI inline: os testes sem cabeça não têm um laço de dispatcher do Avalonia.</summary>
    private sealed class InlineUi : IDisposable
    {
        private readonly Action<Action>? _previous;
        public InlineUi()
        {
            _previous = UiDispatch.PostOverride;
            UiDispatch.PostOverride = action => action();
        }
        public void Dispose() => UiDispatch.PostOverride = _previous;
    }

    internal static string CopyFakeFfmpeg(string mode)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "fakeffmpeg");
        var directory = Path.Combine(Path.GetTempPath(), "dvrnext-fake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        var extension = OperatingSystem.IsWindows() ? ".exe" : "";
        var original = Path.Combine(directory, "FakeFfmpeg" + extension);
        var destination = Path.Combine(directory, $"fake-ffmpeg-{mode}{extension}");
        File.Move(original, destination);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return destination;
    }

    private sealed class FakeFfmpegEnvironment : IDisposable
    {
        private readonly string? _previous;
        public string Directory { get; }
        public FakeFfmpegEnvironment(string mode = "live")
        {
            var executable = CopyFakeFfmpeg(mode);
            Directory = Path.GetDirectoryName(executable)!;
            _previous = Environment.GetEnvironmentVariable("DVRNEXT_FFMPEG");
            Environment.SetEnvironmentVariable("DVRNEXT_FFMPEG", executable);
        }
        public void Dispose() => Environment.SetEnvironmentVariable("DVRNEXT_FFMPEG", _previous);
    }

    private static List<(int Pid, string Channel)> ReadLiveStarts(string directory)
        => ReadLiveAttempts(directory).Select(a => (a.Pid, a.Channel)).ToList();

    private sealed record FakeAttempt(int Pid, string Channel, string Mode, string Quality, long StartedUnixMs);

    private static List<FakeAttempt> ReadLiveAttempts(string directory)
    {
        var result = new List<FakeAttempt>();
        foreach (var path in Directory.EnumerateFiles(directory, "live-*.log"))
        {
            try
            {
                var parts = File.ReadAllText(path).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 6 && parts[0] == "start" && int.TryParse(parts[1], out var pid) && long.TryParse(parts[5], out var started))
                    result.Add(new FakeAttempt(pid, parts[2], parts[3], parts[4], started));
            }
            catch (IOException) { }
        }
        return result.OrderBy(a => a.StartedUnixMs).ThenBy(a => a.Pid).ToList();
    }

    private static async Task WaitForFakeProcessesToExitAsync(string directory, int timeoutMs = 5000)
    {
        await WaitUntilAsync(() => ReadLiveAttempts(directory).All(a => !IsProcessAlive(a.Pid)), timeoutMs);
    }

    private static async Task<(Device Device, DeviceSessionManager Manager)> StartLocalLiveManagerAsync(FakeLegacyDvr dvr)
    {
        dvr.Channels = [new Channel(0, "Entrada")];
        var draft = new DeviceDraft { Name = "DVR Local", Address = "127.0.0.1", Port = dvr.Port, Username = "admin", Manufacturer = Manufacturer.Dahua, Channels = [new Channel(0, "Entrada")] };
        var device = new Device(1, draft);
        var manager = new DeviceSessionManager(_ => "test-only");
        manager.Connect(device);
        await PumpUntilAsync(() => manager.GetState(device.Id).State == DeviceConnectionState.Online, 5000, "O DVR sintético deveria ficar online.");
        return (device, manager);
    }

    private readonly record struct SleepCall(bool System, bool Display, int ThreadId);

    private sealed class RecordingSleepBackend : ISleepInhibitorBackend
    {
        private readonly object _gate = new();
        private readonly List<SleepCall> _calls = [];
        public bool Apply(bool keepSystemAwake, bool keepDisplayAwake)
        {
            lock (_gate) _calls.Add(new SleepCall(keepSystemAwake, keepDisplayAwake, Environment.CurrentManagedThreadId));
            return true;
        }
        public SleepCall[] Snapshot() { lock (_gate) return [.. _calls]; }
    }

    private static async Task WaitLastSleepAsync(RecordingSleepBackend backend, bool system, bool display, int timeoutMs = 5000)
    {
        await WaitUntilAsync(() => backend.Snapshot() is { Length: > 0 } calls && calls[^1].System == system && calls[^1].Display == display, timeoutMs);
        var last = backend.Snapshot()[^1];
        Assert.Equal(system, last.System); Assert.Equal(display, last.Display);
    }

    private static LiveSlotViewModel NewLocalLiveSlot(DeviceSessionManager manager, Func<string> ffmpegPath, LiveStreamPolicy policy, Func<long, ushort, bool>? isRegistered = null) =>
        new(0, new LiveStreamContext(manager, _ => "test-only", ffmpegPath, () => false, Policy: policy, IsRegistered: isRegistered));

    private static FakeChannelProbe WorkingProbeForFourChannels()
    {
        var probe = new FakeChannelProbe();
        for (ushort i = 0; i < 4; i++) probe.Results[i] = ChannelProbeResult.Success("H264 · 320×180 · CPU");
        return probe;
    }

    private static void AssignSwappedAuthTiles(MainWindowViewModel vm, Device device)
    {
        ushort[] mapping = [2, 0, 3, 1];
        for (var slot = 0; slot < 4; slot++) vm.AssignSlot(device, mapping[slot], slot);
        vm.SetSlotQuality(1, QualityMode.Hd);
    }

    private static void AssertSwappedAuthTiles(MainWindowViewModel vm)
    {
        Assert.Equal(new[] { "DVR Local · Pátio", "DVR Local · Entrada", "DVR Local · Recepção", "DVR Local · Garagem" },
            vm.Slots.Take(4).Select(s => s.Title));
        Assert.Equal(QualityMode.Hd, vm.SlotQualityOverride(1));
        Assert.Equal("HD", vm.Slots[1].QualityLabel);
        Assert.Equal("SD", vm.Slots[0].QualityLabel);
        Assert.All(vm.Slots.Take(4), s => Assert.Equal(LiveSlotConnectionState.Live, s.ConnectionState));
    }
    private static bool IsProcessAlive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    [Fact]
    public async Task Initialize_loads_devices_populates_sidebar_and_playback_and_filters_by_search()
    {
        var db = TempDb();
        Seed(db, ("Loja Centro", "192.0.2.20", "pw", ["Balcão", "Caixa"]), ("DVR Recepção", "192.0.2.10", "pw", ["Entrada", "Garagem", "Pátio"]));
        await using var vm = await LoadedVmAsync(db);
        Assert.Equal(2, vm.Devices.Count);
        Assert.Equal("DVR Recepção", vm.Devices[0].Name);
        Assert.Equal("Loja Centro", vm.Devices[1].Name);
        Assert.Equal("2 equipamentos · 5 câmeras", vm.Total);
        Assert.Equal(0, vm.SelectedIndex);
        Assert.Equal("DVR Recepção", vm.SelectedName);
        Assert.Equal("Intelbras / Dahua", vm.SelectedManufacturer);
        Assert.True(vm.Devices[0].IsExpanded);
        Assert.Equal(3, vm.Devices[0].Channels.Count);
        Assert.Equal("01   Entrada", vm.Devices[0].Channels[0].Text);
        Assert.False(vm.Busy);
        Assert.Equal("", vm.Status);
        Assert.Equal(["DVR Recepção", "Loja Centro"], vm.Playback.DeviceNames);
        Assert.Equal(3, vm.Playback.Channels.Count);
        Assert.Equal("Entrada", vm.Playback.Channels[0].Name);
        Assert.Equal(4, vm.LayoutSize);
        Assert.Equal("v0.55.0", vm.AppVersion);
        Assert.Equal(64, vm.Slots.Count);
        Assert.True(vm.Slots[0].IsVisible); Assert.True(vm.Slots[3].IsVisible); Assert.False(vm.Slots[4].IsVisible);
        vm.Search = "loja";
        Assert.Single(vm.Devices); Assert.Equal("Loja Centro", vm.SelectedName); Assert.Equal("2 equipamentos · 5 câmeras", vm.Total);
        vm.Search = "inexistente";
        Assert.Empty(vm.Devices); Assert.Equal(-1, vm.SelectedIndex); Assert.Null(vm.SelectedRow); Assert.True(vm.HasNoDevices);
        vm.Search = "";
        Assert.Equal(2, vm.Devices.Count);
    }

    [Fact]
    public async Task Device_dialog_saves_edits_and_validates_without_leaking_password_or_losing_it_on_edit()
    {
        var db = TempDb();
        await using var vm = await LoadedVmAsync(db);
        vm.NewDeviceCommand.Execute(null);
        var form = vm.DeviceDialog;
        Assert.True(form.IsOpen); Assert.Equal("Adicionar DVR ou câmera", form.Title);
        Assert.True(form.ShowIpField); Assert.False(form.ShowSerialField); Assert.False(form.ShowConnectionChoice); Assert.Equal("Canal 01", "Canal 01");
        form.Name = "DVR Teste"; form.UseIp = true; form.UseSerial = false; form.Address = "192.0.2.50"; form.Username = "admin"; form.Password = "segredo"; form.ChannelCount = "3";
        Assert.True(form.ShowIpField); Assert.False(form.ShowSerialField);
        await form.SaveCommand.ExecuteAsync(null);
        Assert.False(form.IsOpen);
        Assert.Single(vm.Devices);
        Assert.Equal("DVR Teste", vm.SelectedName);
        Assert.Equal("192.0.2.50:37777", vm.SelectedRow!.Endpoint);
        Assert.Equal(3, vm.SelectedRow.Channels.Count);
        Assert.Equal(["Canal 01", "Canal 02", "Canal 03"], vm.SelectedRow.Device.Config.Channels.Select(c => c.Name));
        Assert.Equal("1 equipamento salvo.", vm.Status);
        using (var store = DvrNextStore.Open(db)) { var d = store.List().Single(); Assert.Equal("segredo", store.Password(d.Id)); Assert.Equal(3, d.Config.Channels.Count); }

        vm.SelectedIndex = 0;
        vm.EditSelectedCommand.Execute(null);
        Assert.True(form.IsOpen); Assert.True(form.IsEditing); Assert.Equal("Editar DVR ou câmera", form.Title);
        Assert.Equal("Vazio mantém a senha atual", form.PasswordPlaceholder);
        Assert.Equal("", form.Password); Assert.Equal("192.0.2.50", form.Address); Assert.True(form.UseIp); Assert.False(form.UseSerial);
        form.Name = "DVR Editado"; form.ChannelCount = "2";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.False(form.IsOpen);
        Assert.Equal("DVR Editado", vm.SelectedName);
        Assert.Equal(["Canal 01", "Canal 02"], vm.Devices.Single().Device.Config.Channels.Select(c => c.Name));
        using (var store = DvrNextStore.Open(db)) { var d = store.List().Single(); Assert.Equal("segredo", store.Password(d.Id)); Assert.Equal(2, d.Config.Channels.Count); }

        vm.NewDeviceCommand.Execute(null);
        form.Name = "Inválido"; form.UseIp = true; form.UseSerial = false; form.Address = "rtsp://192.0.2.9";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.True(form.IsOpen); Assert.Contains("IP ou domínio", vm.Status);
        form.Address = "192.0.2.9"; form.Port = "0";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.True(form.IsOpen); Assert.Equal("Confira a porta (1–65535) e a quantidade de câmeras (1–1024).", vm.Status);
        form.Port = "37777"; form.ChannelCount = "0";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Confira a porta (1–65535) e a quantidade de câmeras (1–1024).", vm.Status);
        form.ChannelCount = "2"; form.UseIp = false; form.UseSerial = true; form.Serial = "serial-abc"; form.Name = "Somente Serial"; form.Password = "pw";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.False(form.IsOpen);
        var serial = vm.Devices.Single(d => d.Name == "Somente Serial");
        Assert.Equal(ConnectionMode.P2p, serial.Device.Config.Connection); Assert.Equal("SERIAL-ABC", serial.Device.Config.Address); Assert.Null(serial.Device.Config.Serial);
        vm.OnDeviceRowDoubleClicked(serial);
        Assert.True(form.ShowConnectionChoice); Assert.True(form.ShowSerialField); Assert.Equal("SERIAL-ABC", form.Serial);
        form.Cancel();
        Assert.Equal(2, vm.Devices.Count);
    }

    [Fact]
    public async Task Device_dialog_renames_channels_and_keeps_a_reduced_camera_list()
    {
        var db = TempDb();
        await using var vm = await LoadedVmAsync(db);
        vm.NewDeviceCommand.Execute(null);
        var form = vm.DeviceDialog;
        form.Name = "DVR Canais"; form.Address = "192.0.2.60"; form.Password = "pw"; form.ChannelCount = "3";
        Assert.Equal(3, form.ChannelRows.Count);
        form.ChannelRows[0].Name = "Portão";
        form.ChannelRows[1].Name = "   ";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.False(form.IsOpen);
        string[] names; long id;
        using (var store = DvrNextStore.Open(db))
        {
            var device = store.List().Single(); id = device.Id;
            names = [.. device.Config.Channels.Select(c => c.Name)];
        }
        Assert.Equal(["Portão", "Canal 02", "Canal 03"], names);

        vm.SelectedIndex = 0;
        vm.EditSelectedCommand.Execute(null);
        Assert.Equal("Portão", form.ChannelRows[0].Name);
        form.ChannelRows[1].Name = "Garagem"; form.ChannelCount = "2";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.False(form.IsOpen);
        using (var store = DvrNextStore.Open(db))
        {
            Assert.Equal(["Portão", "Garagem"], store.List().Single().Config.Channels.Select(c => c.Name));
            // O DVR continua informando quatro canais; o cadastro local mantém os dois escolhidos.
            store.SyncChannels(id, [new Channel(0, "Outro"), new Channel(1, "Canal 02"), new Channel(2, "Canal 03"), new Channel(3, "Canal 04")]);
            Assert.Equal(["Portão", "Garagem"], store.List().Single().Config.Channels.Select(c => c.Name));
        }
    }

    [Fact]
    public async Task Device_form_changes_suggested_port_by_manufacturer_and_keeps_custom_port()
    {
        var db = TempDb();
        await using var vm = await LoadedVmAsync(db);
        vm.NewDeviceCommand.Execute(null);
        var form = vm.DeviceDialog;
        Assert.Equal("37777", form.Port);
        form.ManufacturerIndex = 1;
        Assert.Equal("34567", form.Port);
        form.ManufacturerIndex = 2;
        Assert.Equal("8080", form.Port);
        form.ManufacturerIndex = 0;
        Assert.Equal("37777", form.Port);
        form.ManufacturerIndex = 1;
        form.Port = "45678";
        form.ManufacturerIndex = 0;
        Assert.Equal("45678", form.Port);
        form.ManufacturerIndex = 2;
        Assert.Equal("45678", form.Port);
        form.Cancel();
    }

    [Fact]
    public async Task Import_flow_persists_encrypted_password_and_reports_duplicate_or_wrong_password()
    {
        var db = TempDb();
        var folder = Path.GetDirectoryName(db)!;
        var zipPath = Path.Combine(folder, "export.zip");
        const string vector = "AAECAwQFBgcICQoLDA0OD9u15gqP8tvx0ziZlKmR9TQ7At0mL33qEy0/04gN4gmA";
        var xml = $"<ExportableSystemData><Devices><Device><Name>Importado</Name><MainIPAddress>192.0.2.90</MainIPAddress><Port>37777</Port><UserName>admin</UserName><Manufacturer>Dahua</Manufacturer><EncryptedPassword>{vector}</EncryptedPassword><Channels><Channel><Number>0</Number><Name>Portão</Name></Channel></Channels></Device></Devices></ExportableSystemData>";
        using (var file = File.Create(zipPath))
        using (var zip = new ZipOutputStream(file))
        {
            zip.Password = "teste";
            zip.PutNextEntry(new ZipEntry("devices.xml") { AESKeySize = 256 });
            var bytes = Encoding.UTF8.GetBytes(xml); zip.Write(bytes, 0, bytes.Length); zip.CloseEntry(); zip.Finish();
        }
        await using var vm = await LoadedVmAsync(db);
        Assert.True(vm.Busy == false);
        vm.ImportDialog.Open(zipPath);
        vm.ImportDialog.Password = "errada";
        await vm.ImportCommand.ExecuteAsync(null);
        Assert.Empty(vm.Devices); Assert.True(vm.ImportDialog.IsOpen); Assert.False(vm.Busy);
        Assert.Contains("Senha do ZIP incorreta", vm.Status);
        Assert.Equal("", vm.ImportDialog.Password);
        vm.ImportDialog.Password = "teste";
        await vm.ImportCommand.ExecuteAsync(null);
        Assert.Single(vm.Devices); Assert.Equal("Importado", vm.SelectedName); Assert.False(vm.ImportDialog.IsOpen);
        Assert.Equal("1 equipamento salvo.", vm.Status);
        Assert.Equal("Portão", vm.Playback.Channels.Single().Name);
        using (var store = DvrNextStore.Open(db)) { var d = store.List().Single(); Assert.Equal("camera-sintetica", store.Password(d.Id)); Assert.Equal("Portão", d.Config.Channels.Single().Name); }
        vm.ImportDialog.Open(zipPath); vm.ImportDialog.Password = "teste";
        await vm.ImportCommand.ExecuteAsync(null);
        Assert.Single(vm.Devices); Assert.True(vm.ImportDialog.IsOpen); Assert.Contains("Já existe", vm.Status); Assert.False(vm.Busy);
    }

    [Fact]
    public async Task Layouts_visibility_expansion_quality_and_options_round_trip_through_preferences()
    {
        var db = TempDb();
        await using (var vm = await LoadedVmAsync(db))
        {
            Assert.Equal(18, vm.LayoutPresets.Count);
            vm.ChooseLayoutCommand.Execute(8);
            Assert.Equal(8, vm.LayoutIndex); Assert.Equal(6, vm.LayoutSize); Assert.True(vm.LayoutPresets[8].IsSelected); Assert.Equal(8, vm.CurrentLayout.Index);
            Assert.All(vm.Slots.Take(6), s => Assert.True(s.IsVisible)); Assert.All(vm.Slots.Skip(6), s => Assert.False(s.IsVisible));
            vm.SelectSlot(4); vm.TileExpanded = true;
            Assert.True(vm.TileExpanded); Assert.Equal("Ver todas", vm.ExpandButtonText);
            Assert.True(vm.Slots[4].IsVisible); Assert.False(vm.Slots[0].IsVisible); Assert.False(vm.Slots[5].IsVisible); Assert.True(vm.Slots[4].IsSelected);
            vm.SelectSlot(2);
            Assert.True(vm.Slots[2].IsVisible); Assert.False(vm.Slots[4].IsVisible);
            vm.ChooseLayoutCommand.Execute(0);
            Assert.Equal(1, vm.LayoutSize); Assert.Equal(0, vm.SelectedSlot); Assert.False(vm.TileExpanded);
            vm.ChooseLayoutCommand.Execute(13);
            Assert.Equal(4, vm.LayoutSize); Assert.Equal(13, vm.LayoutIndex);
            vm.ChooseLayoutCommand.Execute(8); vm.SelectSlot(2); vm.TileExpanded = true;
            vm.GlobalQualityIndex = 1;
            vm.OptionRestore = false; vm.OptionGpu = false;
            vm.PanelWidth = 360;
            if (!OperatingSystem.IsWindows()) vm.OptionStartup = vm.StartupSupported;
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            Assert.Equal("Ajustes salvos. As câmeras abertas serão lembradas ao fechar.", vm.OptionsMessage);
            using var store = DvrNextStore.Open(db);
            var saved = Preferences.Parse(store.GetSetting("preferences"));
            Assert.False(saved.Restore); Assert.False(saved.Gpu);
            if (OperatingSystem.IsWindows()) Assert.False(saved.Startup);
            else
            {
                Assert.True(saved.Startup);
                var autostart = OperatingSystem.IsLinux()
                    ? Path.Combine(Path.GetDirectoryName(db)!, "autostart", "dvrnext.desktop")
                    : Path.Combine(Path.GetDirectoryName(db)!, "Library", "LaunchAgents", "com.dvrnext.app.plist");
                Assert.True(File.Exists(autostart));
            }
            Assert.Equal(6, saved.View.Layout); Assert.Equal(8, saved.View.LayoutPreset); Assert.Equal(2, saved.View.Selected); Assert.True(saved.View.Expanded);
            Assert.Equal(64, saved.View.Slots.Count); Assert.All(saved.View.Slots, s => Assert.Null(s));
            Assert.Equal(QualityMode.Hd, saved.View.ResolvedQuality);
            Assert.Equal(2, saved.View.Quality);
            Assert.Equal(360, saved.View.PanelWidth);
            saved.Restore = true; saved.Gpu = true; saved.View.Expanded = false;
            store.SetSetting("preferences", saved.Serialize());
        }
        await using (var restored = NewVm(db, skipRestore: false))
        {
            await restored.InitializeAsync();
            Assert.Equal(8, restored.LayoutIndex); Assert.Equal(6, restored.LayoutSize); Assert.Equal(2, restored.SelectedSlot); Assert.False(restored.TileExpanded);
            Assert.Equal(1, restored.GlobalQualityIndex); Assert.True(restored.OptionRestore); Assert.True(restored.OptionGpu);
            Assert.Equal(360, restored.PanelWidth);
            if (OperatingSystem.IsWindows()) Assert.False(restored.OptionStartup); else Assert.True(restored.OptionStartup);
            Assert.True(restored.Slots[0].IsVisible); Assert.True(restored.Slots[5].IsVisible); Assert.False(restored.Slots[6].IsVisible);
        }
    }

    [Fact]
    public async Task Streaming_quality_profiles_panel_width_and_live_summary()
    {
        var db = TempDb();
        await using (var vm = await LoadedVmAsync(db))
        {
            Assert.Equal(["Economia (SD)", "Boa (HD)", "Máxima (HD+)", "Automática"], vm.QualityOptions);
            vm.UpdateLiveSummary(true);
            Assert.Equal("Nenhuma câmera ao vivo", vm.LiveSummary);
            Assert.True(vm.ShowStartCard); Assert.True(vm.ShowStatusBar);
            vm.GlobalQualityIndex = 2; // HD+
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            using (var store = DvrNextStore.Open(db))
            {
                var saved = Preferences.Parse(store.GetSetting("preferences"));
                Assert.Equal(QualityMode.HdFull, saved.View.ResolvedQuality);
                Assert.Equal(3, saved.View.Quality);
            }
            vm.GlobalQualityIndex = 3; // Auto
            vm.PanelWidth = 999;
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            using (var store = DvrNextStore.Open(db))
            {
                var saved = Preferences.Parse(store.GetSetting("preferences"));
                Assert.Equal(QualityMode.Auto, saved.View.ResolvedQuality);
                Assert.Equal(4, saved.View.Quality);
                Assert.Equal(460, saved.View.PanelWidth);
            }
        }
        await using (var restored = NewVm(db, skipRestore: false))
        {
            await restored.InitializeAsync();
            Assert.Equal(3, restored.GlobalQualityIndex);
            Assert.Equal(460, restored.PanelWidth);
        }
    }

    [Fact]
    public async Task Custom_layout_panel_toggle_and_preferences_round_trip()
    {
        var db = TempDb();
        await using (var vm = await LoadedVmAsync(db))
        {
            Assert.True(vm.IsPanelVisible);
            Assert.Equal(224, vm.PanelWidth);
            vm.TogglePanelCommand.Execute(null);
            Assert.False(vm.IsPanelVisible);
            vm.TogglePanelCommand.Execute(null);
            Assert.True(vm.IsPanelVisible);

            Assert.Equal(18, vm.LayoutPresets.Count);
            Assert.False(vm.IsCustomLayout);
            var raised = new List<string?>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
            vm.CustomColumns = 4; vm.CustomRows = 4;
            Assert.Contains(nameof(MainWindowViewModel.CustomLayoutCells), raised);
            vm.ChooseCustomLayoutCommand.Execute(null);
            Assert.True(vm.IsCustomLayout); Assert.Equal(Layouts.CustomPreset, vm.LayoutIndex);
            Assert.Equal(16, vm.LayoutSize); Assert.Equal(16, vm.CurrentLayoutCells.Count);
            Assert.Equal(16, vm.CustomLayoutCells.Count);
            Assert.All(vm.LayoutPresets, p => Assert.False(p.IsSelected));
            Assert.True(vm.Slots[15].IsVisible); Assert.False(vm.Slots[16].IsVisible);

            vm.DecreaseColumnsCommand.Execute(null);
            Assert.Equal(3, vm.CustomColumns); Assert.Equal(12, vm.LayoutSize);
            Assert.Equal(12, vm.CurrentLayoutCells.Count); Assert.True(vm.Slots[11].IsVisible); Assert.False(vm.Slots[12].IsVisible);
            vm.SelectSlot(10);
            vm.DecreaseRowsCommand.Execute(null);
            Assert.Equal(3, vm.CustomRows); Assert.Equal(9, vm.LayoutSize); Assert.Equal(8, vm.SelectedSlot);
            Assert.True(vm.Slots[8].IsSelected); Assert.False(vm.Slots[10].IsVisible);

            vm.CustomColumns = 1; vm.CustomRows = 1;
            Assert.False(vm.CanDecreaseColumns); Assert.False(vm.CanDecreaseRows);
            vm.DecreaseColumnsCommand.Execute(null); vm.DecreaseRowsCommand.Execute(null);
            Assert.Equal(1, vm.CustomColumns); Assert.Equal(1, vm.CustomRows); Assert.Equal(1, vm.LayoutSize); Assert.Equal(0, vm.SelectedSlot);
            vm.CustomColumns = 8; vm.CustomRows = 8;
            Assert.False(vm.CanIncreaseColumns); Assert.False(vm.CanIncreaseRows);
            vm.IncreaseColumnsCommand.Execute(null); vm.IncreaseRowsCommand.Execute(null);
            Assert.Equal(8, vm.CustomColumns); Assert.Equal(8, vm.CustomRows); Assert.Equal(64, vm.LayoutSize);
            Assert.All(vm.Slots, s => Assert.True(s.IsVisible));

            vm.CustomColumns = 2; vm.CustomRows = 3;
            vm.SelectSlot(5);
            vm.PanelWidth = 120;
            vm.TogglePanelCommand.Execute(null);
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            using (var store = DvrNextStore.Open(db))
            {
                var saved = Preferences.Parse(store.GetSetting("preferences"));
                Assert.Equal(Layouts.CustomPreset, saved.View.LayoutPreset);
                Assert.Equal(2, saved.View.CustomColumns); Assert.Equal(3, saved.View.CustomRows);
                Assert.Equal(6, saved.View.Layout); Assert.Equal(5, saved.View.Selected);
                Assert.False(saved.View.PanelVisible); Assert.Equal(160, saved.View.PanelWidth);
                saved.Restore = true; saved.View.Expanded = false;
                store.SetSetting("preferences", saved.Serialize());
            }
            vm.PanelWidth = 999;
            await vm.SaveOptionsCommand.ExecuteAsync(null);
        }
        await using (var restored = NewVm(db, skipRestore: false))
        {
            await restored.InitializeAsync();
            Assert.True(restored.IsCustomLayout); Assert.Equal(Layouts.CustomPreset, restored.LayoutIndex);
            Assert.Equal(2, restored.CustomColumns); Assert.Equal(3, restored.CustomRows); Assert.Equal(6, restored.LayoutSize);
            Assert.Equal(5, restored.SelectedSlot); Assert.False(restored.IsPanelVisible); Assert.Equal(460, restored.PanelWidth);
            Assert.True(restored.Slots[5].IsVisible); Assert.False(restored.Slots[6].IsVisible);
            restored.ChooseLayoutCommand.Execute(8);
            Assert.False(restored.IsCustomLayout); Assert.Equal(6, restored.LayoutSize);
        }
    }

    [Fact]
    public async Task Theme_option_persists_across_save_shutdown_and_cli_override_wins_for_execution()
    {
        var db = TempDb();
        Assert.Equal("system", Preferences.Parse("{\"restore\":true}").Theme);
        await using (var vm = await LoadedVmAsync(db))
        {
            Assert.Equal(0, vm.OptionThemeIndex);
            Assert.Equal("system", vm.EffectiveTheme);
            Assert.Equal(["Sistema", "Claro", "Escuro", "Sparxie"], vm.ThemeOptions);
            vm.OptionThemeIndex = 2;
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            using (var store = DvrNextStore.Open(db))
                Assert.Equal("dark", Preferences.Parse(store.GetSetting("preferences")).Theme);
            Assert.Equal("dark", vm.EffectiveTheme);
            vm.Shutdown();
        }
        using (var store = DvrNextStore.Open(db))
            Assert.Equal("dark", Preferences.Parse(store.GetSetting("preferences")).Theme);
        await using (var vm = await LoadedVmAsync(db))
        {
            Assert.Equal(2, vm.OptionThemeIndex);
            Assert.Equal("dark", vm.EffectiveTheme);
            vm.OptionThemeIndex = 1;
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            Assert.Equal("light", vm.EffectiveTheme);
        }
        var options = new AppOptions(db, false, null, true, Theme: "dark");
        await using var overridden = new MainWindowViewModel(options, new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)));
        await overridden.InitializeAsync();
        Assert.Equal(1, overridden.OptionThemeIndex);
        Assert.Equal("dark", overridden.EffectiveTheme);
        overridden.OptionThemeIndex = 2;
        await overridden.SaveOptionsCommand.ExecuteAsync(null);
        Assert.Equal("dark", overridden.EffectiveTheme);
        using (var store = DvrNextStore.Open(db))
            Assert.Equal("dark", Preferences.Parse(store.GetSetting("preferences")).Theme);
    }


    [Fact]
    public async Task Camera_name_option_is_on_by_default_hides_titles_and_persists_across_sessions()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using (var vm = await LoadedVmAsync(db))
        {
            Assert.True(vm.OptionShowCameraName);
            Assert.All(vm.Slots, s => Assert.True(s.ShowCameraName));
            var slot = vm.Slots[0];
            slot.Attach(new Binding(vm.Devices[0].Device.Id, 0, "Entrada"));
            Assert.True(slot.ShowCameraTitle);
            vm.OptionShowCameraName = false;
            Assert.True(slot.ShowCameraTitle); // nada muda até salvar
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            Assert.False(slot.ShowCameraTitle);
            Assert.All(vm.Slots, s => Assert.False(s.ShowCameraName));
            using (var store = DvrNextStore.Open(db))
                Assert.False(Preferences.Parse(store.GetSetting("preferences")).View.ShowCameraName);
            vm.Shutdown();
        }
        await using (var vm = await LoadedVmAsync(db))
        {
            Assert.False(vm.OptionShowCameraName);
            Assert.All(vm.Slots, s => Assert.False(s.ShowCameraName));
            vm.OptionShowCameraName = true;
            vm.Shutdown();
        }
        using (var store = DvrNextStore.Open(db))
            Assert.False(Preferences.Parse(store.GetSetting("preferences")).View.ShowCameraName); // fechou sem salvar
    }

    [Fact]
    public async Task Shortcut_list_behaves_like_the_other_dialogs()
    {
        using var inlineUi = new InlineUi();
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = await LoadedVmAsync(db);
        vm.OpenShortcutsCommand.Execute(null);
        Assert.True(vm.IsShortcutsOpen); Assert.True(vm.HasModalDialog);
        Assert.False(vm.HandlePhotoShortcut());
        // Em tela cheia, o Esc fecha a lista primeiro e só depois volta à janela.
        vm.IsTvMode = true;
        Assert.True(vm.HandleEscape());
        Assert.False(vm.IsShortcutsOpen); Assert.True(vm.IsTvMode);
        vm.DeleteDialogOpen = true;
        vm.OpenShortcutsCommand.Execute(null);
        Assert.False(vm.IsShortcutsOpen);
    }

    [Fact]
    public async Task Changed_options_are_announced_until_saved_or_undone()
    {
        using var inlineUi = new InlineUi();
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = await LoadedVmAsync(db);
        vm.ShowOptionsCommand.Execute(null);
        Assert.False(vm.HasUnsavedOptions);
        vm.ShowViewCommand.Execute(null);
        Assert.False(vm.IsPhotoMessageVisible);

        vm.ShowOptionsCommand.Execute(null);
        vm.OptionPreventSleep = false; vm.OptionThemeIndex = 2;
        Assert.True(vm.HasUnsavedOptions);
        Assert.Contains("ainda não foram salvas", vm.OptionsNotice);
        vm.ResetOptionsCommand.Execute(null);
        Assert.False(vm.HasUnsavedOptions); Assert.True(vm.OptionPreventSleep); Assert.Equal(0, vm.OptionThemeIndex);

        vm.OptionPreventSleep = false;
        vm.ShowViewCommand.Execute(null);
        Assert.True(vm.IsPhotoMessageVisible); Assert.Equal("Salvar agora", vm.ToastActionText);
        await vm.RunToastActionCommand.ExecuteAsync(null);
        Assert.False(vm.HasUnsavedOptions); Assert.Equal("Ajustes salvos.", vm.PhotoMessage); Assert.Equal("", vm.ToastActionText);
        using var store = DvrNextStore.Open(db);
        Assert.False(Preferences.Parse(store.GetSetting("preferences")).PreventSleep);
    }

    [Fact]
    public async Task Swap_slots_exchanges_assigned_cameras_and_ignores_empty_or_invalid_positions()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Garagem", "Pátio"]));
        await using var vm = await LoadedVmAsync(db);
        var device = vm.Devices[0].Device;
        Assert.Equal("Livre", vm.SelectedStreamState);
        Assert.Equal("Posição 1 · sem câmera", vm.SelectedStreamTitle);
        Assert.False(vm.IsSelectedStreamLive);
        vm.AssignSlot(device, 0, 0);
        vm.AssignSlot(device, 1, 1);
        Assert.Equal("DVR A · Entrada", vm.Slots[0].Title);
        Assert.Equal("DVR A · Garagem", vm.Slots[1].Title);
        Assert.Equal(2, vm.ActiveVideos);
        Assert.Equal("DVR A · Entrada", vm.SelectedStreamTitle);
        Assert.Equal("Conectando", vm.SelectedStreamState);
        Assert.False(vm.IsSelectedStreamLive);
        Assert.Equal("Conectando…", vm.SelectedStreamTechnical);
        Assert.False(vm.ShowStartCard);
        Assert.Equal("192.0.2.10:37777", vm.StatusFields.Single(f => f.Label == "DVR").Value);
        Assert.Equal("1", vm.StatusFields.Single(f => f.Label == "CANAL").Value);
        Assert.Equal("Conectando…", vm.StatusFields.Single(f => f.Label == "SITUAÇÃO").Value);

        vm.SwapSlots(0, 0); vm.SwapSlots(-1, 1); vm.SwapSlots(0, 64); vm.SwapSlots(3, 4);
        Assert.Equal("", vm.Status);
        Assert.Equal("DVR A · Entrada", vm.Slots[0].Title);

        vm.SwapSlots(0, 1);
        Assert.Equal("Câmeras trocadas de posição.", vm.Status);
        Assert.Equal("DVR A · Garagem", vm.Slots[0].Title);
        Assert.Equal("DVR A · Entrada", vm.Slots[1].Title);
        Assert.Equal("DVR A · Garagem", vm.SelectedStreamTitle);
        Assert.True(vm.Slots[0].IsAssigned); Assert.True(vm.Slots[1].IsAssigned);

        vm.SwapSlots(1, 2);
        Assert.False(vm.Slots[1].IsAssigned); Assert.Equal("", vm.Slots[1].Title);
        Assert.True(vm.Slots[2].IsAssigned); Assert.Equal("DVR A · Entrada", vm.Slots[2].Title);
        Assert.Equal(2, vm.ActiveVideos);
    }

    [Fact]
    public async Task Saved_views_store_only_the_visible_cameras_and_open_again_after_restart()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Garagem", "Pátio", "Recepção", "Corredor"]));
        await using (var vm = await LoadedVmAsync(db))
        {
            var device = vm.Devices[0].Device;
            await vm.SaveCurrentViewCommand.ExecuteAsync(null);
            Assert.Equal("Digite um nome para a tela.", vm.ViewsMessage);
            vm.NewViewName = "Caixas";
            await vm.SaveCurrentViewCommand.ExecuteAsync(null);
            Assert.Equal("Abra pelo menos uma câmera antes de salvar.", vm.ViewsMessage);
            for (ushort i = 0; i < 4; i++) vm.AssignSlot(device, i, i);
            vm.ChooseLayoutCommand.Execute(0);
            await vm.SaveCurrentViewCommand.ExecuteAsync(null);
            Assert.Equal("1 câmera", Assert.Single(vm.SavedViews).Detail);
            vm.ChooseLayoutCommand.Execute(1);
            vm.NewViewName = "Todas"; await vm.SaveCurrentViewCommand.ExecuteAsync(null);
            vm.NewViewName = "todas"; await vm.SaveCurrentViewCommand.ExecuteAsync(null); // mesmo nome atualiza
            Assert.Equal(["Caixas", "Todas"], vm.SavedViews.Select(v => v.Name));
            // As opções gerais não podem apagar as telas.
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            vm.Shutdown();
        }
        await using var again = await LoadedVmAsync(db);
        Assert.Equal(0, again.ActiveVideos);
        again.OpenViewsCommand.Execute(null);
        again.SavedViews[1].OpenCommand.Execute(null);
        Assert.False(again.IsViewsOpen);
        Assert.Equal(4, again.LayoutSize);
        Assert.Equal(["DVR A · Entrada", "DVR A · Garagem", "DVR A · Pátio", "DVR A · Recepção"], again.Slots.Take(4).Select(s => s.Title));
        again.SavedViews[0].OpenCommand.Execute(null);
        Assert.Equal(1, again.LayoutSize);
        Assert.Equal(1, again.Slots.Count(s => s.IsAssigned));
        await again.SavedViews[0].DeleteCommand.ExecuteAsync(null);
        Assert.Equal(2, again.SavedViews.Count); // o primeiro clique só pergunta
        await again.SavedViews[0].DeleteCommand.ExecuteAsync(null);
        Assert.Equal("Todas", Assert.Single(again.SavedViews).Name);
    }

    [Fact]
    public async Task Rotation_walks_all_cameras_pauses_when_needed_and_gives_the_old_screen_back()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["C1", "C2", "C3", "C4", "C5", "C6"]));
        await using var vm = await LoadedVmAsync(db);
        var device = vm.Devices[0].Device;
        string[] Shown() => [.. vm.Slots.Take(4).Select(s => s.Title.Replace("DVR A · ", "")).Order()];
        ushort[] mine = [5, 1, 4, 0];
        for (var i = 0; i < 4; i++) vm.AssignSlot(device, mine[i], i);
        vm.ToggleRotationCommand.Execute(null);
        Assert.True(vm.IsRotating);
        Assert.Equal(["C1", "C2", "C3", "C4"], Shown());
        vm.RotateNext();
        Assert.Equal(["C3", "C4", "C5", "C6"], Shown());
        vm.RotateNext();
        Assert.Equal(["C1", "C2", "C3", "C4"], Shown());

        Assert.False(vm.IsRotationPaused);
        vm.TileExpanded = true; Assert.True(vm.IsRotationPaused);
        vm.TileExpanded = false; vm.OpenViewsCommand.Execute(null); Assert.True(vm.IsRotationPaused);
        vm.CloseViewsCommand.Execute(null); vm.ShowPlaybackCommand.Execute(null); Assert.True(vm.IsRotationPaused);
        vm.ShowViewCommand.Execute(null); Assert.False(vm.IsRotationPaused);

        // Ao salvar durante o rodízio, fica guardada a tela da pessoa.
        await vm.SaveOptionsCommand.ExecuteAsync(null);
        using (var store = DvrNextStore.Open(db))
            Assert.Equal(mine, Preferences.Parse(store.GetSetting("preferences")).View.Slots.Take(4).Select(s => s!.Channel));

        vm.ToggleRotationCommand.Execute(null);
        Assert.False(vm.IsRotating);
        Assert.Equal(["DVR A · C6", "DVR A · C2", "DVR A · C5", "DVR A · C1"], vm.Slots.Take(4).Select(s => s.Title));

        // Escolher uma câmera na lista encerra o rodízio e mantém a escolha.
        vm.ToggleRotationCommand.Execute(null);
        vm.SelectSlot(0);
        vm.OnSidebarChannelClicked(vm.Devices[0], vm.Devices[0].Channels[4]);
        Assert.False(vm.IsRotating);
        Assert.Equal("DVR A · C5", vm.Slots[0].Title);
    }

    [Fact]
    public async Task Second_screen_follows_the_monitor_is_remembered_and_keeps_live_video_while_minimized()
    {
        using var inlineUi = new InlineUi();
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["C1", "C2"]));
        await using (var vm = NewVmWithPolicy(db, new FakeChannelProbe(), new LiveStreamPolicy { MinimizedSuspendAfter = TimeSpan.FromMilliseconds(50) }))
        {
            await vm.InitializeAsync();
            vm.SetScreenCount(1);
            vm.ToggleSecondScreenCommand.Execute(null);
            Assert.False(vm.HasSecondScreen); Assert.False(vm.IsSecondScreenOpen);
            vm.SetScreenCount(2); // monitor ligado com o app aberto
            Assert.True(vm.HasSecondScreen); Assert.False(vm.IsSecondScreenOpen);
            Assert.Contains("Segundo monitor encontrado", vm.PhotoMessage);
            vm.ToggleSecondScreenCommand.Execute(null);
            Assert.True(vm.IsSecondScreenOpen);

            vm.ShowPlaybackCommand.Execute(null);
            Assert.False(vm.ShouldDrawLive); Assert.True(vm.IsLiveShown); Assert.False(vm.IsRotationPaused);
            vm.SetWindowMinimized(true);
            await Task.Delay(300);
            Assert.False(vm.IsLiveSuspended);
            vm.SetScreenCount(1); // monitor desligado
            Assert.False(vm.IsSecondScreenOpen);
            await PumpUntilAsync(() => vm.IsLiveSuspended, 5000);
            vm.SetScreenCount(2); // religado: volta sozinho
            Assert.True(vm.IsSecondScreenOpen); Assert.False(vm.IsLiveSuspended);
            vm.SetInTray(true); Assert.False(vm.IsSecondScreenOpen);
            vm.SetInTray(false); Assert.True(vm.IsSecondScreenOpen);
        }
        await using (var again = NewVm(db, skipRestore: false))
        {
            again.SetScreenCount(2);
            await again.InitializeAsync();
            Assert.True(again.IsSecondScreenOpen);
            again.CloseSecondScreen();
        }
        await using var last = NewVm(db, skipRestore: false);
        last.SetScreenCount(2);
        await last.InitializeAsync();
        Assert.False(last.IsSecondScreenOpen);
    }

    [Fact]
    public async Task Videos_nobody_sees_stop_after_a_while_and_come_back_when_shown()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var names = new[] { "Entrada", "Garagem" };
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        var policy = new LiveStreamPolicy { HiddenSuspendAfter = TimeSpan.FromMilliseconds(200) };
        await using var vm = NewVmWithPolicy(db, WorkingProbeForFourChannels(), policy);
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        vm.AssignSlot(device, 0, 0); vm.AssignSlot(device, 1, 1);
        await PumpUntilAsync(() => vm.Slots.Take(2).All(s => s.IsPlaying), 12000);

        // Ampliar uma câmera para só as outras.
        vm.SelectSlot(0); vm.TileExpanded = true;
        await PumpUntilAsync(() => !vm.Slots[1].IsStreaming, 5000);
        Assert.True(vm.Slots[0].IsPlaying); Assert.True(vm.Slots[1].IsAssigned); Assert.False(vm.IsLiveSuspended);
        vm.TileExpanded = false;
        Assert.True(vm.Slots[1].IsStreaming);
        await PumpUntilAsync(() => vm.Slots[1].IsPlaying, 12000);

        // Uma passada rápida por outra página não derruba nada.
        var before = ReadLiveStarts(fake.Directory).Count;
        vm.ShowOptionsCommand.Execute(null); vm.ShowViewCommand.Execute(null);
        await Task.Delay(400);
        Assert.Equal(before, ReadLiveStarts(fake.Directory).Count);

        vm.ShowPlaybackCommand.Execute(null);
        await PumpUntilAsync(() => vm.IsLiveSuspended && vm.Slots.All(s => !s.IsStreaming), 5000);
        vm.ShowViewCommand.Execute(null);
        await PumpUntilAsync(() => vm.Slots.Take(2).All(s => s.IsPlaying), 12000);
        // No segundo monitor continuam aparecendo.
        vm.SetScreenCount(2); vm.ToggleSecondScreenCommand.Execute(null);
        vm.ShowPlaybackCommand.Execute(null);
        await Task.Delay(500);
        Assert.All(vm.Slots.Take(2), s => Assert.True(s.IsPlaying));
        vm.CloseSecondScreen();
    }

    [Fact]
    public async Task Changing_the_wanted_video_swaps_processes_without_losing_the_picture()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("live");
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using var _ = manager;
        var policy = new LiveStreamPolicy { ShrinkAfter = TimeSpan.FromMilliseconds(100), GrowAfter = TimeSpan.FromMilliseconds(100) };
        using var slot = NewLocalLiveSlot(manager, () => Environment.GetEnvironmentVariable("DVRNEXT_FFMPEG")!, policy);
        slot.Start(device, new DvrNext.Core.Binding(device.Id, 0, "Entrada"), QualityMode.Hd, 1);
        await PumpUntilAsync(() => slot.IsPlaying, 12000);
        var first = ReadLiveStarts(fake.Directory).Single().Pid;
        var lost = false;
        slot.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(slot.IsPlaying) && !slot.IsPlaying) lost = true; };

        // O vídeo de teste é pequeno: só mudar o tamanho não muda a imagem e não reabre nada.
        slot.SetTarget(new LiveTarget(640, 360));
        await Task.Delay(500);
        Assert.Single(ReadLiveStarts(fake.Directory));

        slot.SetTarget(new LiveTarget(320, 180, 6, Substream: true));
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count == 2 && !IsProcessAlive(first), 12000);
        await PumpUntilAsync(() => slot.QualityLabel == "SD (modo leve)", 5000);
        Assert.False(lost); Assert.True(slot.IsPlaying); Assert.Equal(0, slot.Drops);
        slot.SetTarget(LiveTarget.Full);
        await PumpUntilAsync(() => slot.QualityLabel == "HD", 12000);
        Assert.False(lost);
        slot.Stop();
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).All(s => !IsProcessAlive(s.Pid)), 8000);
    }

    [Fact]
    public async Task Lite_mode_makes_only_small_tiles_lighter_and_is_remembered()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["C1"]));
        await using (var vm = await LoadedVmAsync(db))
        {
            vm.SetLiveArea(1920, 1080);
            Assert.Equal(new LiveTarget(960, 540), vm.Slots[0].Target);
            vm.ChooseLayoutCommand.Execute(3);
            Assert.Equal(new LiveTarget(640, 360), vm.Slots[0].Target);
            for (var s = 0; s <= 20; s += 5) vm.ApplyLoad(95, TimeSpan.FromSeconds(s));
            Assert.Equal(1, vm.LiteLevel);
            Assert.Equal(new LiveTarget(480, 270, 12), vm.Slots[0].Target);
            for (var s = 25; s <= 40; s += 5) vm.ApplyLoad(95, TimeSpan.FromSeconds(s));
            Assert.Equal(new LiveTarget(480, 270, 6, Substream: true), vm.Slots[0].Target);
            vm.SelectSlot(1); vm.TileExpanded = true;
            Assert.Equal(LiveTarget.Full, vm.Slots[1].Target);
            vm.TileExpanded = false;
            vm.Slots[2].Zoom = 2;
            Assert.Equal(LiveTarget.Full, vm.Slots[2].Target);
            vm.OptionLiteModeIndex = 2; await vm.SaveOptionsCommand.ExecuteAsync(null);
            Assert.Equal(0, vm.LiteLevel); Assert.Equal(new LiveTarget(640, 360), vm.Slots[0].Target);
            vm.OptionLiteModeIndex = 1; await vm.SaveOptionsCommand.ExecuteAsync(null);
            Assert.Equal(1, vm.LiteLevel);
            vm.Shutdown();
        }
        await using var again = await LoadedVmAsync(db);
        Assert.Equal(1, again.OptionLiteModeIndex); Assert.Equal(1, again.LiteLevel);
    }

    [Fact]
    public async Task Saved_processor_choice_is_used_from_the_first_picture()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        using (var store = DvrNextStore.Open(db)) store.SetSetting("small_video", "1;qualquer placa;1=cpu");
        await using var vm = NewVm(db, WorkingProbeForFourChannels());
        await vm.InitializeAsync();
        Assert.All(vm.Slots, s => Assert.True(s.Target.SmallOnCpu));
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying, 12000);
        Assert.Equal("CPU", vm.Slots[0].Backend);
        // Outra placa: a medição guardada não vale mais e a câmera volta para a placa.
        await vm.ChooseSmallVideoDecoderAsync(TimeSpan.Zero);
        Assert.False(vm.Slots[0].Target.SmallOnCpu);
    }

    [Fact]
    public async Task Compact_video_starts_after_the_card_is_checked_and_is_remembered()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using (var vm = NewVm(db, WorkingProbeForFourChannels()))
        {
            await vm.InitializeAsync();
            Assert.False(vm.Slots[0].Target.Compact);
            vm.SetRenderer("placa que erra as cores", false);
            Assert.False(vm.Slots[0].Target.Compact);
            vm.SetRenderer("Mesa Intel", true);
            Assert.True(vm.Slots[0].Target.Compact);
            vm.Shutdown();
        }
        await using var again = NewVm(db, WorkingProbeForFourChannels());
        await again.InitializeAsync();
        var slot = again.Slots[0];
        Assert.True(slot.Target.Compact); Assert.True(again.Playback.CompactFrames);
        again.AssignSlot(again.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => slot.PullFrame() && slot.IsPlaying, 12000);
        Assert.IsType<DvrNext.App.Services.Nv12Image>(slot.Bitmap);
        var photo = slot.CapturePhoto();
        Assert.Equal((64, 64, 64 * 64 * 4), (photo!.Width, photo.Height, photo.Pixels.Length));
        // Sem placa na próxima vez: volta ao formato comum.
        again.SetRenderer(null, false);
        Assert.False(slot.Target.Compact);
    }

    [Fact]
    public async Task Camera_on_screen_is_not_opened_again_just_to_be_tested()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada"), new Channel(1, "Garagem")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada", "Garagem");
        var probe = WorkingProbeForFourChannels();
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying, 15000);
        await PumpUntilAsync(() => !vm.IsSelectedDeviceScanning, 15000);
        lock (probe.Probed) probe.Probed.Clear();
        vm.ScanChannelsCommand.Execute(null);
        await PumpUntilAsync(() => { lock (probe.Probed) return probe.Probed.Count > 0 && !vm.IsSelectedDeviceScanning; }, 15000);
        lock (probe.Probed) Assert.Equal([(ushort)1], probe.Probed);
        Assert.Contains("2 de 2", vm.Status);
    }

    [Fact]
    public async Task Light_mode_draws_the_mosaic_less_often_but_not_an_enlarged_camera()
    {
        using var inlineUi = new InlineUi();
        await using var vm = await LoadedVmAsync(TempDb());
        Assert.Equal(40, vm.DrawInterval.TotalMilliseconds);
        vm.OptionLiteModeIndex = 1;
        await vm.SaveOptionsCommand.ExecuteAsync(null);
        Assert.Equal(80, vm.DrawInterval.TotalMilliseconds);
        vm.TileExpanded = true;
        Assert.Equal(40, vm.DrawInterval.TotalMilliseconds);
    }

    [Fact]
    public async Task H265_without_acceleration_explains_what_to_do()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("hevc");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, WorkingProbeForFourChannels());
        await vm.InitializeAsync();
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying, 12000);
        Assert.Contains("H.265", vm.PhotoMessage);
        vm.UpdateLiveSummary(true);
        Assert.True(vm.Slots[0].IsHeavyCodec);
        Assert.Contains("mude o vídeo secundário para H.264", vm.SelectedCameraHint);
    }

    [Fact]
    public async Task Rotation_explains_when_there_is_nothing_to_rotate_and_resumes_after_restart()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["C1", "C2", "C3", "C4", "C5", "C6"]));
        await using (var vm = await LoadedVmAsync(db))
        {
            vm.ChooseLayoutCommand.Execute(2);
            vm.ToggleRotationCommand.Execute(null);
            Assert.False(vm.IsRotating); Assert.Contains("já cabem", vm.ViewsMessage);
            vm.RotationSourceIndex = 1;
            vm.ToggleRotationCommand.Execute(null);
            Assert.False(vm.IsRotating); Assert.Contains("duas telas", vm.ViewsMessage);
            vm.RotationSourceIndex = 0; vm.RotationIntervalIndex = 0;
            vm.ChooseLayoutCommand.Execute(1);
            vm.ToggleRotationCommand.Execute(null);
            Assert.True(vm.IsRotating);
            vm.Shutdown();
        }
        await using var again = NewVm(db, skipRestore: false);
        await again.InitializeAsync();
        Assert.True(again.IsRotating); Assert.Equal(0, again.RotationIntervalIndex);
    }

    [Fact]
    public async Task Camera_dot_turns_green_when_the_picture_arrives_after_a_failed_test()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        await vm.HandleChannelsDiscoveredAsync(vm.Devices[0].Id, dvr.Channels);
        Assert.True(vm.Devices[0].Channels[0].IsFailed);
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying && !vm.IsSelectedDeviceScanning && vm.Devices[0].Channels[0].IsWorking, 12000);
        Assert.Equal("A câmera está funcionando.", vm.ChannelScanSummary);
    }

    [Fact]
    public async Task Tv_mode_command_forces_view_clears_expanded_state_and_cli_flag_starts_enabled()
    {
        var db = TempDb();
        await using (var vm = await LoadedVmAsync(db))
        {
            vm.ShowPlaybackCommand.Execute(null);
            vm.SelectSlot(2);
            vm.TileExpanded = true;
            Assert.True(vm.TileExpanded);
            vm.ToggleTvModeCommand.Execute(null);
            Assert.True(vm.IsTvMode);
            Assert.True(vm.IsViewPage);
            Assert.False(vm.TileExpanded);
            Assert.All(vm.Slots, s => Assert.True(s.IsTvMode));
            Assert.True(vm.HandleEscape());
            Assert.False(vm.IsTvMode);
            Assert.All(vm.Slots, s => Assert.False(s.IsTvMode));
            Assert.False(vm.HandleEscape());
        }
        await using (var tv = new MainWindowViewModel(
            new AppOptions(db, false, null, true, TvMode: true), new NullPicker(),
            new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db))))
        {
            Assert.True(tv.IsTvMode);
            await tv.InitializeAsync();
            Assert.True(tv.IsTvMode);
            Assert.All(tv.Slots, s => Assert.True(s.IsTvMode));
        }
    }

    [Fact]
    public async Task Auto_channel_scan_marks_health_and_fills_mosaic_with_working_channels()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Garagem", "Pátio", "Recepção", "Corredor", "Depósito"]));
        var probe = new FakeChannelProbe();
        foreach (var channel in new ushort[] { 0, 1, 3, 5 })
            probe.Results[channel] = ChannelProbeResult.Success("H264 · 320×180 · CPU");
        foreach (var channel in new ushort[] { 2, 4 })
            probe.Results[channel] = ChannelProbeResult.Failure("Stream não encontrado no DVR.");
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        var channels = Enumerable.Range(0, 6).Select(i => new Channel((ushort)i, $"Canal {i + 1:00}")).ToList();

        await vm.HandleChannelsDiscoveredAsync(device.Id, channels);

        Assert.Equal(6, vm.Devices[0].Channels.Count);
        Assert.Equal(6, vm.Devices[0].Channels.Count(c => c.IsWorking) + vm.Devices[0].Channels.Count(c => c.IsFailed));
        Assert.True(vm.Devices[0].Channels[0].IsWorking); Assert.True(vm.Devices[0].Channels[1].IsWorking);
        Assert.True(vm.Devices[0].Channels[2].IsFailed); Assert.True(vm.Devices[0].Channels[3].IsWorking);
        Assert.True(vm.Devices[0].Channels[4].IsFailed); Assert.True(vm.Devices[0].Channels[5].IsWorking);
        Assert.Contains("Funcionando", vm.Devices[0].Channels[0].StatusText);
        Assert.Contains("Stream não encontrado", vm.Devices[0].Channels[2].StatusText);
        Assert.Equal("4 de 6 câmeras funcionando · 2 sem vídeo.", vm.ChannelScanSummary);
        Assert.Equal(6, probe.Probed.Distinct().Count());

        await vm.ScanChannelsCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.ActiveVideos);
        Assert.Equal(["DVR A · Entrada", "DVR A · Garagem", "DVR A · Recepção", "DVR A · Depósito"],
            Enumerable.Range(0, 4).Select(i => vm.Slots[i].Title));
        Assert.False(vm.Slots[4].IsAssigned);
        Assert.Equal("DVR A: 4 de 6 câmeras funcionando.", vm.Status);
    }

    [Fact]
    public async Task Channel_scan_stops_existing_scan_when_command_is_triggered_again()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Garagem"]));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DelegateChannelProbe(async (_, channel, ct) =>
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return ChannelProbeResult.Success("H264 · 320×180 · CPU");
        });
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        var channels = new List<Channel> { new(0, "Entrada"), new(1, "Garagem") };
        var discover = vm.HandleChannelsDiscoveredAsync(device.Id, channels);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsSelectedDeviceScanning);
        Assert.Equal("Parar teste", vm.ChannelScanButtonText);
        await vm.ScanChannelsCommand.ExecuteAsync(null);
        gate.TrySetResult();
        await discover.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsSelectedDeviceScanning);
        Assert.All(vm.Devices[0].Channels, channel =>
        {
            Assert.Equal(ChannelHealth.Unknown, channel.Health);
            Assert.Equal("Ainda não testada", channel.StatusText);
        });
    }

    private sealed class DelegateChannelProbe(Func<Device, Channel, CancellationToken, Task<ChannelProbeResult>> handler) : IChannelProbe
    {
        public Task<ChannelProbeResult> ProbeAsync(Device device, Channel channel, CancellationToken ct) => handler(device, channel, ct);
    }

    [Fact]
    public async Task Playback_view_model_enforces_single_channel_and_validates_search_input()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Garagem"]), ("DVR B", "192.0.2.20", "pw", ["Rua", "Pátio", "Loja"]));
        await using var vm = await LoadedVmAsync(db);
        vm.ShowPlaybackCommand.Execute(null);
        Assert.True(vm.IsPlaybackPage); Assert.False(vm.IsViewPage);
        var playback = vm.Playback;
        Assert.Equal(2, playback.DeviceNames.Count); Assert.Equal(0, playback.SelectedDeviceIndex); Assert.Equal(2, playback.Channels.Count);
        await playback.SearchCommand.ExecuteAsync(null);
        Assert.Equal("Selecione uma câmera para buscar gravações.", playback.Message);
        playback.Channels[0].IsChecked = true;
        playback.Channels[1].IsChecked = true;
        Assert.False(playback.Channels[0].IsChecked); Assert.True(playback.Channels[1].IsChecked);
        playback.SearchFrom = "99:99:99";
        await playback.SearchCommand.ExecuteAsync(null);
        Assert.Equal("Data ou hora inválida.", playback.Message);
        playback.SearchFrom = "00:00:00"; playback.SearchTo = "23:59:59";
        playback.SelectedDeviceIndex = 1;
        Assert.Equal(["Rua", "Pátio", "Loja"], playback.Channels.Select(c => c.Name));
        Assert.All(playback.Channels, c => Assert.False(c.IsChecked));
        Assert.Equal("Selecione uma câmera e o período da busca.", playback.Message);
        playback.OpenCalendarCommand.Execute(null);
        Assert.True(playback.Calendar.IsOpen); Assert.Equal(42, playback.Calendar.Days.Count);
        playback.Calendar.Close();
        playback.SearchFrom = "10:00:00"; playback.SearchTo = "09:00:00"; playback.Channels[0].IsChecked = true;
        await playback.SearchCommand.ExecuteAsync(null);
        Assert.Equal("O horário final deve ser posterior ao inicial.", playback.Message);
        Assert.False(playback.IsBusy); Assert.False(playback.IsReady); Assert.True(playback.CanStop == false);
    }

    [Fact]
    public async Task Escape_closes_open_dialogs_and_layout_chooser()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = await LoadedVmAsync(db);
        Assert.False(vm.HandleEscape());
        vm.OpenLayoutChooserCommand.Execute(null);
        Assert.True(vm.IsLayoutChooserOpen); Assert.True(vm.HandleEscape()); Assert.False(vm.IsLayoutChooserOpen);
        vm.NewDeviceCommand.Execute(null);
        Assert.True(vm.DeviceDialog.IsOpen); Assert.True(vm.HandleEscape()); Assert.False(vm.DeviceDialog.IsOpen);
        vm.SelectedIndex = 0; vm.RequestDeleteCommand.Execute(null);
        Assert.True(vm.DeleteDialogOpen); Assert.True(vm.HandleEscape()); Assert.False(vm.DeleteDialogOpen);
        vm.ShowPlaybackCommand.Execute(null); vm.Playback.OpenCalendarCommand.Execute(null);
        Assert.True(vm.Playback.Calendar.IsOpen); Assert.True(vm.HandleEscape()); Assert.False(vm.Playback.Calendar.IsOpen);
    }

    [Fact]
    public async Task Device_probe_archive_search_and_session_manager_work_against_a_legacy_dvr_server()
    {
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada"), new Channel(1, "Garagem"), new Channel(2, "Pátio")];
        dvr.Recordings = [new Recording(1, Stamp.Parse("2026-10-26 10:00:00"), Stamp.Parse("2026-10-26 10:30:00"), "Timing")];
        var draft = new DeviceDraft { Name = "Fake DVR", Address = "127.0.0.1", Port = dvr.Port, Username = "admin", Manufacturer = Manufacturer.Dahua, Channels = [new Channel(0, "Entrada")] };
        var (channels, route) = await DeviceProbe.ProbeAsync(draft, "test-only");
        Assert.Equal("IP / domínio", route); Assert.Equal(3, channels.Count); Assert.Equal("Garagem", channels[1].Name);
        Assert.Equal("Conexão testada por IP / domínio: 3 canais encontrados.", DeviceProbe.Message(3, route));

        var device = new Device(1, draft);
        var (start, end) = RecordingPeriod.Parse("2026-10-26 00:00:00", "2026-10-26 23:59:59");
        var found = await ArchiveGateway.SearchAsync(device, "test-only", 1, start, end);
        var record = Assert.Single(found); Assert.Equal("Timing", record.Kind); Assert.Equal(1, record.Channel);

        await using var manager = new DeviceSessionManager(_ => "test-only");
        var discovered = new TaskCompletionSource<IReadOnlyList<Channel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var online = new TaskCompletionSource<DeviceStateChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ChannelsDiscovered += (_, list) => discovered.TrySetResult(list);
        manager.StateChanged += change => { if (change.State == DeviceConnectionState.Online) online.TrySetResult(change); };
        manager.Connect(device);
        var onlineChange = await online.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Conectado por IP / domínio.", onlineChange.Message);
        Assert.Equal(3, (await discovered.Task.WaitAsync(TimeSpan.FromSeconds(10))).Count);
        Assert.Equal(DeviceConnectionState.Online, manager.GetState(device.Id).State);
        var p2p = draft.Clone(); p2p.Connection = ConnectionMode.P2p; p2p.Address = "SERIAL01"; p2p.Serial = null;
        var p2pError = await Assert.ThrowsAsync<ProtocolException>(() => ProtocolSession.OpenAsync(p2p, "pw"));
        Assert.Contains("Cloud/P2P", p2pError.Message);
        await manager.DisconnectAsync(device.Id);
        Assert.Equal(DeviceConnectionState.Offline, manager.GetState(device.Id).State);
    }

    [Fact]
    public async Task Authentication_refusal_blocks_automatic_reconnect_and_preserves_reason()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        dvr.Channels = [new Channel(0, "Entrada")];
        var draft = new DeviceDraft { Name = "DVR Auth", Address = "127.0.0.1", Port = dvr.Port, Username = "admin", Manufacturer = Manufacturer.Dahua, Channels = [new Channel(0, "Entrada")] };
        var device = new Device(1, draft);
        await using var manager = new DeviceSessionManager(_ => "test-only");
        var errors = new TaskCompletionSource<DeviceStateChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StateChanged += change => { if (change.State == DeviceConnectionState.Error) errors.TrySetResult(change); };
        manager.Connect(device);
        var error = await errors.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("usuário ou a senha", error.Message);
        Assert.Contains("Autenticação recusada pelo DVR", error.Detail);
        await Task.Delay(2500);
        Assert.Equal(1, dvr.LoginAttempts);
        var state = manager.GetState(device.Id);
        Assert.Equal(DeviceConnectionState.Error, state.State);
        Assert.Equal(error.Message, state.Message);
        for (var i = 0; i < 8; i++) manager.Connect(device);
        await Task.Delay(600);
        Assert.Equal(1, dvr.LoginAttempts);
        manager.Connect(device, userInitiated: true);
        await WaitUntilAsync(() => dvr.LoginAttempts == 2 && manager.GetState(device.Id).State == DeviceConnectionState.Error, 5000);
        await Task.Delay(1500);
        Assert.Equal(2, dvr.LoginAttempts);
        Assert.Contains("usuário ou a senha", manager.GetState(device.Id).Message);
        await manager.DisconnectAsync(device.Id);
        Assert.Equal(DeviceConnectionState.Offline, manager.GetState(device.Id).State);
        // Uma falha de rede/ligação continua podendo ser renovada por chamadas automáticas.
        dvr.RejectLogin = false;
        manager.Connect(device);
        await WaitUntilAsync(() => manager.GetState(device.Id).State == DeviceConnectionState.Online, 5000);
        await manager.DisconnectAsync(device.Id);
    }

    [Fact]
    public async Task Tiles_for_the_same_device_do_not_multiply_login_attempts_after_authentication_refusal()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = await LoadedVmAsync(db);
        var device = vm.Devices[0].Device;
        for (var slot = 0; slot < 4; slot++) vm.AssignSlot(device, (ushort)slot, slot);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.Status.StartsWith("Autenticação recusada pelo DVR", StringComparison.Ordinal)), 10000,
            "Os tiles deveriam mostrar o motivo real da recusa.");
        Assert.Equal(1, dvr.LoginAttempts);
        await Task.Delay(3200);
        Assert.Equal(1, dvr.LoginAttempts);
        Assert.All(vm.Slots.Take(4), s => Assert.StartsWith("Autenticação recusada pelo DVR", s.Status));
        Assert.All(vm.Slots.Take(4), s => Assert.DoesNotContain("Desconectado", s.Status));
        // Clicar no dispositivo é ação do usuário: uma nova tentativa, e apenas ela.
        vm.OnSidebarDeviceClicked(vm.Devices[0]);
        await WaitUntilAsync(() => dvr.LoginAttempts >= 2, 5000);
        await Task.Delay(2600);
        Assert.Equal(2, dvr.LoginAttempts);
        Assert.All(vm.Slots.Take(4), s => Assert.StartsWith("Autenticação recusada pelo DVR", s.Status));
    }

    [Fact]
    public async Task Reducing_layout_suspends_hidden_streams_and_expanding_resumes_them_without_restarting_visible_tiles()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        for (var slot = 0; slot < 4; slot++) vm.AssignSlot(device, (ushort)slot, slot);
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count >= 4, 12000, "Os quatro tiles deveriam iniciar a decodificação.");
        var initial = ReadLiveStarts(fake.Directory);
        Assert.Equal(4, initial.Count);
        var visiblePid = initial.Single(s => s.Channel == "1").Pid;
        var hiddenPids = initial.Where(s => s.Channel != "1").Select(s => s.Pid).ToArray();
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.IsPlaying), 8000, "Os quatro tiles deveriam estar tocando.");

        vm.ChooseLayoutCommand.Execute(0);
        Assert.Equal(1, vm.LayoutSize);
        Assert.Equal(1, vm.ActiveVideos);
        Assert.All(vm.Slots.Take(4), s => Assert.True(s.IsAssigned));
        Assert.True(vm.Slots[0].IsVisible); Assert.False(vm.Slots[1].IsVisible);
        Assert.True(IsProcessAlive(visiblePid));
        await PumpUntilAsync(() => hiddenPids.All(pid => !IsProcessAlive(pid)), 8000, "Os streams fora do layout deveriam ser encerrados.");
        Assert.True(IsProcessAlive(visiblePid));
        Assert.Equal(4, ReadLiveStarts(fake.Directory).Count);

        vm.ChooseLayoutCommand.Execute(1);
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count >= 7, 10000, "As câmeras ocultas deveriam voltar automaticamente.");
        var resumed = ReadLiveStarts(fake.Directory);
        Assert.Equal(7, resumed.Count);
        Assert.Equal(1, resumed.Count(s => s.Channel == "1")); // o tile visível não foi reiniciado
        Assert.Equal(2, resumed.Count(s => s.Channel == "2"));
        Assert.Equal(2, resumed.Count(s => s.Channel == "3"));
        Assert.Equal(2, resumed.Count(s => s.Channel == "4"));
        var resumedPids = resumed.Where(s => initial.All(i => i.Pid != s.Pid)).Select(s => s.Pid).ToArray();
        Assert.Equal(3, resumedPids.Length);
        Assert.True(IsProcessAlive(visiblePid));
        Assert.All(resumedPids, pid => Assert.True(IsProcessAlive(pid)));
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.IsPlaying), 8000, "Os tiles retomados deveriam voltar a tocar.");

        vm.SelectSlot(2);
        vm.ToggleExpandCommand.Execute(null);
        Assert.True(vm.TileExpanded);
        Assert.True(IsProcessAlive(visiblePid));
        await Task.Delay(600);
        Assert.True(IsProcessAlive(visiblePid));
        Assert.All(resumedPids, pid => Assert.True(IsProcessAlive(pid)));
        Assert.Equal(7, ReadLiveStarts(fake.Directory).Count);
        vm.ToggleExpandCommand.Execute(null);
        Assert.All(vm.Slots.Take(4), s => Assert.True(s.IsVisible));
        Assert.True(IsProcessAlive(visiblePid));
        Assert.All(resumedPids, pid => Assert.True(IsProcessAlive(pid)));
    }

    [Fact]
    public async Task Restoring_a_saved_layout_keeps_hidden_cameras_linked_and_does_not_start_them()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        var original = NewVm(db, new FakeChannelProbe());
        try
        {
            await original.InitializeAsync();
            var device = original.Devices[0].Device;
            for (var slot = 0; slot < 4; slot++) original.AssignSlot(device, (ushort)slot, slot);
            await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count >= 4, 20000, "Os quatro tiles deveriam iniciar.");
            var originalStarts = ReadLiveStarts(fake.Directory);
            var hiddenOriginal = originalStarts.Where(s => s.Channel != "1").Select(s => s.Pid).ToArray();
            original.ChooseLayoutCommand.Execute(0);
            await PumpUntilAsync(() => hiddenOriginal.All(pid => !IsProcessAlive(pid)), 8000, "As câmeras ocultas deveriam parar de decodificar.");
            original.OptionRestore = true;
            await original.SaveOptionsCommand.ExecuteAsync(null);
            using (var store = DvrNextStore.Open(db))
            {
                var saved = Preferences.Parse(store.GetSetting("preferences"));
                Assert.Equal(1, saved.View.Layout);
                Assert.Equal(4, saved.View.Slots.Take(4).Count(s => s is not null));
            }
        }
        finally { original.Shutdown(); await original.DisposeAsync(); }
        await WaitUntilAsync(() => ReadLiveStarts(fake.Directory).All(s => !IsProcessAlive(s.Pid)), 12000);
        var logBeforeList = ReadLiveStarts(fake.Directory);
        var logBefore = logBeforeList.Count;

        await using var restored = NewVm(db, new FakeChannelProbe(), skipRestore: false);
        await restored.InitializeAsync();
        Assert.Equal(1, restored.LayoutSize);
        Assert.Equal(1, restored.ActiveVideos);
        Assert.All(restored.Slots.Take(4), s => Assert.True(s.IsAssigned));
        Assert.True(restored.Slots[0].IsVisible);
        Assert.All(restored.Slots.Skip(1).Take(3), s => Assert.False(s.IsVisible));
        Assert.All(restored.Slots.Skip(1).Take(3), s => Assert.Equal("Fora do layout.", s.Status));
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count > logBefore, 20000, "Somente a câmera visível deveria iniciar ao restaurar.");
        await Task.Delay(700);
        var logAfter = ReadLiveStarts(fake.Directory);
        Assert.Equal(logBefore + 1, logAfter.Count);
        var added = logAfter.Where(s => logBeforeList.All(b => b.Pid != s.Pid)).ToList();
        Assert.Single(added);
        Assert.Equal("1", added[0].Channel);
    }

    [Fact]
    public async Task Channel_scan_keeps_live_tile_running_and_counts_timed_out_live_channel_as_working()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var probe = new FakeChannelProbe();
        for (var channel = 0; channel < 4; channel++) probe.Results[(ushort)channel] = ChannelProbeResult.Success("H264 · 320×180 · CPU");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        vm.AssignSlot(device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying && !vm.IsSelectedDeviceScanning && vm.Devices[0].Channels.All(c => c.IsWorking), 12000,
            "O tile vivo e a verificação automática deveriam ficar prontos.");
        var originalPid = ReadLiveStarts(fake.Directory).Single(s => s.Channel == "1").Pid;
        probe.Results[0] = ChannelProbeResult.Failure("Tempo limite ao verificar o canal.");
        await vm.ScanChannelsCommand.ExecuteAsync(null);
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count >= 4, 10000, "Os canais livres deveriam ser preenchidos.");
        await Task.Delay(500);
        var starts = ReadLiveStarts(fake.Directory);
        Assert.Equal(4, starts.Count);
        Assert.Equal(1, starts.Count(s => s.Channel == "1"));
        Assert.Equal(1, starts.Count(s => s.Channel == "2"));
        Assert.Equal(1, starts.Count(s => s.Channel == "3"));
        Assert.Equal(1, starts.Count(s => s.Channel == "4"));
        Assert.True(IsProcessAlive(originalPid));
        Assert.True(vm.Slots[0].IsPlaying);
        Assert.Equal(["DVR Local · Entrada", "DVR Local · Garagem", "DVR Local · Pátio", "DVR Local · Recepção"],
            Enumerable.Range(0, 4).Select(i => vm.Slots[i].Title));
        Assert.True(vm.Devices[0].Channels[0].IsWorking);
        Assert.Equal("DVR Local: 4 de 4 câmeras funcionando.", vm.Status);
    }

    [Fact]
    public async Task Channel_scan_preserves_user_changes_made_while_it_is_running()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var phase = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DelegateChannelProbe(async (_, _, ct) =>
        {
            if (Volatile.Read(ref phase) == 0) return ChannelProbeResult.Success("H264 · 320×180 · CPU");
            entered.TrySetResult();
            await gate.Task.WaitAsync(ct);
            return ChannelProbeResult.Success("H264 · 320×180 · CPU");
        });
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        var channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        await vm.HandleChannelsDiscoveredAsync(device.Id, channels);
        Assert.False(vm.IsSelectedDeviceScanning);
        Volatile.Write(ref phase, 1);
        var scanTask = vm.ScanChannelsCommand.ExecuteAsync(null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // O usuário mexe no mosaico enquanto a verificação está em andamento.
        vm.AssignSlot(device, 2, 0);
        vm.AssignSlot(device, 0, 2);
        gate.TrySetResult();
        await scanTask.WaitAsync(TimeSpan.FromSeconds(10));
        var expected = new[] { "DVR Local · Pátio", "DVR Local · Garagem", "DVR Local · Entrada", "DVR Local · Recepção" };
        Assert.Equal(expected, Enumerable.Range(0, 4).Select(i => vm.Slots[i].Title));
        await PumpUntilAsync(() => !vm.IsSelectedDeviceScanning && vm.Devices[0].Channels.All(c => c.IsWorking), 8000);
        await Task.Delay(600);
        Assert.Equal(expected, Enumerable.Range(0, 4).Select(i => vm.Slots[i].Title));
    }


    [Fact]
    public async Task Photo_service_creates_folder_uses_sanitized_names_and_numbers_collisions()
    {
        var root = Path.Combine(Path.GetTempPath(), "dvrnext-photo-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "Imagens", "DvrNext");
        var writer = new FakePhotoWriter();
        var service = new CameraPhotoService(writer, folder);
        var frame = new PhotoFrame(new byte[6 * 4], 6, 1);
        var takenAt = new DateTime(2026, 12, 23, 13, 45, 9);
        var first = await service.SaveAsync(frame, "DVR/Entrada", "CAM:1", takenAt);
        var second = await service.SaveAsync(frame, "DVR/Entrada", "CAM:1", takenAt);
        var third = await service.SaveAsync(frame, "DVR/Entrada", "CAM:1", takenAt);
        Assert.Equal(folder, Path.GetDirectoryName(first));
        Assert.Equal("DVR-Entrada-CAM-1-2026-12-23-13-45-09.png", Path.GetFileName(first));
        Assert.Equal("DVR-Entrada-CAM-1-2026-12-23-13-45-09-2.png", Path.GetFileName(second));
        Assert.Equal("DVR-Entrada-CAM-1-2026-12-23-13-45-09-3.png", Path.GetFileName(third));
        Assert.Equal(3, writer.Paths.Count);
        Assert.True(File.Exists(first)); Assert.True(File.Exists(second)); Assert.True(File.Exists(third));
        Assert.All(new[] { first, second, third }, path => Assert.Equal(frame.Pixels.Length, new FileInfo(path).Length));
        Assert.Equal("DvrNext", Path.GetFileName(CameraPhotoService.DefaultFolder()));
    }

    [Fact]
    public async Task Photo_service_reports_writer_error_without_overwriting_existing_file()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-photo-" + Guid.NewGuid().ToString("N"), "Imagens", "DvrNext");
        Directory.CreateDirectory(folder);
        var existing = Path.Combine(folder, "DVR A-Entrada-2026-12-23-13-45-09.png");
        File.WriteAllBytes(existing, [7, 7, 7]);
        var writer = new FakePhotoWriter { Failure = new IOException("Falha simulada ao gravar.") };
        var service = new CameraPhotoService(writer, folder);
        var frame = new PhotoFrame(new byte[4], 1, 1);
        var error = await Assert.ThrowsAsync<IOException>(() => service.SaveAsync(frame, "DVR A", "Entrada", new DateTime(2026, 12, 23, 13, 45, 9)));
        Assert.Equal("Falha simulada ao gravar.", error.Message);
        var attempted = Assert.Single(writer.Paths);
        Assert.EndsWith("DVR A-Entrada-2026-12-23-13-45-09-2.png", attempted);
        Assert.Equal(new byte[] { 7, 7, 7 }, File.ReadAllBytes(existing));
        Assert.False(File.Exists(attempted));
    }

    [Fact]
    public async Task Playback_photo_timestamp_uses_recording_date_and_clock()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        dvr.Recordings = [new Recording(0, Stamp.Parse("2026-10-26 12:00:00"), Stamp.Parse("2026-10-26 14:00:00"), "Timing")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var playback = vm.Playback;
        playback.Date = "2026-10-26";
        playback.DateLabel = "26/10/2026";
        playback.SearchFrom = "00:00:00";
        playback.SearchTo = "23:59:59";
        playback.Channels[0].IsChecked = true;
        await playback.SearchCommand.ExecuteAsync(null);
        await PumpUntilAsync(() => playback.IsRunning && playback.Clock == "12:00:00", 15000, "A busca deveria abrir a primeira gravação do dia pesquisado.");
        playback.Clock = "13:39:36";
        playback.Date = "2026-10-27";
        playback.DateLabel = "27/10/2026";
        Assert.True(playback.TryGetPhotoTimestamp(out var timestamp));
        Assert.Equal(new DateTime(2026, 10, 26, 13, 39, 36), timestamp);
        Assert.False(playback.CanSavePhoto);
        playback.Clock = "horário inválido";
        Assert.False(playback.TryGetPhotoTimestamp(out _));
    }

    [Fact]
    public async Task Photo_shortcuts_report_missing_image_and_message_disappears()
    {
        using var inlineUi = new InlineUi();
        var db = TempDb();
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "Imagens", "DvrNext");
        var photos = new CameraPhotoService(new FakePhotoWriter(), folder);
        await using var vm = new MainWindowViewModel(new AppOptions(db, false, null, true), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)), photoService: photos);
        await vm.InitializeAsync();
        var previous = MainWindowViewModel.PhotoMessageDuration;
        try
        {
            MainWindowViewModel.PhotoMessageDuration = TimeSpan.FromMilliseconds(250);
            Assert.True(vm.HandlePhotoShortcut());
            Assert.Equal("Sem imagem para salvar.", vm.PhotoMessage);
            Assert.True(vm.IsPhotoMessageVisible);
            Assert.True(vm.IsPhotoMessageError);
            await WaitUntilAsync(() => !vm.IsPhotoMessageVisible, 2000);
            Assert.Equal("", vm.PhotoMessage);
            vm.ShowPlaybackCommand.Execute(null);
            Assert.True(vm.HandlePhotoShortcut());
            Assert.Equal("Sem imagem para salvar.", vm.PhotoMessage);
            vm.ShowDevicesCommand.Execute(null);
            Assert.False(vm.HandlePhotoShortcut());
        }
        finally { MainWindowViewModel.PhotoMessageDuration = previous; }
    }

    [Fact]
    public async Task Photo_success_and_writer_error_messages_use_saved_file()
    {
        using var inlineUi = new InlineUi();
        var db = TempDb();
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "Imagens", "DvrNext");
        var writer = new FakePhotoWriter();
        var photos = new CameraPhotoService(writer, folder);
        var picker = new NullPicker();
        await using var vm = new MainWindowViewModel(new AppOptions(db, false, null, true), picker, new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)), photoService: photos);
        await vm.InitializeAsync();
        var previous = MainWindowViewModel.PhotoMessageDuration;
        try
        {
            MainWindowViewModel.PhotoMessageDuration = TimeSpan.FromSeconds(30);
            var photo = new CapturedPhoto(new PhotoFrame(new byte[] { 1, 2, 3, 4 }, 1, 1), "DVR A", "Entrada", new DateTime(2026, 12, 23, 9, 8, 7));
            await vm.SaveCapturedPhotoAsync(photo);
            var first = Assert.Single(writer.Paths);
            Assert.Equal(Path.Combine(folder, "DVR A-Entrada-2026-12-23-09-08-07.png"), first);
            Assert.Equal($"Foto salva: {first}", vm.PhotoMessage);
            Assert.True(vm.IsPhotoMessageVisible);
            Assert.False(vm.IsPhotoMessageError);
            Assert.Equal("Abrir pasta", vm.ToastActionText);
            await vm.RunToastActionCommand.ExecuteAsync(null);
            Assert.Equal(folder, Assert.Single(picker.OpenedFolders));
            Assert.False(vm.IsPhotoMessageVisible);
            writer.Failure = new IOException("Disco cheio.");
            await vm.SaveCapturedPhotoAsync(photo);
            Assert.Equal("", vm.ToastActionText);
            Assert.Equal("Não foi possível salvar a foto: Disco cheio.", vm.PhotoMessage);
            Assert.True(vm.IsPhotoMessageVisible);
            Assert.True(vm.IsPhotoMessageError);
            Assert.Equal(2, writer.Paths.Count);
            Assert.Equal(first, writer.Paths[0]);
            Assert.EndsWith("DVR A-Entrada-2026-12-23-09-08-07-2.png", writer.Paths[1]);
        }
        finally { MainWindowViewModel.PhotoMessageDuration = previous; }
    }

    [Fact]
    public async Task Per_camera_quality_override_survives_swaps_and_global_changes_without_restarting_other_tiles()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using (var vm = NewVm(db, new FakeChannelProbe()))
        {
            await vm.InitializeAsync();
            var device = vm.Devices[0].Device;
            vm.AssignSlot(device, 0, 0);
            vm.AssignSlot(device, 1, 1);
            await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count >= 2 && vm.Slots[0].IsPlaying && vm.Slots[1].IsPlaying, 20000, "Duas câmeras deveriam estar tocando.");
            var initial = ReadLiveStarts(fake.Directory);
            var pid0 = initial.Single(s => s.Channel == "1").Pid;
            var pid1 = initial.Single(s => s.Channel == "2").Pid;
            vm.SetSlotQuality(0, QualityMode.Hd);
            await PumpUntilAsync(() => vm.Slots[0].IsPlaying && vm.Slots[0].QualityLabel == "HD" && ReadLiveStarts(fake.Directory).Count(s => s.Channel == "1") == 2, 20000, "O tile 0 deveria reiniciar em HD.");
            Assert.True(IsProcessAlive(pid1));
            Assert.Equal(1, ReadLiveStarts(fake.Directory).Count(s => s.Channel == "2"));
            var pid0b = ReadLiveStarts(fake.Directory).Where(s => s.Channel == "1" && s.Pid != pid0).Select(s => s.Pid).Single();
            Assert.True(IsProcessAlive(pid0b));

            vm.GlobalQualityIndex = 2; // HD+
            await PumpUntilAsync(() => vm.Slots[1].IsPlaying && vm.Slots[1].QualityLabel == "HD+", 20000, "O outro tile deveria seguir o novo perfil global.");
            await Task.Delay(300);
            Assert.Equal("HD", vm.Slots[0].QualityLabel);
            Assert.True(IsProcessAlive(pid0b));
            Assert.Equal(2, ReadLiveStarts(fake.Directory).Count(s => s.Channel == "1"));
            var pid1b = ReadLiveStarts(fake.Directory).Where(s => s.Channel == "2" && s.Pid != pid1).Select(s => s.Pid).Single();
            Assert.True(IsProcessAlive(pid1b));

            vm.SetSlotQuality(0, null);
            await PumpUntilAsync(() => vm.Slots[0].IsPlaying && vm.Slots[0].QualityLabel == "HD+", 20000, "Sem exceção, o tile deveria seguir o HD+ global.");
            await Task.Delay(300);
            Assert.True(IsProcessAlive(pid1b));
            Assert.Equal(2, ReadLiveStarts(fake.Directory).Count(s => s.Channel == "2"));

            vm.SetSlotQuality(0, QualityMode.Sd);
            await PumpUntilAsync(() => vm.Slots[0].IsPlaying && vm.Slots[0].QualityLabel == "SD", 20000, "O tile 0 deveria voltar ao perfil SD.");
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            using (var store = DvrNextStore.Open(db))
            {
                var saved = Preferences.Parse(store.GetSetting("preferences"));
                Assert.Equal(3, saved.View.Quality);
                Assert.Equal(1, saved.View.Slots[0]!.Quality);
                Assert.Equal(1, saved.View.Slots[0]!.QualityOverride);
                Assert.Equal(3, saved.View.Slots[1]!.Quality);
                Assert.Null(saved.View.Slots[1]!.QualityOverride);
            }
            vm.Shutdown();
        }
        await WaitUntilAsync(() => ReadLiveStarts(fake.Directory).All(s => !IsProcessAlive(s.Pid)), 12000);

        await using (var restored = NewVm(db, new FakeChannelProbe(), skipRestore: false))
        {
            await restored.InitializeAsync();
            Assert.Equal(2, restored.GlobalQualityIndex);
            Assert.Equal(QualityMode.Sd, restored.SlotQualityOverride(0));
            Assert.Null(restored.SlotQualityOverride(1));
            await PumpUntilAsync(() => restored.Slots[0].IsPlaying && restored.Slots[1].IsPlaying && restored.Slots[0].QualityLabel == "SD" && restored.Slots[1].QualityLabel == "HD+", 20000, "A restauração deveria manter a exceção e o perfil global.");
            restored.SwapSlots(0, 1);
            Assert.Null(restored.SlotQualityOverride(0));
            Assert.Equal(QualityMode.Sd, restored.SlotQualityOverride(1));
            await PumpUntilAsync(() => restored.Slots[0].IsPlaying && restored.Slots[1].IsPlaying && restored.Slots[0].QualityLabel == "HD+" && restored.Slots[1].QualityLabel == "SD", 20000, "A exceção deveria acompanhar a câmera na troca.");
            var device = restored.Devices[0].Device;
            restored.AssignSlot(device, 2, 1);
            Assert.Null(restored.SlotQualityOverride(1));
            restored.SetSlotQuality(0, QualityMode.Hd);
            Assert.Equal(QualityMode.Hd, restored.SlotQualityOverride(0));
            restored.CloseSlot(0);
            Assert.Null(restored.SlotQualityOverride(0));
        }
    }

    [Fact]
    public async Task Reconnect_restarts_only_target_tile_and_keeps_its_quality_override()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        vm.AssignSlot(device, 0, 0);
        vm.AssignSlot(device, 1, 1);
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count >= 2 && vm.Slots[0].IsPlaying && vm.Slots[1].IsPlaying, 20000, "As duas câmeras deveriam estar tocando.");
        var initial = ReadLiveStarts(fake.Directory);
        var pid0 = initial.Single(s => s.Channel == "1").Pid;
        var pid1 = initial.Single(s => s.Channel == "2").Pid;
        vm.SetSlotQuality(0, QualityMode.Hd);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying && vm.Slots[0].QualityLabel == "HD" && ReadLiveStarts(fake.Directory).Count(s => s.Channel == "1") == 2, 20000, "O tile 0 deveria reiniciar em HD.");
        var beforeReconnect = ReadLiveStarts(fake.Directory).Where(s => s.Channel == "1" && s.Pid != pid0).Select(s => s.Pid).Single();
        vm.ReconnectSlot(0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying && vm.Slots[0].QualityLabel == "HD" && ReadLiveStarts(fake.Directory).Count(s => s.Channel == "1") == 3, 20000, "Reconectar deveria reiniciar somente o tile em HD.");
        await Task.Delay(300);
        Assert.True(IsProcessAlive(pid1));
        Assert.Equal(1, ReadLiveStarts(fake.Directory).Count(s => s.Channel == "2"));
        Assert.Equal(QualityMode.Hd, vm.SlotQualityOverride(0));
        await WaitUntilAsync(() => !IsProcessAlive(beforeReconnect), 5000);
    }

    [Fact]
    public async Task Reconnect_slot_allows_user_initiated_login_retry_after_authentication_refusal()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        vm.AssignSlot(device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].Status.StartsWith("Autenticação recusada", StringComparison.Ordinal), 15000, "O tile deveria mostrar a recusa de autenticação.");
        Assert.Equal(1, dvr.LoginAttempts);
        await Task.Delay(2500);
        Assert.Equal(1, dvr.LoginAttempts);
        Assert.Empty(ReadLiveStarts(fake.Directory));
        dvr.RejectLogin = false;
        vm.ReconnectSlot(0);
        await PumpUntilAsync(() => dvr.LoginAttempts >= 2 && vm.Slots[0].IsPlaying && ReadLiveStarts(fake.Directory).Count >= 1, 20000, "Reconectar deveria permitir uma nova tentativa de login.");
        Assert.True(ReadLiveStarts(fake.Directory).Any());
    }

    [Fact]
    public async Task Playback_recording_open_starts_five_minutes_before_now_and_normal_search_starts_at_beginning()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        dvr.Recordings = [
            new Recording(0, Stamp.Parse("2026-10-26 09:00:00"), Stamp.Parse("2026-10-26 09:30:00"), "Timing"),
            new Recording(0, Stamp.Parse("2026-10-26 13:00:00"), Stamp.Parse("2026-10-26 13:30:00"), "Timing"),
        ];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var playback = vm.Playback;
        await playback.OpenRecordingAsync(vm.Devices[0].Device, 0, new DateTime(2026, 10, 26, 13, 15, 0));
        await PumpUntilAsync(() => playback.IsReady && playback.IsRunning && playback.Clock == "13:10:00", 15000, "A reprodução deveria iniciar 5 min antes da hora informada.");
        Assert.Equal("2026-10-26", playback.Date);
        Assert.Equal("00:00:00", playback.SearchFrom);
        Assert.Equal("23:59:59", playback.SearchTo);
        var option = Assert.Single(playback.Channels, c => c.IsChecked);
        Assert.Equal(0, option.Number);

        playback.StopCommand.Execute(null);
        playback.Date = "2026-10-26";
        playback.SearchFrom = "00:00:00";
        playback.SearchTo = "23:59:59";
        await playback.SearchCommand.ExecuteAsync(null);
        await PumpUntilAsync(() => playback.IsReady && playback.IsRunning && playback.Clock == "09:00:00", 15000, "A busca normal deveria começar pelo início da primeira gravação do período.");
        Assert.Equal("09:00:00", playback.Clock);
        Assert.Equal((0, 86399), (playback.RangeStart, playback.RangeEnd));

        // Três cliques seguidos somam 30 segundos e abrem uma conexão só.
        int Opened() => Directory.GetFiles(fake.Directory, "live-*.log").Length;
        await Task.Delay(700);
        var before = Opened();
        Assert.True(before > 0);
        for (var i = 0; i < 3; i++) playback.SkipForwardCommand.Execute(null);
        Assert.Equal("09:00:30", playback.Clock);
        Assert.False(playback.CanSavePhoto);
        Assert.Null(playback.CapturePhoto()); // imagem antiga com horário novo nunca vira foto
        await PumpUntilAsync(() => Opened() == before + 1 && playback.IsRunning, 15000, "O pulo deveria reabrir a gravação.");
        Assert.Equal("09:00:30", playback.Clock);
        await Task.Delay(700);
        Assert.Equal(before + 1, Opened());
    }

    [Fact]
    public async Task Playback_clock_follows_drawn_frame_pts_and_stands_still_without_a_new_frame()
    {
        Avalonia.Skia.SkiaPlatform.Initialize();
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        dvr.Recordings = [new Recording(0, Stamp.Parse("2026-10-26 13:00:00"), Stamp.Parse("2026-10-26 13:30:00"), "Timing")];
        using var fake = new FakeFfmpegEnvironment("pts");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var playback = vm.Playback;
        await playback.OpenRecordingAsync(vm.Devices[0].Device, 0, new DateTime(2026, 10, 26, 13, 0, 0));
        await PumpUntilAsync(() => playback.IsRunning && playback.PullFrame() && playback.Clock == "13:00:07", 15000, "O relógio deveria seguir o PTS do último quadro desenhado.");
        Assert.Equal("13:00:07", playback.Clock);
        Assert.False(playback.PullFrame());
        Assert.Equal("13:00:07", playback.Clock);
        playback.TogglePlayPauseCommand.Execute(null);
        Assert.True(playback.IsPaused);
        await Task.Delay(350);
        Assert.False(playback.PullFrame());
        Assert.Equal("13:00:07", playback.Clock);
    }

    [Fact]
    public async Task Playback_is_cleared_when_its_device_is_edited_or_deleted()
    {
        Avalonia.Skia.SkiaPlatform.Initialize();
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        dvr.Recordings = [new Recording(0, Stamp.Parse("2026-10-26 13:00:00"), Stamp.Parse("2026-10-26 13:30:00"), "Timing")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var playback = vm.Playback;
        async Task OpenAndDrawAsync(Device device)
        {
            await playback.OpenRecordingAsync(device, 0, new DateTime(2026, 10, 26, 13, 0, 0));
            await PumpUntilAsync(() => playback.IsRunning && playback.PullFrame(), 15000, "A reprodução deveria estar desenhando.");
            Assert.NotNull(playback.Bitmap);
        }
        void AssertCleared()
        {
            Assert.False(playback.IsRunning);
            Assert.False(playback.IsReady);
            Assert.Null(playback.Bitmap);
            Assert.False(playback.CanSavePhoto);
            Assert.Equal("", playback.TileTitle);
        }

        var device = vm.Devices[0].Device;
        await OpenAndDrawAsync(device);
        var changed = device.Config.Clone(); changed.Name = "DVR Editado";
        await vm.SaveDeviceAsync(device.Id, new NewDevice(changed, ""));
        AssertCleared();

        device = vm.Devices[0].Device;
        await OpenAndDrawAsync(device);
        vm.SelectedIndex = 0;
        vm.RequestDeleteCommand.Execute(null);
        Assert.True(vm.DeleteDialogOpen);
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);
        AssertCleared();
    }

    [Fact]
    public async Task Refused_connection_offers_the_registration_and_keeps_details_for_support()
    {
        using var inlineUi = new InlineUi();
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var db = TempDb();
        SeedLocal(db, port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        Assert.False(vm.ShowStartEdit);
        vm.StartCommand.Execute(null);
        await PumpUntilAsync(() => vm.ShowStartEdit, 15000, "A falha deveria oferecer o cadastro.");
        Assert.Contains("endereço e a porta estão certos", vm.StartText);
        vm.UpdateLiveSummary();
        Assert.Contains("Falha de comunicação com o DVR", vm.SystemSummary);
        vm.EditStartCommand.Execute(null);
        Assert.True(vm.DeviceDialog.IsOpen); Assert.True(vm.HasModalDialog); Assert.Equal("DVR Local", vm.DeviceDialog.Name);
    }

    [Fact]
    public async Task Playback_recording_open_handles_gaps_next_recording_last_recording_fallback_and_no_records()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var playback = vm.Playback;
        var device = vm.Devices[0].Device;
        dvr.Recordings = [new Recording(0, Stamp.Parse("2026-10-26 09:00:00"), Stamp.Parse("2026-10-26 09:30:00"), "Timing"), new Recording(0, Stamp.Parse("2026-10-26 13:00:00"), Stamp.Parse("2026-10-26 13:30:00"), "Timing")];
        await playback.OpenRecordingAsync(device, 0, new DateTime(2026, 10, 26, 11, 0, 0));
        await PumpUntilAsync(() => playback.IsRunning && playback.Clock == "13:00:00", 15000, "Sem gravação no horário, deveria abrir a próxima gravação.");
        Assert.Contains("próxima gravação", playback.Message);

        dvr.Recordings = [new Recording(0, Stamp.Parse("2026-10-26 10:00:00"), Stamp.Parse("2026-10-26 10:30:00"), "Timing"), new Recording(0, Stamp.Parse("2026-10-26 20:00:00"), Stamp.Parse("2026-10-26 20:10:00"), "Timing")];
        await playback.OpenRecordingAsync(device, 0, new DateTime(2026, 10, 26, 23, 50, 0));
        await PumpUntilAsync(() => playback.IsRunning && playback.Clock == "20:05:00", 15000, "Sem gravação depois, deveria abrir 5 min antes do fim da última.");
        Assert.Contains("Sem gravação nesse horário", playback.Message);
        Assert.Contains("última gravação", playback.Message);

        dvr.Recordings = [new Recording(0, Stamp.Parse("2026-10-26 20:00:00"), Stamp.Parse("2026-10-26 20:02:00"), "Timing")];
        await playback.OpenRecordingAsync(device, 0, new DateTime(2026, 10, 26, 23, 50, 0));
        await PumpUntilAsync(() => playback.IsRunning && playback.Clock == "20:00:00", 15000, "O recuo de 5 min não deveria passar do início da última gravação.");
        Assert.Contains("última gravação", playback.Message);

        dvr.Recordings = [];
        await playback.OpenRecordingAsync(device, 0, new DateTime(2026, 10, 26, 23, 50, 0));
        await PumpUntilAsync(() => !playback.IsBusy && !playback.IsReady && playback.Message == "Nenhuma gravação neste período.", 15000, "Sem nenhuma gravação, deveria mostrar a mensagem atual.");
        Assert.Equal("Nenhuma gravação neste período.", playback.Message);
        Assert.False(playback.IsReady);
    }

    [Theory]
    [InlineData("2026-10-25 23:30:00", "2026-10-26 00:30:00", "2026-10-26 00:20:00", "00:15:00", false)]
    [InlineData("2026-10-25 23:30:00", "2026-10-26 00:30:00", "2026-10-26 10:05:00", "00:25:00", true)]
    [InlineData("2026-10-26 23:30:00", "2026-10-27 00:30:00", "2026-10-26 23:50:00", "23:45:00", false)]
    public async Task Playback_recording_open_clips_cross_midnight_recording_to_search_day(
        string recordStart, string recordEnd, string localNowText, string expectedClock, bool expectsLastNotice)
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        dvr.Recordings = [new Recording(0, Stamp.Parse(recordStart), Stamp.Parse(recordEnd), "Timing")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var playback = vm.Playback;
        var now = DateTime.ParseExact(localNowText, "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        await playback.OpenRecordingAsync(vm.Devices[0].Device, 0, now);
        await PumpUntilAsync(() => playback.IsRunning || playback.Message == "Não há gravação a partir deste horário.", 15000, "A reprodução deveria abrir uma gravação do dia pesquisado.");
        Assert.Equal("2026-10-26", playback.Date);
        Assert.Equal(expectedClock, playback.Clock);
        if (expectsLastNotice)
        {
            Assert.Contains("última gravação", playback.Message);
            Assert.DoesNotContain("próxima gravação", playback.Message);
        }
        else Assert.DoesNotContain("Sem gravação", playback.Message);
    }

    [Fact]
    public async Task Recording_menu_action_exits_tv_opens_today_with_channel_and_keeps_live_stream()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada"), new Channel(1, "Garagem")];
        var now = DateTime.Today.AddHours(13).AddMinutes(20).AddSeconds(30);
        var date = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        dvr.Recordings = [new Recording(0, Stamp.Parse($"{date} 12:00:00"), Stamp.Parse($"{date} 14:00:00"), "Timing")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada", "Garagem");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        vm.AssignSlot(device, 0, 0);
        Assert.True(vm.Slots[0].IsStreaming);
        vm.ToggleTvModeCommand.Execute(null);
        Assert.True(vm.IsTvMode);
        vm.OpenRecordingForSlot(0, now);
        Assert.False(vm.IsTvMode);
        Assert.Equal("playback", vm.Page);
        Assert.True(vm.Slots[0].IsAssigned);
        Assert.True(vm.Slots[0].IsStreaming);
        var playback = vm.Playback;
        await PumpUntilAsync(() => playback.IsReady && playback.IsRunning && playback.Clock == "13:15:30", 15000, "O menu deveria abrir a gravação de hoje 5 min antes da hora atual.");
        Assert.Equal(date, playback.Date);
        Assert.Equal("00:00:00", playback.SearchFrom);
        Assert.Equal("23:59:59", playback.SearchTo);
        Assert.Equal(0, playback.SelectedDeviceIndex);
        Assert.Equal(0, Assert.Single(playback.Channels, c => c.IsChecked).Number);
        Assert.True(vm.Slots[0].IsStreaming);
    }

    [Fact]
    public void Sidebar_channel_drag_uses_an_eight_pixel_threshold_and_treats_small_movement_as_click()
    {
        var start = new Point(100, 100);
        Assert.False(MainWindow.ChannelDragExceeded(start, new Point(107.9, 100)));
        Assert.False(MainWindow.ChannelDragExceeded(start, new Point(100, 107.9)));
        Assert.True(MainWindow.ChannelDragExceeded(start, new Point(108, 100)));
        Assert.True(MainWindow.ChannelDragExceeded(start, new Point(100, 92)));
        Assert.False(MainWindow.ChannelDragExceeded(start, new Point(105.6, 105.6)));
        Assert.True(MainWindow.ChannelDragExceeded(start, new Point(105.7, 105.7)));
    }

    [Fact]
    public async Task Dropping_a_channel_replaces_the_target_tile_and_simple_click_keeps_selected_slot()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Garagem", "Pátio"]));
        await using var vm = await LoadedVmAsync(db);
        var row = vm.Devices[0];
        vm.SelectSlot(1);
        vm.OnSidebarChannelClicked(row, row.Channels[0]);
        Assert.Equal("DVR A · Entrada", vm.Slots[1].Title);
        Assert.Equal(1, vm.SelectedSlot);
        vm.DropSidebarChannel(row, row.Channels[2], 3);
        Assert.Equal("DVR A · Pátio", vm.Slots[3].Title);
        Assert.Equal(3, vm.SelectedSlot);
        Assert.Equal("DVR A · Entrada", vm.Slots[1].Title);
        Assert.Null(vm.SlotQualityOverride(3));
        vm.DropSidebarChannel(row, row.Channels[0], 64);
        Assert.Equal("DVR A · Pátio", vm.Slots[3].Title);
    }

    [Fact]
    public async Task Expanded_tile_recovers_when_closed_and_free_tile_does_not_expand()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = await LoadedVmAsync(db);
        vm.SelectSlot(0);
        Assert.False(vm.CanToggleExpand);
        vm.ToggleExpandCommand.Execute(null);
        Assert.False(vm.TileExpanded);
        vm.Slots[0].Attach(new Binding(vm.Devices[0].Device.Id, 0, "DVR A · Entrada"));
        Assert.True(vm.CanToggleExpand);
        vm.ToggleExpandCommand.Execute(null);
        Assert.True(vm.TileExpanded);
        Assert.True(vm.Slots[0].IsVisible);
        vm.CloseSlot(0);
        Assert.False(vm.TileExpanded);
        Assert.False(vm.CanCloseSelected);
        Assert.False(vm.CanToggleExpand);
        Assert.True(vm.Slots[0].IsVisible);
        // Mesmo que um estado ampliado fique vazio, "Ver todas" continua disponível.
        vm.SelectSlot(2); vm.TileExpanded = true;
        Assert.True(vm.CanToggleExpand);
        vm.ToggleExpandCommand.Execute(null);
        Assert.False(vm.TileExpanded);
    }

    [Fact]
    public async Task Dense_grids_mark_tiles_compact_and_expand_restores_regular_labels()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = await LoadedVmAsync(db);
        Assert.All(vm.Slots, s => Assert.False(s.IsCompact));
        vm.ChooseLayoutCommand.Execute(7);
        Assert.All(vm.Slots, s => Assert.True(s.IsCompact));
        vm.TileExpanded = true;
        Assert.All(vm.Slots, s => Assert.False(s.IsCompact));
        vm.ChooseLayoutCommand.Execute(1);
        Assert.All(vm.Slots, s => Assert.False(s.IsCompact));
    }

    [Fact]
    public async Task Compact_tile_label_shows_only_camera_name_while_full_title_is_preserved()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = await LoadedVmAsync(db);
        var slot = vm.Slots[0];
        slot.Attach(new Binding(vm.Devices[0].Device.Id, 0, "DVR A · Entrada"));
        Assert.False(slot.IsCompact);
        Assert.Equal("DVR A · Entrada", slot.LabelTitle);
        vm.ChooseLayoutCommand.Execute(7);
        Assert.True(slot.IsCompact);
        Assert.Equal("Entrada", slot.LabelTitle);
        Assert.Equal("DVR A · Entrada", slot.Title);
        vm.ToggleExpandCommand.Execute(null);
        Assert.False(slot.IsCompact);
        Assert.Equal("DVR A · Entrada", slot.LabelTitle);
    }

    [Fact]
    public void Live_policy_defines_slow_ladder_jitter_and_default_windows()
    {
        var policy = LiveStreamPolicy.Default;
        Assert.Equal(TimeSpan.FromSeconds(30), policy.FirstFrameTimeout);
        Assert.Equal(TimeSpan.FromSeconds(15), policy.FrozenFrameTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), policy.HealthyResetAfter);
        Assert.Equal(TimeSpan.FromMinutes(10), policy.MainQualityRetryInterval);
        Assert.False(policy.MainQualityRetryDue(TimeSpan.FromMinutes(10) - TimeSpan.FromMilliseconds(1)));
        Assert.True(policy.MainQualityRetryDue(TimeSpan.FromMinutes(10)));
        var ladder = Enumerable.Range(1, 8).Select(i => policy.SlowRetryDelay(i)).ToArray();
        Assert.Equal(new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5) }, ladder);
        Assert.Equal(TimeSpan.FromSeconds(10), LiveStreamPolicy.AddJitter(TimeSpan.FromSeconds(10), 0));
        Assert.Equal(TimeSpan.FromSeconds(11), LiveStreamPolicy.AddJitter(TimeSpan.FromSeconds(10), 0.5));
        Assert.Equal(TimeSpan.FromSeconds(12), LiveStreamPolicy.AddJitter(TimeSpan.FromSeconds(10), 1));
        Assert.Equal(TimeSpan.FromSeconds(2), Mosaic.RetryDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(16), Mosaic.RetryDelay(100));
    }

    [Theory]
    [InlineData("not-found", "Stream não encontrado no DVR.")]
    [InlineData("unsupported", "O stream não contém vídeo H.264/H.265 compatível.")]
    public async Task Live_not_found_or_unsupported_retries_forever_with_slow_notice(string mode, string reason)
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var exe = CopyFakeFfmpeg(mode);
            var directory = Path.GetDirectoryName(exe)!;
            var policy = new LiveStreamPolicy
            {
                SlowRetryDelays = [TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(25)],
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0,
                FirstFrameTimeout = TimeSpan.FromSeconds(5),
                FrozenFrameTimeout = TimeSpan.FromSeconds(5)
            };
            var slot = NewLocalLiveSlot(manager, () => exe, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => slot.ConsecutiveFailures >= 6, 10000, "O tile deveria insistir após várias falhas lentas.");
                Assert.True(slot.SlowRetryAttempts >= 5);
                Assert.True(ReadLiveAttempts(directory).Count >= 5);
                Assert.Contains(reason, slot.Status);
                Assert.Contains("Nova tentativa em 1 min", slot.Status);
            }
            finally { slot.Dispose(); }
            await WaitForFakeProcessesToExitAsync(directory);
        }
    }

    [Fact]
    public async Task Live_generic_ffmpeg_start_exception_retries_slowly_instead_of_stopping()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var attempts = 0;
            var policy = new LiveStreamPolicy
            {
                SlowRetryDelays = [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)],
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0
            };
            var slot = NewLocalLiveSlot(manager, () =>
            {
                Interlocked.Increment(ref attempts);
                throw new MediaException("FFmpeg não encontrado para o teste.");
            }, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => Volatile.Read(ref attempts) >= 6 && slot.ConsecutiveFailures >= 6, 10000, "Uma exceção genérica não pode encerrar o loop.");
                Assert.Contains("FFmpeg não encontrado para o teste.", slot.Status);
                Assert.Contains("Nova tentativa em 1 min", slot.Status);
                Assert.True(slot.SlowRetryAttempts >= 5);
            }
            finally { slot.Dispose(); }
        }
    }

    [Fact]
    public async Task Live_loop_stops_when_device_or_channel_is_removed_from_registration()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var registered = 1;
            var attempts = 0;
            var policy = new LiveStreamPolicy
            {
                SlowRetryDelays = [TimeSpan.FromMilliseconds(150)],
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0
            };
            var slot = NewLocalLiveSlot(manager, () =>
            {
                Interlocked.Increment(ref attempts);
                throw new MediaException("Falha genérica de teste.");
            }, policy, (_, _) => Volatile.Read(ref registered) != 0);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => Volatile.Read(ref attempts) >= 1 && slot.ConsecutiveFailures >= 1, 3000, "A primeira tentativa deveria acontecer.");
                Volatile.Write(ref registered, 0);
                await PumpUntilAsync(() => slot.Status == "Canal removido do cadastro.", 3000, "O loop deveria encerrar após a remoção.");
                Assert.False(slot.IsStreaming);
                Assert.Equal(LiveSlotConnectionState.NoSignal, slot.ConnectionState);
                Assert.Equal("Canal removido do cadastro.", slot.Status);
                var stoppedAt = Volatile.Read(ref attempts);
                await Task.Delay(350);
                Assert.Equal(stoppedAt, Volatile.Read(ref attempts));
            }
            finally { slot.Dispose(); }
        }
    }

    [Fact]
    public async Task Live_failures_reset_after_healthy_decoded_video_and_retry_wait_uses_jitter()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var failingExe = CopyFakeFfmpeg("not-found");
            var liveExe = CopyFakeFfmpeg("live");
            var current = failingExe;
            var jitterSamples = 0;
            var policy = new LiveStreamPolicy
            {
                SlowRetryDelays = [TimeSpan.FromMilliseconds(200)],
                HealthyResetAfter = TimeSpan.FromMilliseconds(1500),
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => { Interlocked.Increment(ref jitterSamples); return 0.5; },
                FirstFrameTimeout = TimeSpan.FromSeconds(2),
                FrozenFrameTimeout = TimeSpan.FromSeconds(2)
            };
            var slot = NewLocalLiveSlot(manager, () => current, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => slot.ConsecutiveFailures >= 1 && slot.SlowRetryAttempts >= 1, 3000, "A falha deveria ser contabilizada.");
                Assert.Contains("Nova tentativa em 1 min", slot.Status);
                current = liveExe;
                await PumpUntilAsync(() => slot.IsPlaying, 4000, "O tile deveria recuperar quando o stream voltar.");
                Assert.Equal(1, slot.ConsecutiveFailures);
                Assert.Equal(0, slot.SlowRetryAttempts);
                Assert.True(Volatile.Read(ref jitterSamples) > 0);
                await PumpUntilAsync(() => slot.ConsecutiveFailures == 0, 5000, "As falhas deveriam zerar após o período saudável.");
                Assert.True(slot.IsPlaying);
            }
            finally { slot.Dispose(); }
            await WaitForFakeProcessesToExitAsync(Path.GetDirectoryName(liveExe)!);
            await WaitForFakeProcessesToExitAsync(Path.GetDirectoryName(failingExe)!);
        }
    }

    [Fact]
    public async Task Live_hd_fallback_retries_requested_quality_after_interval()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var exe = CopyFakeFfmpeg("hd-fallback");
            var directory = Path.GetDirectoryName(exe)!;
            var policy = new LiveStreamPolicy
            {
                MainQualityRetryInterval = TimeSpan.FromMilliseconds(600),
                FailureRetryDelay = _ => TimeSpan.FromMilliseconds(25),
                SlowRetryDelays = [TimeSpan.FromMilliseconds(25)],
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0,
                FirstFrameTimeout = TimeSpan.FromSeconds(2),
                FrozenFrameTimeout = TimeSpan.FromSeconds(2)
            };
            var slot = NewLocalLiveSlot(manager, () => exe, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Hd, 1);
                await PumpUntilAsync(() => ReadLiveAttempts(directory).Count(a => a.Quality == "main") >= 2, 10000, "O perfil principal deveria ser tentado de novo após o intervalo.");
                var attempts = ReadLiveAttempts(directory);
                Assert.True(attempts.Count(a => a.Quality == "main") >= 2);
                Assert.Contains(attempts, a => a.Quality == "sub");
            }
            finally { slot.Dispose(); }
            await WaitForFakeProcessesToExitAsync(directory);
        }
    }

    [Fact]
    public async Task Live_slot_reconnects_as_common_failure_when_stream_freezes()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var exe = CopyFakeFfmpeg("freeze");
            var directory = Path.GetDirectoryName(exe)!;
            var policy = new LiveStreamPolicy
            {
                FirstFrameTimeout = TimeSpan.FromSeconds(2),
                FrozenFrameTimeout = TimeSpan.FromMilliseconds(200),
                HealthyResetAfter = TimeSpan.FromSeconds(2),
                SlowRetryDelays = [TimeSpan.FromSeconds(5)],
                FailureRetryDelay = _ => TimeSpan.FromMilliseconds(800),
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0
            };
            var slot = NewLocalLiveSlot(manager, () => exe, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => slot.Status.Contains("sem quadro novo", StringComparison.Ordinal), 8000, "O vigia deveria derrubar o FFmpeg congelado.");
                Assert.True(slot.ConsecutiveFailures >= 1);
                Assert.Equal(0, slot.SlowRetryAttempts);
                Assert.Contains("reconectando", slot.Status);
                await PumpUntilAsync(() => ReadLiveAttempts(directory).Count >= 2, 6000, "A câmera deveria reconectar como falha comum.");
                await PumpUntilAsync(() => slot.IsPlaying, 3000, "A nova tentativa deveria voltar a exibir imagem.");
            }
            finally { slot.Dispose(); }
            await WaitForFakeProcessesToExitAsync(directory);
        }
    }

    [Fact]
    public async Task Live_watchdog_does_not_restart_a_suspended_tile()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var exe = CopyFakeFfmpeg("freeze");
            var directory = Path.GetDirectoryName(exe)!;
            var policy = new LiveStreamPolicy
            {
                FirstFrameTimeout = TimeSpan.FromSeconds(2),
                FrozenFrameTimeout = TimeSpan.FromMilliseconds(1000),
                HealthyResetAfter = TimeSpan.FromSeconds(2),
                FailureRetryDelay = _ => TimeSpan.FromMilliseconds(30),
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0
            };
            var slot = NewLocalLiveSlot(manager, () => exe, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => slot.IsPlaying, 3000, "O tile deveria começar a tocar.");
                var started = ReadLiveAttempts(directory).Count;
                slot.Suspend();
                Assert.False(slot.IsStreaming);
                await Task.Delay(1300);
                Assert.Equal(started, ReadLiveAttempts(directory).Count);
                Assert.False(slot.IsPlaying);
                Assert.Equal("", slot.Status);
                Assert.Equal(0, slot.ConsecutiveFailures);
            }
            finally { slot.Dispose(); }
            await WaitForFakeProcessesToExitAsync(directory);
        }
    }

    [Fact]
    public async Task Auth_refused_loops_end_and_clicking_device_resumes_all_tiles()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = NewVm(db, WorkingProbeForFourChannels());
        await vm.InitializeAsync();
        AssignSwappedAuthTiles(vm, vm.Devices[0].Device);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.Status.StartsWith("Autenticação recusada pelo DVR", StringComparison.Ordinal) && !s.IsStreaming), 10000, "Os quatro loops deveriam encerrar por senha recusada e liberar IsStreaming.");
        Assert.Equal(1, dvr.LoginAttempts);
        Assert.Empty(ReadLiveStarts(fake.Directory));
        Assert.All(vm.Slots.Take(4), s => Assert.Equal(LiveSlotConnectionState.NoSignal, s.ConnectionState));
        vm.SelectedSlot = 1;
        Assert.Equal("Sem sinal", vm.SelectedStreamState);
        Assert.Contains("Autenticação recusada", vm.SelectedStreamTechnical);
        dvr.RejectLogin = false;
        vm.OnSidebarDeviceClicked(vm.Devices[0]);
        await PumpUntilAsync(() => dvr.LoginAttempts >= 2 && vm.Slots.Take(4).All(s => s.IsPlaying), 20000, "Clicar no dispositivo deveria trazer os quatro tiles.");
        Assert.Equal(2, dvr.LoginAttempts);
        AssertSwappedAuthTiles(vm);
        var pids = ReadLiveStarts(fake.Directory).Select(a => a.Pid).OrderBy(p => p).ToArray();
        Assert.Equal(4, pids.Length);
        vm.OnSidebarDeviceClicked(vm.Devices[0]);
        await Task.Delay(600);
        Assert.Equal(pids, ReadLiveStarts(fake.Directory).Select(a => a.Pid).OrderBy(p => p).ToArray());
        Assert.All(vm.Slots.Take(4), s => Assert.True(s.IsPlaying));
        Assert.Equal(2, dvr.LoginAttempts);
    }

    [Fact]
    public async Task Auth_refused_loops_end_and_reconnecting_one_tile_resumes_the_others()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = NewVm(db, WorkingProbeForFourChannels());
        await vm.InitializeAsync();
        AssignSwappedAuthTiles(vm, vm.Devices[0].Device);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.Status.StartsWith("Autenticação recusada pelo DVR", StringComparison.Ordinal) && !s.IsStreaming), 10000, "Os quatro loops deveriam encerrar por senha recusada.");
        dvr.RejectLogin = false;
        vm.ReconnectSlot(0);
        await PumpUntilAsync(() => dvr.LoginAttempts >= 2 && vm.Slots.Take(4).All(s => s.IsPlaying), 20000, "Reconectar um tile deveria retomar os outros três.");
        Assert.Equal(2, dvr.LoginAttempts);
        AssertSwappedAuthTiles(vm);
        await PumpUntilAsync(() => ReadLiveStarts(fake.Directory).Count >= 4, 5000, "Os quatro tiles deveriam abrir seus streams.");
        Assert.Equal(4, ReadLiveStarts(fake.Directory).Count);
    }

    [Fact]
    public async Task Protocol_auth_refusal_verify_channels_resumes_all_tiles()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        await using var vm = NewVm(db, WorkingProbeForFourChannels());
        await vm.InitializeAsync();
        AssignSwappedAuthTiles(vm, vm.Devices[0].Device);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.Status.StartsWith("Autenticação recusada pelo DVR", StringComparison.Ordinal) && !s.IsStreaming), 10000, "Os quatro loops deveriam encerrar por senha recusada.");
        dvr.RejectLogin = false;
        await vm.ScanChannelsCommand.ExecuteAsync(null);
        await PumpUntilAsync(() => dvr.LoginAttempts >= 2 && vm.Slots.Take(4).All(s => s.IsPlaying), 20000, "Verificar canais deveria fazer login e trazer os quatro tiles.");
        Assert.Equal(2, dvr.LoginAttempts);
        AssertSwappedAuthTiles(vm);
    }

    [Fact]
    public async Task Rtsp_auth_refusal_clicking_device_resumes_all_tiles()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("auth-gate");
        File.WriteAllText(Path.Combine(fake.Directory, "deny-auth"), "1");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        var probe = new FakeChannelProbe();
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        AssignSwappedAuthTiles(vm, vm.Devices[0].Device);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.Status.StartsWith("Autenticação recusada", StringComparison.Ordinal) && !s.IsStreaming), 15000, "Os quatro tiles deveriam encerrar por recusa RTSP.");
        await PumpUntilAsync(() => !vm.IsSelectedDeviceScanning, 5000, "A verificação automática deveria terminar.");
        for (ushort i = 0; i < 4; i++) probe.Results[i] = ChannelProbeResult.Success("H264 · 320×180 · CPU");
        Assert.Equal(1, dvr.LoginAttempts);
        Assert.True(vm.Devices[0].State == DeviceConnectionState.Online);
        var firstWave = ReadLiveStarts(fake.Directory).Count;
        Assert.True(firstWave >= 4);
        File.Delete(Path.Combine(fake.Directory, "deny-auth"));
        vm.SelectedSlot = 1;
        Assert.Equal("Sem sinal", vm.SelectedStreamState);
        vm.OnSidebarDeviceClicked(vm.Devices[0]);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.IsPlaying), 15000, "Clicar no dispositivo deveria refazer os quatro tiles após a recusa RTSP.");
        AssertSwappedAuthTiles(vm);
        Assert.Equal(1, dvr.LoginAttempts);
        Assert.True(ReadLiveStarts(fake.Directory).Count > firstWave);
    }

    [Fact]
    public async Task Rtsp_auth_refusal_reconnecting_one_tile_resumes_the_others()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("auth-gate");
        File.WriteAllText(Path.Combine(fake.Directory, "deny-auth"), "1");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        var probe = new FakeChannelProbe();
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        AssignSwappedAuthTiles(vm, vm.Devices[0].Device);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.Status.StartsWith("Autenticação recusada", StringComparison.Ordinal) && !s.IsStreaming), 15000, "Os quatro tiles deveriam encerrar por recusa RTSP.");
        await PumpUntilAsync(() => !vm.IsSelectedDeviceScanning, 5000, "A verificação automática deveria terminar.");
        for (ushort i = 0; i < 4; i++) probe.Results[i] = ChannelProbeResult.Success("H264 · 320×180 · CPU");
        var firstWave = ReadLiveStarts(fake.Directory).Count;
        File.Delete(Path.Combine(fake.Directory, "deny-auth"));
        vm.ReconnectSlot(0);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.IsPlaying), 15000, "Reconectar um tile deveria retomar os outros três após a recusa RTSP.");
        AssertSwappedAuthTiles(vm);
        Assert.Equal(1, dvr.LoginAttempts);
        Assert.True(ReadLiveStarts(fake.Directory).Count > firstWave);
    }

    [Fact]
    public async Task Rtsp_auth_refusal_verify_channels_resumes_all_tiles()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("auth-gate");
        File.WriteAllText(Path.Combine(fake.Directory, "deny-auth"), "1");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        var probe = new FakeChannelProbe();
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        AssignSwappedAuthTiles(vm, vm.Devices[0].Device);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.Status.StartsWith("Autenticação recusada", StringComparison.Ordinal) && !s.IsStreaming), 15000, "Os quatro tiles deveriam encerrar por recusa RTSP.");
        await PumpUntilAsync(() => !vm.IsSelectedDeviceScanning, 5000, "A verificação automática deveria terminar.");
        for (ushort i = 0; i < 4; i++) probe.Results[i] = ChannelProbeResult.Success("H264 · 320×180 · CPU");
        var firstWave = ReadLiveStarts(fake.Directory).Count;
        File.Delete(Path.Combine(fake.Directory, "deny-auth"));
        await vm.ScanChannelsCommand.ExecuteAsync(null);
        await PumpUntilAsync(() => vm.Slots.Take(4).All(s => s.IsPlaying), 15000, "Verificar canais deveria retomar os quatro tiles após a recusa RTSP.");
        AssertSwappedAuthTiles(vm);
        Assert.Equal(1, dvr.LoginAttempts);
        Assert.True(ReadLiveStarts(fake.Directory).Count > firstWave);
    }

    [Fact]
    public async Task Selected_status_bar_shows_no_signal_for_slow_retry_message()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("not-found");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        var probe = new FakeChannelProbe { Results = { [0] = ChannelProbeResult.Success("H264 · 320×180 · CPU") } };
        await using var vm = NewVm(db, probe);
        await vm.InitializeAsync();
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].Status.Contains("Nova tentativa em 1 min", StringComparison.Ordinal), 10000, "O tile deveria mostrar a espera lenta.");
        vm.SelectedSlot = 1;
        vm.SelectSlot(0);
        Assert.Equal("Sem sinal", vm.SelectedStreamState);
        Assert.Contains("Nova tentativa em 1 min", vm.SelectedStreamTechnical);
        // No vídeo, só o aviso simples; o motivo fica na barra de status.
        Assert.Equal("Sem imagem\nTentando de novo sozinho", vm.Slots[0].TileMessage);
        Assert.Contains("Nova tentativa em 1 min", vm.StatusFields.Single(f => f.Label == "SITUAÇÃO").Value);
    }

    [Fact]
    public async Task Options_persist_auto_reopen_and_prevent_sleep_and_shutdown_does_not_save_unsaved_changes()
    {
        var db = TempDb();
        var picker = new NullPicker();
        StartupService Startup() => new(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db));
        await using (var vm = new MainWindowViewModel(new AppOptions(db, false, null, true), picker, Startup()))
        {
            await vm.InitializeAsync();
            Assert.True(vm.OptionPreventSleep); Assert.False(vm.OptionAutoReopen);
            vm.OptionAutoReopen = true; vm.OptionPreventSleep = false;
            await vm.SaveOptionsCommand.ExecuteAsync(null);
            using var store = DvrNextStore.Open(db);
            var saved = Preferences.Parse(store.GetSetting("preferences"));
            Assert.True(saved.AutoReopen); Assert.False(saved.PreventSleep);
        }
        await using (var restored = new MainWindowViewModel(new AppOptions(db, false, null, false), picker, Startup()))
        {
            await restored.InitializeAsync();
            Assert.True(restored.OptionAutoReopen); Assert.False(restored.OptionPreventSleep);
            restored.OptionAutoReopen = false; restored.OptionPreventSleep = true;
            restored.Shutdown();
            using var store = DvrNextStore.Open(db);
            var saved = Preferences.Parse(store.GetSetting("preferences"));
            Assert.True(saved.AutoReopen); Assert.False(saved.PreventSleep);
        }
        await using (var again = new MainWindowViewModel(new AppOptions(db, false, null, false), picker, Startup()))
        {
            await again.InitializeAsync();
            Assert.True(again.OptionAutoReopen); Assert.False(again.OptionPreventSleep);
        }
    }

    [Fact]
    public async Task Open_logs_folder_command_opens_and_creates_the_database_side_logs_directory()
    {
        var db = TempDb();
        var picker = new NullPicker();
        await using var vm = new MainWindowViewModel(new AppOptions(db, false, null, true), picker, new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)));
        await vm.InitializeAsync();
        vm.OpenLogsFolderCommand.Execute(null);
        var expected = Path.Combine(Path.GetDirectoryName(db)!, "logs");
        Assert.Equal(expected, Assert.Single(picker.OpenedFolders));
        Assert.True(Directory.Exists(expected));
        Assert.Equal("Pasta de registros aberta.", vm.OptionsMessage);
    }

    [Fact]
    public async Task Health_line_reports_memory_handles_ffmpeg_processes_and_cameras_with_image()
    {
        var db = TempDb();
        await using var vm = await LoadedVmAsync(db);
        var line = vm.BuildHealthLine();
        Assert.StartsWith("Saúde: memória ", line);
        Assert.Contains("MB, handles", line);
        Assert.Contains("processos FFmpeg", line);
        Assert.Contains("câmeras com imagem 0/0", line);
    }

    [Fact]
    public async Task Sleep_inhibition_follows_live_picture_tv_mode_option_and_stop()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        var probe = new FakeChannelProbe { Results = { [0] = ChannelProbeResult.Success("H264 · 320×180 · CPU") } };
        var sleep = new RecordingSleepBackend();
        await using var vm = NewVm(db, probe, sleepBackend: sleep);
        await vm.InitializeAsync();
        Assert.True(vm.OptionPreventSleep);
        Assert.Empty(sleep.Snapshot());
        var device = vm.Devices[0].Device;
        vm.AssignSlot(device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying, 12000, "O tile deveria tocar para ativar a inibição.");
        await WaitLastSleepAsync(sleep, true, false);
        vm.ToggleTvModeCommand.Execute(null);
        await WaitLastSleepAsync(sleep, true, true);
        vm.ToggleTvModeCommand.Execute(null);
        await WaitLastSleepAsync(sleep, true, false);
        vm.OptionPreventSleep = false;
        await vm.SaveOptionsCommand.ExecuteAsync(null);
        await WaitLastSleepAsync(sleep, false, false);
        vm.OptionPreventSleep = true;
        await vm.SaveOptionsCommand.ExecuteAsync(null);
        await WaitLastSleepAsync(sleep, true, false);
        vm.StopAllSlotsCommand.Execute(null);
        await WaitLastSleepAsync(sleep, false, false);
        vm.AssignSlot(device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying, 12000, "O tile deveria voltar a tocar.");
        await WaitLastSleepAsync(sleep, true, false);
        vm.CloseSlot(0);
        await WaitLastSleepAsync(sleep, false, false);
        Assert.Single(sleep.Snapshot().Select(c => c.ThreadId).Distinct());
    }

    [Fact]
    public async Task Logging_records_camera_state_failures_and_watchdog_once_per_change()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var exe = CopyFakeFfmpeg("freeze");
            var directory = Path.GetDirectoryName(exe)!;
            var logsDirectory = Path.Combine(Path.GetTempPath(), "dvrnext-livelog-" + Guid.NewGuid().ToString("N"));
            var previous = AppLog.Current;
            var log = new FileLog(logsDirectory, new LogOptions());
            AppLog.Attach(log);
            var policy = new LiveStreamPolicy
            {
                FirstFrameTimeout = TimeSpan.FromSeconds(2),
                FrozenFrameTimeout = TimeSpan.FromMilliseconds(700),
                HealthyResetAfter = TimeSpan.FromSeconds(2),
                SlowRetryDelays = [TimeSpan.FromSeconds(5)],
                FailureRetryDelay = _ => TimeSpan.FromMilliseconds(500),
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0
            };
            var slot = NewLocalLiveSlot(manager, () => exe, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => slot.IsPlaying, 5000, "O tile deveria exibir a imagem inicial.");
                await PumpUntilAsync(() => slot.Status.Contains("sem quadro novo", StringComparison.Ordinal), 10000, "O vigia deveria registrar a parada.");
                await PumpUntilAsync(() => slot.IsPlaying, 8000, "O tile deveria reconectar e exibir imagem.");
                Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
                var file = Assert.Single(Directory.GetFiles(logsDirectory, "dvrnext-*.log"));
                var text = File.ReadAllText(file);
                Assert.Contains("com imagem", text);
                Assert.Contains("sem imagem", text);
                Assert.Contains("Vigia de imagem", text);
                Assert.Contains("Falha de vídeo (FFmpeg)", text);
                Assert.Contains("sem quadro novo", text);
                Assert.DoesNotContain("test-only", text);
            }
            finally { slot.Dispose(); AppLog.Attach(previous); await log.DisposeAsync(); }
            await WaitForFakeProcessesToExitAsync(directory);
        }
    }

    [Fact]
    public async Task Logging_suppresses_repeated_identical_ffmpeg_failures_until_the_reason_changes()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var exe = CopyFakeFfmpeg("not-found");
            var directory = Path.GetDirectoryName(exe)!;
            var logsDirectory = Path.Combine(Path.GetTempPath(), "dvrnext-slowlog-" + Guid.NewGuid().ToString("N"));
            var previous = AppLog.Current;
            var log = new FileLog(logsDirectory, new LogOptions());
            AppLog.Attach(log);
            var policy = new LiveStreamPolicy
            {
                FirstFrameTimeout = TimeSpan.FromSeconds(2),
                FrozenFrameTimeout = TimeSpan.FromSeconds(2),
                SlowRetryDelays = [TimeSpan.FromMilliseconds(60)],
                DevicePollInterval = TimeSpan.FromMilliseconds(10),
                JitterSample = () => 0
            };
            var slot = NewLocalLiveSlot(manager, () => exe, policy);
            try
            {
                slot.Start(device, new Binding(device.Id, 0, "DVR Local · Entrada"), QualityMode.Sd, 1);
                await PumpUntilAsync(() => slot.SlowRetryAttempts >= 3, 8000, "O tile deveria insistir na falha lenta.");
                Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
                var text = File.ReadAllText(Assert.Single(Directory.GetFiles(logsDirectory, "dvrnext-*.log")));
                Assert.Contains("Stream não encontrado no DVR.", text);
                Assert.Equal(1, text.Split("Falha de vídeo (FFmpeg) em").Length - 1);
                Assert.Equal(1, text.Split("Câmera 'DVR Local · Entrada' (posição 1): sem imagem").Length - 1);
            }
            finally { slot.Dispose(); AppLog.Attach(previous); await log.DisposeAsync(); }
            await WaitForFakeProcessesToExitAsync(directory);
        }
    }

    [Fact]
    public async Task Logging_records_device_state_changes_without_repeating_unchanged_states()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        dvr.Channels = [new Channel(0, "Entrada")];
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        var logsDirectory = Path.Combine(Path.GetTempPath(), "dvrnext-devlog-" + Guid.NewGuid().ToString("N"));
        var previous = AppLog.Current;
        var log = new FileLog(logsDirectory, new LogOptions());
        AppLog.Attach(log);
        try
        {
            await using var vm = NewVm(db, new FakeChannelProbe());
            await vm.InitializeAsync();
            vm.AssignSlot(vm.Devices[0].Device, 0, 0);
            await PumpUntilAsync(() => vm.Slots[0].Status.StartsWith("Autenticação recusada", StringComparison.Ordinal), 12000, "O tile deveria receber a recusa de login.");
            await Task.Delay(600);
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
            var text = File.ReadAllText(Assert.Single(Directory.GetFiles(logsDirectory, "dvrnext-*.log")));
            Assert.Contains("Dispositivo 'DVR Local' (id 1): estado Error", text);
            Assert.Equal(1, text.Split("estado Error").Length - 1);
            Assert.Contains("Câmera 'DVR Local · Entrada' (posição 1): sem imagem", text);
            Assert.Contains("Autenticação recusada", text);
        }
        finally { AppLog.Attach(previous); await log.DisposeAsync(); }
    }

    private sealed class FakePhotoWriter : IPhotoWriter
    {
        public Exception? Failure { get; set; }
        public List<string> Paths { get; } = [];

        public Task WriteAsync(string path, PhotoFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Paths.Add(path);
            if (Failure is { } error) throw error;
            File.WriteAllBytes(path, frame.Pixels);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Sleep_inhibition_stays_on_while_a_camera_is_only_retrying()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        using var fake = new FakeFfmpegEnvironment("not-found");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        var sleep = new RecordingSleepBackend();
        await using var vm = NewVm(db, new FakeChannelProbe(), sleepBackend: sleep);
        await vm.InitializeAsync();
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].Status.Contains("Nova tentativa em", StringComparison.Ordinal), 15000, "O tile deveria entrar na espera lenta.");
        Assert.False(vm.Slots[0].IsPlaying);
        await WaitLastSleepAsync(sleep, system: true, display: false);
        vm.Slots[0].Stop();
        await WaitLastSleepAsync(sleep, system: false, display: false);
        await WaitForFakeProcessesToExitAsync(fake.Directory);
    }

    [Fact]
    public async Task Sleep_inhibition_is_released_when_every_loop_ends_by_authentication_refusal()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        var sleep = new RecordingSleepBackend();
        await using var vm = NewVm(db, new FakeChannelProbe(), sleepBackend: sleep);
        await vm.InitializeAsync();
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].Status.StartsWith("Autenticação recusada", StringComparison.Ordinal) && !vm.Slots[0].IsStreaming, 15000, "O loop deveria encerrar pela recusa.");
        await WaitLastSleepAsync(sleep, system: false, display: false);
        Assert.Contains(sleep.Snapshot(), call => call.System);
    }

    private static MainWindowViewModel NewVmWithPolicy(string db, IChannelProbe probe, LiveStreamPolicy policy, ISleepInhibitorBackend? sleepBackend = null) =>
        new(new AppOptions(db, false, null, true), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)), channelProbe: probe, livePolicy: policy, sleepBackend: sleepBackend);

    [Fact]
    public async Task Minimized_window_suspends_live_video_and_nothing_restarts_it_until_restored()
    {
        using var inlineUi = new InlineUi();
        var names = new[] { "Entrada", "Garagem", "Pátio", "Recepção" };
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = names.Select((name, index) => new Channel((ushort)index, name)).ToList();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", names);
        var sleep = new RecordingSleepBackend();
        await using var vm = NewVmWithPolicy(db, WorkingProbeForFourChannels(), new LiveStreamPolicy { MinimizedSuspendAfter = TimeSpan.FromMilliseconds(200) }, sleep);
        await vm.InitializeAsync();
        var device = vm.Devices[0].Device;
        vm.AssignSlot(device, 0, 0);
        vm.AssignSlot(device, 1, 1);
        await PumpUntilAsync(() => vm.Slots.Take(2).All(s => s.IsPlaying), 15000, "Os dois tiles deveriam tocar.");
        Assert.True(vm.ShouldDrawLive);

        vm.SetWindowMinimized(true);
        Assert.False(vm.ShouldDrawLive);
        await PumpUntilAsync(() => vm.IsLiveSuspended && vm.Slots.All(s => !s.IsStreaming), 5000, "O prazo minimizado deveria suspender o ao vivo.");
        Assert.All(vm.Slots, s => Assert.False(s.IsStreaming));
        await WaitForFakeProcessesToExitAsync(fake.Directory);
        await WaitLastSleepAsync(sleep, false, false);
        var before = ReadLiveStarts(fake.Directory).Count;

        // Nenhum destes caminhos pode religar vídeo enquanto a janela está suspensa.
        vm.LayoutIndex = 2;
        vm.LayoutIndex = 1;
        vm.GlobalQualityIndex = 1;
        vm.SwapSlots(0, 1);
        vm.AssignSlot(device, 2, 2);
        vm.ReconnectSlot(0);
        vm.SetSlotQuality(1, QualityMode.Hd);
        vm.OnSidebarDeviceClicked(vm.Devices[0]);
        await vm.HandleChannelsDiscoveredAsync(device.Id, dvr.Channels);
        await Task.Delay(600);
        Assert.All(vm.Slots, s => Assert.False(s.IsStreaming));
        Assert.Equal(before, ReadLiveStarts(fake.Directory).Count);

        vm.SetWindowMinimized(false);
        Assert.False(vm.IsLiveSuspended);
        await PumpUntilAsync(() => vm.Slots.Take(3).All(s => s.IsPlaying), 15000, "Restaurar deveria retomar os tiles, inclusive o adicionado na suspensão.");
        Assert.EndsWith("Garagem", vm.Slots[0].Title);
        Assert.EndsWith("Entrada", vm.Slots[1].Title);
        Assert.Equal(QualityMode.Hd, vm.SlotQualityOverride(1));
        await WaitLastSleepAsync(sleep, true, false);
        vm.StopAllSlotsCommand.Execute(null);
        await WaitForFakeProcessesToExitAsync(fake.Directory);
    }

    [Fact]
    public async Task Restoring_before_the_deadline_keeps_the_same_video_processes()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVmWithPolicy(db, new FakeChannelProbe(), new LiveStreamPolicy { MinimizedSuspendAfter = TimeSpan.FromMilliseconds(700) });
        await vm.InitializeAsync();
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].IsPlaying, 15000, "O tile deveria tocar.");
        vm.SetWindowMinimized(true);
        await Task.Delay(150);
        vm.SetWindowMinimized(false);
        await Task.Delay(1000);
        Assert.False(vm.IsLiveSuspended);
        Assert.True(vm.Slots[0].IsPlaying);
        Assert.Single(ReadLiveStarts(fake.Directory));
        vm.StopAllSlotsCommand.Execute(null);
        await WaitForFakeProcessesToExitAsync(fake.Directory);
    }

    [Fact]
    public async Task Restoring_does_not_retry_a_tile_stopped_by_refused_password()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        using var fake = new FakeFfmpegEnvironment("live");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVmWithPolicy(db, new FakeChannelProbe(), new LiveStreamPolicy { MinimizedSuspendAfter = TimeSpan.FromMilliseconds(100) });
        await vm.InitializeAsync();
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => vm.Slots[0].Status.StartsWith("Autenticação recusada", StringComparison.Ordinal) && !vm.Slots[0].IsStreaming, 15000, "O loop deveria encerrar pela recusa.");
        vm.SetWindowMinimized(true);
        await PumpUntilAsync(() => vm.IsLiveSuspended, 5000, "O ao vivo deveria ficar suspenso.");
        vm.SetWindowMinimized(false);
        await Task.Delay(400);
        Assert.False(vm.Slots[0].IsStreaming);
        Assert.StartsWith("Autenticação recusada", vm.Slots[0].Status);
        Assert.Equal("Usuário ou senha recusados\nCorrija em Câmeras", vm.Slots[0].TileMessage);
        Assert.Equal(1, dvr.LoginAttempts);
    }

    [Fact]
    public async Task Live_frames_are_drawn_only_on_the_view_page_with_the_window_open()
    {
        var db = TempDb();
        await using var vm = await LoadedVmAsync(db);
        Assert.True(vm.ShouldDrawLive);
        vm.ShowPlaybackCommand.Execute(null); Assert.False(vm.ShouldDrawLive);
        vm.ShowOptionsCommand.Execute(null); Assert.False(vm.ShouldDrawLive);
        vm.ShowViewCommand.Execute(null); Assert.True(vm.ShouldDrawLive);
        vm.SetWindowMinimized(true); Assert.False(vm.ShouldDrawLive);
        vm.SetWindowMinimized(false); Assert.True(vm.ShouldDrawLive);
    }

    [Fact]
    public async Task Selected_stream_status_uses_the_summary_interval_and_updates_at_once_when_switching_tiles()
    {
        var db = TempDb();
        await using var vm = await LoadedVmAsync(db);
        vm.UpdateLiveSummary(true);
        vm.SelectedStreamTitle = "marca";
        vm.UpdateLiveSummary();
        Assert.Equal("marca", vm.SelectedStreamTitle);
        await Task.Delay(450);
        vm.UpdateLiveSummary();
        Assert.StartsWith("Posição 1", vm.SelectedStreamTitle);
        vm.SelectSlot(2);
        Assert.StartsWith("Posição 3", vm.SelectedStreamTitle);
    }

    [Fact]
    public async Task Tile_never_leaves_a_video_open_after_racing_starts_or_a_start_after_close()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            var ffmpeg = CopyFakeFfmpeg("live"); var directory = Path.GetDirectoryName(ffmpeg)!;
            var binding = new Binding(device.Id, 0, "DVR Local · Entrada");
            var slot = new LiveSlotViewModel(0, new LiveStreamContext(manager, _ => "test-only", () => ffmpeg, () => false));
            await Task.WhenAll(Enumerable.Range(1, 12).Select(i => Task.Run(() => slot.Start(device, binding, QualityMode.Sd, i))));
            await WaitUntilAsync(() => slot.IsPlaying, 10000);
            slot.Dispose();
            slot.Start(device, binding, QualityMode.Sd, 99);
            Assert.False(slot.IsStreaming);
            await Task.Delay(500);
            await WaitForFakeProcessesToExitAsync(directory);
        }
    }

    /// <summary>Abre, falha e fecha 100 vezes; processos e handles precisam voltar ao ponto de partida.</summary>
    [Fact]
    public async Task Hundred_open_fail_close_cycles_leave_no_process_and_no_handle_growth()
    {
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        var (device, manager) = await StartLocalLiveManagerAsync(dvr);
        await using (manager)
        {
            string[] modes = ["live", "not-found", "unsupported", "auth-gate"];
            var executables = modes.Select(CopyFakeFfmpeg).ToArray();
            var directories = executables.Select(e => Path.GetDirectoryName(e)!).ToArray();
            File.WriteAllText(Path.Combine(directories[3], "deny-auth"), "");
            var binding = new Binding(device.Id, 0, "DVR Local · Entrada");

            async Task RunLaneAsync(int lane, int cycles)
            {
                using var slot = new LiveSlotViewModel(lane, new LiveStreamContext(manager, _ => "test-only", () => executables[lane], () => false));
                for (var i = 0; i < cycles; i++)
                {
                    slot.Start(device, binding, QualityMode.Sd, i + 1);
                    await WaitUntilAsync(() => lane switch
                    {
                        0 => slot.IsPlaying,
                        3 => slot.Status.StartsWith("Autenticação recusada", StringComparison.Ordinal),
                        _ => slot.Status.Contains("Nova tentativa em", StringComparison.Ordinal),
                    }, 10000);
                    slot.Stop();
                }
            }

            async Task<int> SettledHandlesAsync()
            {
                foreach (var directory in directories) await WaitForFakeProcessesToExitAsync(directory);
                for (var i = 0; i < 100 && FfmpegProcess.ActiveCount > 0; i++) await Task.Delay(50);
                Assert.True(FfmpegProcess.ActiveCount == 0, "Processos ainda vivos: " + FfmpegProcess.DescribeActive());
                for (var i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); await Task.Delay(50); }
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                return self.HandleCount;
            }

            // Um lote de aquecimento cria os handles fixos (threads, Job Object, sockets) antes da primeira medida.
            await Task.WhenAll(Enumerable.Range(0, 4).Select(lane => RunLaneAsync(lane, 5)));
            var samples = new List<int> { await SettledHandlesAsync() };
            for (var round = 0; round < 4; round++)
            {
                await Task.WhenAll(Enumerable.Range(0, 4).Select(lane => RunLaneAsync(lane, 5)));
                samples.Add(await SettledHandlesAsync());
            }
            Assert.Equal(100, directories.Sum(d => ReadLiveAttempts(d).Count));
            Assert.All(directories, d => Assert.All(ReadLiveAttempts(d), a => Assert.False(IsProcessAlive(a.Pid))));
            // Um vazamento de um handle por ciclo somaria 80 ou mais entre a primeira e a última medida.
            Assert.True(samples[^1] - samples[0] < 40, $"Handles por lote: {string.Join(", ", samples)}");
        }
    }

    [Fact]
    public async Task Pulled_frames_reach_the_bitmap_and_the_photo_in_live_and_playback()
    {
        // Só o desenho do Skia, sem janela: é o que o WriteableBitmap precisa para existir no teste.
        Avalonia.Skia.SkiaPlatform.Initialize();
        using var inlineUi = new InlineUi();
        await using var dvr = new FakeLegacyDvr();
        dvr.Channels = [new Channel(0, "Entrada")];
        dvr.Recordings = [new Recording(0, Stamp.Parse("2026-10-26 13:00:00"), Stamp.Parse("2026-10-26 13:30:00"), "Timing")];
        using var fake = new FakeFfmpegEnvironment("freeze");
        var db = TempDb();
        SeedLocal(db, dvr.Port, "test-only", "Entrada");
        await using var vm = NewVm(db, new FakeChannelProbe());
        await vm.InitializeAsync();
        // O FakeFfmpeg manda sempre o mesmo quadro 64×64, com bytes i % 251; o alfa pode ser normalizado para opaco.
        static void AssertFakeFrame(PhotoFrame? frame)
        {
            Assert.NotNull(frame);
            Assert.Equal((64, 64), (frame.Width, frame.Height));
            for (var i = 0; i < frame.Pixels.Length; i++)
                if (i % 4 != 3 && frame.Pixels[i] != (byte)(i % 251)) Assert.Fail($"Byte {i}: {frame.Pixels[i]}");
        }

        var slot = vm.Slots[0];
        Assert.False(slot.PullFrame());
        vm.AssignSlot(vm.Devices[0].Device, 0, 0);
        await PumpUntilAsync(() => slot.IsPlaying && slot.FrameCount == 0, 15000, "O tile deveria receber quadros.");
        await Task.Delay(300);
        Assert.False(slot.CanSavePhoto);
        Assert.True(slot.PullFrame());
        Assert.False(slot.PullFrame());
        Assert.True(slot.CanSavePhoto);
        AssertFakeFrame(slot.CapturePhoto());
        vm.StopAllSlotsCommand.Execute(null);
        Assert.Null(slot.Bitmap);

        var playback = vm.Playback;
        await playback.OpenRecordingAsync(vm.Devices[0].Device, 0, new DateTime(2026, 10, 26, 13, 15, 0));
        await PumpUntilAsync(() => playback.PullFrame(), 15000, "A Reprodução deveria copiar um quadro.");
        await Task.Delay(300);
        playback.PullFrame();
        Assert.False(playback.PullFrame());
        Assert.True(playback.CanSavePhoto);
        AssertFakeFrame(playback.CapturePhoto()?.Frame);
    }

    private sealed class FakeLegacyDvr : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly ConcurrentBag<Task> _handlers = [];
        public int Port { get; }
        public List<Channel> Channels { get; set; } = [new Channel(0, "Entrada")];
        public List<Recording> Recordings { get; set; } = [];
        private int _loginAttempts;
        public int LoginAttempts => Volatile.Read(ref _loginAttempts);
        public volatile bool RejectLogin;
        /// <summary>Relógio informado pelo DVR; null recusa a pergunta.</summary>
        public Func<DateTime>? Clock { get; init; }

        public FakeLegacyDvr()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0); _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { break; }
                _handlers.Add(Task.Run(() => HandleAsync(client)));
            }
        }

        private static void WriteUInt(byte[] buffer, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream(); var ct = _cts.Token; var head = new byte[32];
                    await stream.ReadExactlyAsync(head, ct);
                    if (head[0] != 0xa0 || head[1] != 1) return;
                    var challengeBody = Encoding.ASCII.GetBytes("Realm:fixture\r\nRandom:1234\r\n");
                    var challenge = new byte[32]; challenge[0] = 0xb0; challenge[1] = 1; WriteUInt(challenge, 4, (uint)challengeBody.Length);
                    await stream.WriteAsync(challenge, ct); await stream.WriteAsync(challengeBody, ct);
                    await stream.ReadExactlyAsync(head, ct);
                    if (head[0] != 0xa0 || head[1] != 5) return;
                    var auth = new byte[(int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4))]; await stream.ReadExactlyAsync(auth, ct);
                    Interlocked.Increment(ref _loginAttempts);
                    if (RejectLogin)
                    {
                        var refusal = new byte[32]; refusal[0] = 0xb0; refusal[8] = 1; refusal[9] = 4;
                        await stream.WriteAsync(refusal, ct);
                        return;
                    }
                    var accepted = new byte[32]; accepted[0] = 0xb0; accepted[8] = 0; accepted[9] = 8; WriteUInt(accepted, 16, 7);
                    await stream.WriteAsync(accepted, ct);
                    var sentRecords = false;
                    while (true)
                    {
                        await stream.ReadExactlyAsync(head, ct);
                        if (head[0] != 0xf6) return;
                        var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
                        var body = new byte[length]; await stream.ReadExactlyAsync(body, ct);
                        var request = (JsonObject)JsonNode.Parse(body)!;
                        var id = request["id"]!.GetValue<long>();
                        var method = (string?)request["method"];
                        var response = new JsonObject { ["id"] = id, ["session"] = 7 };
                        switch (method)
                        {
                            case "configManager.getConfig":
                                response["result"] = true;
                                var table = new JsonArray();
                                foreach (var channel in Channels) table.Add(new JsonObject { ["Name"] = channel.Name });
                                response["params"] = new JsonObject { ["table"] = table };
                                break;
                            case "global.keepAlive": response["result"] = true; break;
                            case "global.getCurrentTime" when Clock is not null:
                                response["result"] = true; response["params"] = new JsonObject { ["time"] = Clock().ToString("yyyy-MM-dd HH:mm:ss") };
                                break;
                            case "mediaFileFind.factory.create": response["result"] = 42; break;
                            case "mediaFileFind.findFile": response["result"] = true; break;
                            case "mediaFileFind.findNextFile":
                                response["result"] = true;
                                if (!sentRecords)
                                {
                                    sentRecords = true;
                                    var infos = new JsonArray();
                                    foreach (var record in Recordings) infos.Add(new JsonObject { ["StartTime"] = record.Start.Value, ["EndTime"] = record.End.Value, ["Flags"] = new JsonArray(record.Kind) });
                                    response["params"] = new JsonObject { ["found"] = Recordings.Count, ["infos"] = infos };
                                }
                                else response["params"] = new JsonObject { ["found"] = 0 };
                                break;
                            case "mediaFileFind.close": case "mediaFileFind.destroy": response["result"] = true; break;
                            default: response["result"] = false; response["error"] = new JsonObject { ["code"] = 123 }; break;
                        }
                        var payload = Encoding.UTF8.GetBytes(response.ToJsonString());
                        var reply = new byte[32]; reply[0] = 0xf6;
                        WriteUInt(reply, 4, (uint)payload.Length); WriteUInt(reply, 8, (uint)id); WriteUInt(reply, 16, (uint)payload.Length); WriteUInt(reply, 24, 7);
                        await stream.WriteAsync(reply, ct); await stream.WriteAsync(payload, ct);
                    }
                }
                catch (Exception) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel(); _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            try { await Task.WhenAll(_handlers).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            _cts.Dispose();
        }
    }
}
