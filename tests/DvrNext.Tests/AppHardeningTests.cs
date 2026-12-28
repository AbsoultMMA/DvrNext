using DvrNext.App;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.Tests;

public sealed class AppHardeningTests
{
    private sealed class NullPicker : IFilePickerService
    {
        public Task<string?> PickZipAsync() => Task.FromResult<string?>(null);
        public Task<string?> PickSaveMp4Async(string suggestedName, string? currentPath) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string? currentPath) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveDevicesAsync(string suggestedName) => Task.FromResult<string?>(null);
        public void OpenFolder(string path) { }
    }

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

    private static string TempDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dvrnext-app-hardening-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "dvrnext.db");
    }

    private static MainWindowViewModel NewVm(string db) =>
        new(new AppOptions(db, false, null, true), new NullPicker(), new StartupService(home: Path.GetDirectoryName(db), configHome: Path.GetDirectoryName(db)));

    private static void Seed(string db, params (string Name, string Address, string Password, string[] Channels)[] devices)
    {
        using var store = DvrNextStore.Open(db);
        var drafts = devices.Select(d =>
        {
            var draft = new DeviceDraft { Name = d.Name, Address = d.Address, Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua };
            for (var i = 0; i < d.Channels.Length; i++) draft.Channels.Add(new Channel((ushort)i, d.Channels[i]));
            return NewDevice.Create(draft, d.Password);
        }).ToList();
        store.InsertBatch(drafts);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.True(condition(), "Condição não satisfeita no prazo.");
    }

    [Fact]
    public void Calendar_today_picks_real_date_instead_of_displayed_month()
    {
        DateOnly? picked = null;
        var calendar = new CalendarViewModel(date => picked = date);
        calendar.Open(new DateOnly(2024, 2, 15));
        calendar.TodayCommand.Execute(null);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Today), picked);
        Assert.False(calendar.IsOpen);
    }

    [Fact]
    public async Task Recording_page_tracks_unsaved_changes_and_offers_save_on_leave()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Caixa"]));
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        var recording = vm.LocalRecording;
        var initialRetention = recording.RetentionDays;
        Assert.False(recording.HasUnsavedChanges);
        Assert.Equal("", recording.Notice);

        recording.RetentionDays = "321";
        Assert.True(recording.HasUnsavedChanges);
        Assert.Equal("Há mudanças que ainda não foram salvas.", recording.Notice);

        recording.Rows[0].ModeIndex = (int)RecordingMode.Continuous;
        Assert.True(recording.HasUnsavedChanges);
        recording.Rows[0].ModeIndex = (int)RecordingMode.Off;
        recording.RetentionDays = initialRetention;
        Assert.False(recording.HasUnsavedChanges);
        Assert.Equal("", recording.Notice);

        // Valor inválido continua mostrando o erro de validação no aviso.
        recording.Rows[0].ModeIndex = (int)RecordingMode.Schedule;
        recording.Rows[0].Start = "25:00";
        await recording.SaveCommand.ExecuteAsync(null);
        Assert.Contains("18:00", recording.Message);
        Assert.Contains("18:00", recording.Notice);
        recording.Rows[0].Start = "18:00";
        recording.Rows[0].ModeIndex = (int)RecordingMode.Off;

        vm.ShowRecordingCommand.Execute(null);
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "gravacoes");
        recording.Folder = folder;
        recording.RetentionDays = "321";
        Assert.True(recording.HasUnsavedChanges);
        vm.ShowViewCommand.Execute(null);
        Assert.True(vm.IsPhotoMessageVisible);
        Assert.Equal("Salvar agora", vm.ToastActionText);
        Assert.Contains("não foram salvas", vm.PhotoMessage);

        await vm.RunToastActionCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !recording.HasUnsavedChanges && vm.ToastActionText == "" && vm.PhotoMessage.Contains("Salvo"));
        Assert.Contains("Salvo", vm.PhotoMessage);
        Assert.False(vm.IsPhotoMessageError);
        using var store = DvrNextStore.Open(db);
        var saved = RecordingSettings.Parse(store.GetSetting(RecordingSettings.StoreKey));
        Assert.Equal(321, saved.RetentionDays);
        Assert.Equal(folder, saved.Folder);
    }

    [Fact]
    public async Task Device_form_stays_open_with_fields_and_password_when_saving_fails()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        vm.NewDeviceCommand.Execute(null);
        var form = vm.DeviceDialog;
        form.Name = "Duplicado";
        form.ManufacturerIndex = 0;
        form.UseIp = true;
        form.UseSerial = false;
        form.Address = "192.0.2.10";
        form.Port = "37777";
        form.Username = "admin";
        form.Password = "segredo";
        form.ChannelCount = "1";
        await form.SaveCommand.ExecuteAsync(null);

        Assert.True(form.IsOpen);
        Assert.Equal("Duplicado", form.Name);
        Assert.Equal("192.0.2.10", form.Address);
        Assert.Equal("segredo", form.Password);
        Assert.Contains("Já existe", vm.Status);
        Assert.Single(vm.Devices);
        Assert.False(vm.Busy);
    }

    [Fact]
    public async Task Options_save_persists_preferences_and_keeps_callers_compatible()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        vm.OptionThemeIndex = 2;
        vm.OptionPreventSleep = false;
        vm.OptionLiteModeIndex = 1;
        vm.OptionShowCameraName = false;
        Assert.True(vm.HasUnsavedOptions);

        await vm.SaveOptionsCommand.ExecuteAsync(null);

        Assert.Equal("Ajustes salvos. As câmeras abertas serão lembradas ao fechar.", vm.OptionsMessage);
        Assert.False(vm.HasUnsavedOptions);
        Assert.Equal("dark", vm.EffectiveTheme);
        using var store = DvrNextStore.Open(db);
        var saved = Preferences.Parse(store.GetSetting("preferences"));
        Assert.Equal("dark", saved.Theme);
        Assert.False(saved.PreventSleep);
        Assert.Equal("on", saved.LiteMode);
        Assert.False(saved.View.ShowCameraName);
    }

    [Fact]
    public async Task Options_save_reports_failure_without_persisting_when_startup_cannot_be_written()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ui = new InlineUi();
        var db = TempDb();
        var blocked = Path.Combine(Path.GetDirectoryName(db)!, "config-bloqueado");
        File.WriteAllText(blocked, "x");
        await using var vm = new MainWindowViewModel(
            new AppOptions(db, false, null, true),
            new NullPicker(),
            new StartupService(home: Path.GetDirectoryName(db), configHome: blocked));
        await vm.InitializeAsync();
        vm.OptionStartup = true;
        vm.OptionPreventSleep = false;

        await vm.SaveOptionsCommand.ExecuteAsync(null);

        Assert.Contains("Não foi possível salvar as opções", vm.OptionsMessage);
        Assert.True(vm.HasUnsavedOptions);
        using var store = DvrNextStore.Open(db);
        Assert.True(Preferences.Parse(store.GetSetting("preferences")).PreventSleep);
    }

    [Fact]
    public async Task Device_test_reads_stored_password_off_ui_and_keeps_typed_password()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        var port = FreePort();
        using (var store = DvrNextStore.Open(db))
        {
            var draft = new DeviceDraft { Name = "DVR Teste", Address = "127.0.0.1", Port = port, Username = "admin", Manufacturer = Manufacturer.Dahua };
            draft.Channels.Add(new Channel(0, "Entrada"));
            store.InsertBatch([NewDevice.Create(draft, "senha-guardada")]);
        }
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        vm.SelectedIndex = 0;
        vm.EditSelectedCommand.Execute(null);
        var form = vm.DeviceDialog;
        Assert.True(form.IsOpen);
        Assert.Equal("", form.Password);

        await form.TestCommand.ExecuteAsync(null);
        Assert.True(form.IsOpen);
        Assert.False(form.TestingDevice);
        Assert.Equal("", form.Password);
        Assert.DoesNotContain("Não foi possível ler a senha", form.ProbeMessage);
        Assert.NotEqual("", form.ProbeMessage);

        form.Password = "senha-digitada";
        await form.TestCommand.ExecuteAsync(null);
        Assert.True(form.IsOpen);
        Assert.False(form.TestingDevice);
        Assert.Equal("senha-digitada", form.Password);
    }

    [Fact]
    public async Task Deleting_device_persists_recording_settings_before_command_completes()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
        using (var store = DvrNextStore.Open(db))
            Assert.Single(RecordingSettings.Parse(store.GetSetting(RecordingSettings.StoreKey)).Cameras);

        vm.SelectedIndex = 0;
        await vm.ConfirmDeleteCommand.ExecuteAsync(null);

        using (var store = DvrNextStore.Open(db))
            Assert.Empty(RecordingSettings.Parse(store.GetSetting(RecordingSettings.StoreKey)).Cameras);
        Assert.Empty(vm.Devices);
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
