using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ICSharpCode.SharpZipLib.Zip;
using DvrNext.App;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.Tests;

public class AppFlowTests
{
    private sealed class NullPicker : IFilePickerService
    {
        public Task<string?> PickZipAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickSaveMp4Async(string suggestedName, string? currentPath) => Task.FromResult<string?>(null);
    }

    private static string TempDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "simneo-app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "dvrnext.db");
    }

    private static MainWindowViewModel NewVm(string db, bool skipRestore = true) =>
        new(new AppOptions(db, false, null, skipRestore), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)));

    private static MainWindowViewModel NewVm(string db, IChannelProbe probe, bool skipRestore = true) =>
        new(new AppOptions(db, false, null, skipRestore), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)), probe);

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

    [Fact]
    public async Task Initialize_loads_devices_populates_sidebar_and_playback_and_filters_by_search()
    {
        var db = TempDb();
        Seed(db, ("Loja Centro", "192.0.2.20", "pw", ["Balcão", "Caixa"]), ("DVR Recepção", "192.0.2.10", "pw", ["Entrada", "Garagem", "Pátio"]));
        await using var vm = await LoadedVmAsync(db);
        Assert.Equal(2, vm.Devices.Count);
        Assert.Equal("DVR Recepção", vm.Devices[0].Name);
        Assert.Equal("Loja Centro", vm.Devices[1].Name);
        Assert.Equal("2 dispositivos · 5 canais", vm.Total);
        Assert.Equal(0, vm.SelectedIndex);
        Assert.Equal("DVR Recepção", vm.SelectedName);
        Assert.Equal("Intelbras / Dahua", vm.SelectedManufacturer);
        Assert.True(vm.Devices[0].IsExpanded);
        Assert.Equal(3, vm.Devices[0].Channels.Count);
        Assert.Equal("01   Entrada", vm.Devices[0].Channels[0].Text);
        Assert.False(vm.Busy);
        Assert.Equal("Cadastro local pronto.", vm.Status);
        Assert.Equal(["DVR Recepção", "Loja Centro"], vm.Playback.DeviceNames);
        Assert.Equal(3, vm.Playback.Channels.Count);
        Assert.Equal("Entrada", vm.Playback.Channels[0].Name);
        Assert.Equal(4, vm.LayoutSize);
        Assert.Equal("v0.32.0", vm.AppVersion);
        Assert.Equal(64, vm.Slots.Count);
        Assert.True(vm.Slots[0].IsVisible); Assert.True(vm.Slots[3].IsVisible); Assert.False(vm.Slots[4].IsVisible);
        vm.Search = "loja";
        Assert.Single(vm.Devices); Assert.Equal("Loja Centro", vm.SelectedName); Assert.Equal("2 dispositivos · 5 canais", vm.Total);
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
        Assert.True(form.IsOpen); Assert.Equal("Novo dispositivo", form.Title);
        Assert.False(form.ShowIpField); Assert.True(form.ShowSerialField); Assert.Equal("Canal 01", "Canal 01");
        form.Name = "DVR Teste"; form.UseIp = true; form.UseSerial = false; form.Address = "192.0.2.50"; form.Username = "admin"; form.Password = "segredo"; form.ChannelCount = "3";
        Assert.True(form.ShowIpField); Assert.False(form.ShowSerialField);
        await form.SaveCommand.ExecuteAsync(null);
        Assert.False(form.IsOpen);
        Assert.Single(vm.Devices);
        Assert.Equal("DVR Teste", vm.SelectedName);
        Assert.Equal("192.0.2.50:37777", vm.SelectedRow!.Endpoint);
        Assert.Equal(3, vm.SelectedRow.Channels.Count);
        Assert.Equal(["Canal 01", "Canal 02", "Canal 03"], vm.SelectedRow.Device.Config.Channels.Select(c => c.Name));
        Assert.Equal("1 dispositivo(s) salvo(s).", vm.Status);
        using (var store = DvrNextStore.Open(db)) { var d = store.List().Single(); Assert.Equal("segredo", store.Password(d.Id)); Assert.Equal(3, d.Config.Channels.Count); }

        vm.SelectedIndex = 0;
        vm.EditSelectedCommand.Execute(null);
        Assert.True(form.IsOpen); Assert.True(form.IsEditing); Assert.Equal("Editar dispositivo", form.Title);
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
        Assert.True(form.IsOpen); Assert.Equal("Confira a porta (1–65535) e o número de canais (1–1024).", vm.Status);
        form.Port = "37777"; form.ChannelCount = "0";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Confira a porta (1–65535) e o número de canais (1–1024).", vm.Status);
        form.ChannelCount = "2"; form.UseIp = false; form.UseSerial = true; form.Serial = "serial-abc"; form.Name = "Somente Serial"; form.Password = "pw";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.False(form.IsOpen);
        var serial = vm.Devices.Single(d => d.Name == "Somente Serial");
        Assert.Equal(ConnectionMode.P2p, serial.Device.Config.Connection); Assert.Equal("SERIAL-ABC", serial.Device.Config.Address); Assert.Null(serial.Device.Config.Serial);
        Assert.Equal(2, vm.Devices.Count);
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
        Assert.Equal("1 dispositivo(s) salvo(s).", vm.Status);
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
            vm.SelectSlot(4); vm.ToggleExpandCommand.Execute(null);
            Assert.True(vm.TileExpanded); Assert.Equal("Mosaico", vm.ExpandButtonText);
            Assert.True(vm.Slots[4].IsVisible); Assert.False(vm.Slots[0].IsVisible); Assert.False(vm.Slots[5].IsVisible); Assert.True(vm.Slots[4].IsSelected);
            vm.SelectSlot(2);
            Assert.True(vm.Slots[2].IsVisible); Assert.False(vm.Slots[4].IsVisible);
            vm.ChooseLayoutCommand.Execute(0);
            Assert.Equal(1, vm.LayoutSize); Assert.Equal(0, vm.SelectedSlot); Assert.False(vm.TileExpanded);
            vm.ChooseLayoutCommand.Execute(13);
            Assert.Equal(4, vm.LayoutSize); Assert.Equal(13, vm.LayoutIndex);
            vm.ChooseLayoutCommand.Execute(8); vm.SelectSlot(2); vm.ToggleExpandCommand.Execute(null);
            vm.GlobalQualityIndex = 1;
            vm.OptionRestore = false; vm.OptionGpu = false;
            vm.PanelWidth = 360;
            if (!OperatingSystem.IsWindows()) vm.OptionStartup = vm.StartupSupported;
            vm.SaveOptionsCommand.Execute(null);
            Assert.Equal("Opções salvas. A visualização atual será lembrada ao fechar.", vm.OptionsMessage);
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
            Assert.Equal(["SD", "HD", "HD+", "Auto"], vm.QualityOptions);
            vm.UpdateLiveSummary(true);
            Assert.Equal("Nenhum canal ao vivo", vm.LiveSummary);
            vm.GlobalQualityIndex = 2; // HD+
            vm.SaveOptionsCommand.Execute(null);
            using (var store = DvrNextStore.Open(db))
            {
                var saved = Preferences.Parse(store.GetSetting("preferences"));
                Assert.Equal(QualityMode.HdFull, saved.View.ResolvedQuality);
                Assert.Equal(3, saved.View.Quality);
            }
            vm.GlobalQualityIndex = 3; // Auto
            vm.PanelWidth = 999;
            vm.SaveOptionsCommand.Execute(null);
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
            Assert.True(vm.IsPanelVisible); Assert.Equal("◧", vm.PanelToggleGlyph);
            Assert.Equal(224, vm.PanelWidth);
            vm.TogglePanelCommand.Execute(null);
            Assert.False(vm.IsPanelVisible); Assert.Equal("◨", vm.PanelToggleGlyph);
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
            vm.SaveOptionsCommand.Execute(null);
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
            vm.SaveOptionsCommand.Execute(null);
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
    public async Task Swap_slots_exchanges_assigned_cameras_and_ignores_empty_or_invalid_positions()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Garagem", "Pátio"]));
        await using var vm = await LoadedVmAsync(db);
        var device = vm.Devices[0].Device;
        Assert.Equal("Livre", vm.SelectedStreamState);
        Assert.Equal("Posição 1 · sem canal", vm.SelectedStreamTitle);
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

        vm.SwapSlots(0, 0); vm.SwapSlots(-1, 1); vm.SwapSlots(0, 64); vm.SwapSlots(3, 4);
        Assert.Equal("Cadastro local pronto.", vm.Status);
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
    public async Task Tv_mode_command_forces_view_clears_expanded_state_and_cli_flag_starts_enabled()
    {
        var db = TempDb();
        await using (var vm = await LoadedVmAsync(db))
        {
            vm.ShowPlaybackCommand.Execute(null);
            vm.SelectSlot(2);
            vm.ToggleExpandCommand.Execute(null);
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
        Assert.Equal("4 de 6 canais funcionando · 2 sem vídeo.", vm.ChannelScanSummary);
        Assert.Equal(6, probe.Probed.Distinct().Count());

        await vm.ScanChannelsCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.ActiveVideos);
        Assert.Equal(["DVR A · Entrada", "DVR A · Garagem", "DVR A · Recepção", "DVR A · Depósito"],
            Enumerable.Range(0, 4).Select(i => vm.Slots[i].Title));
        Assert.False(vm.Slots[4].IsAssigned);
        Assert.Equal("DVR A: 4 de 6 canais funcionando.", vm.Status);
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
        Assert.Equal("Parar verificação", vm.ChannelScanButtonText);
        await vm.ScanChannelsCommand.ExecuteAsync(null);
        gate.TrySetResult();
        await discover.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsSelectedDeviceScanning);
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

    private sealed class FakeLegacyDvr : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly ConcurrentBag<Task> _handlers = [];
        public int Port { get; }
        public List<Channel> Channels { get; set; } = [new Channel(0, "Entrada")];
        public List<Recording> Recordings { get; set; } = [];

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
