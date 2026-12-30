using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentAvalonia.Styling;
using System.Runtime.InteropServices;
using System.Text;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.App.Views;
using DvrNext.Core;

namespace DvrNext.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            ProcessCrashLogging.InstallProcessWide();
            CrashLogging.InstallUi();
            AppOptions options;
            try { options = AppOptions.Parse(desktop.Args ?? []); }
            catch (Exception ex)
            {
                desktop.MainWindow = new Window
                {
                    Title = "DvrNext", Width = 620, Height = 220, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24) },
                };
                base.OnFrameworkInitializationCompleted();
                return;
            }
            ApplyTheme(options.Theme);
            string? migrationNotice = null;
            if (options.MigrateDatabase is { } migrationSource)
            {
                try
                {
                    var result = DatabaseMigration.MigrateSimNeoDatabase(migrationSource, options.DatabasePath);
                    var notice = new StringBuilder($"Banco SIMNeo migrado de {migrationSource}: {result.DeviceCount} equipamento(s).");
                    if (result.BackupPath is not null) notice.Append($" Backup do banco anterior: {result.BackupPath}.");
                    foreach (var warning in result.Warnings) notice.Append(' ').Append(warning);
                    migrationNotice = notice.ToString();
                }
                catch (Exception ex)
                {
                    desktop.MainWindow = MessageWindow("Não foi possível migrar o banco: " + ex.Message);
                    base.OnFrameworkInitializationCompleted();
                    return;
                }
            }
            var guard = SingleInstanceGuard.TryAcquire(options.DatabasePath);
            if (guard is null)
            {
                AppLog.Info("O DvrNext já está aberto para este banco de dados; encerrando com código 0.");
                if (options.SmokeTest || options.ScreenshotPath is not null)
                    Dispatcher.UIThread.Post(() => desktop.Shutdown(0));
                else
                    desktop.MainWindow = MessageWindow("O DvrNext já está aberto para este banco de dados. Se a janela não aparece, procure o ícone na bandeja, ao lado do relógio.");
                base.OnFrameworkInitializationCompleted();
                return;
            }
            HealthMonitor? health = null;
            UpdateService? updates = null;
            desktop.Exit += (_, _) => { health?.Dispose(); updates?.Dispose(); guard.Dispose(); };
            var picker = new FilePickerService();
            var viewModel = new MainWindowViewModel(options, picker);
            var window = new MainWindow { DataContext = viewModel };
            if (options.WindowSize is { } size) { window.Width = size.Width; window.Height = size.Height; }
            picker.Attach(window);
            desktop.MainWindow = window;
            var shutDown = false;
            var tray = OperatingSystem.IsWindows() && !options.SmokeTest && options.ScreenshotPath is null ? new TrayService(window, viewModel, () => desktop.Shutdown()) : null;
            AlertWindow? alert = null;
            viewModel.BackgroundAlert += (text, error) =>
            {
                // Uma boa notícia só atualiza o aviso que já está na tela.
                if (alert is null && !error) return;
                if (alert is null)
                {
                    alert = new AlertWindow();
                    alert.Closed += (_, _) => alert = null;
                    alert.OpenRequested += () =>
                    {
                        if (tray is not null) tray.Restore();
                        else { window.WindowState = WindowState.Normal; window.Activate(); }
                        viewModel.ShowRecordingCommand.Execute(null);
                    };
                    alert.Set(text, error);
                    alert.Show();
                }
                else alert.Set(text, error);
            };
            window.Activated += (_, _) => alert?.Close();
            window.Closing += (_, e) =>
            {
                if (shutDown) return;
                // Só o fechamento pelo usuário vai para a bandeja; desligar o Windows e "Encerrar" seguem até o fim.
                if (e.CloseReason == WindowCloseReason.WindowClosing && tray?.TryHide() == true) { e.Cancel = true; return; }
                shutDown = true; alert?.Close(); tray?.Dispose(); health?.Dispose(); viewModel.Shutdown(); guard.Dispose();
            };
            var initialized = false;
            window.Opened += async (_, _) =>
            {
                // Opened volta a ocorrer quando a janela sai da bandeja.
                if (initialized) return;
                initialized = true;
                await viewModel.InitializeAsync();
                _ = viewModel.ChooseSmallVideoDecoderAsync(TimeSpan.FromSeconds(45));
                if (migrationNotice is not null) viewModel.Status = migrationNotice;
                health = new HealthMonitor(TimeSpan.FromHours(1), () => { _ = viewModel.KeepCopyAsync(); return viewModel.BuildHealthLine(); });
                health.Start();
                if (!options.SmokeTest && options.ScreenshotPath is null)
                {
                    updates = new UpdateService(Path.GetDirectoryName(options.DatabasePath)!, AppContext.BaseDirectory, MainWindowViewModel.Version);
                    viewModel.AttachUpdates(updates, () => desktop.Shutdown());
                    updates.Start();
                }
                await RunAutomationAsync(desktop, window, viewModel, options);
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static Window MessageWindow(string message) => new()
    {
        Title = "DvrNext", Width = 620, Height = 220, WindowStartupLocation = WindowStartupLocation.CenterScreen,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24) },
    };

    private static async Task RunAutomationAsync(IClassicDesktopStyleApplicationLifetime desktop, Window window, MainWindowViewModel vm, AppOptions options)
    {
        if (!options.SmokeTest && options.ScreenshotPath is null) return;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!vm.IsInitialized && DateTime.UtcNow < deadline) await Task.Delay(50);
            var scenarioOk = true;
            if (options.Scenario is { } scenario) scenarioOk = await ApplyScenarioAsync(vm, scenario);
            await Task.Delay(900);
            if (options.ScreenshotPath is { } path)
            {
                Window shot = desktop.Windows.OfType<SecondScreenWindow>().FirstOrDefault() ?? desktop.Windows.OfType<AlertWindow>().FirstOrDefault() as Window ?? window;
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var size = new PixelSize(Math.Max(1, (int)Math.Round(shot.Bounds.Width)), Math.Max(1, (int)Math.Round(shot.Bounds.Height)));
                using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
                bitmap.Render(shot);
                bitmap.Save(path, new PngBitmapEncoderOptions());
            }
            desktop.Shutdown(scenarioOk && vm.InitializationError is null ? 0 : 4);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"DvrNext automation: {ex}");
            AppLog.Error("Falha na automação de QA do DvrNext.", ex);
            try { desktop.Shutdown(3); } catch { }
        }
    }

    private Avalonia.Controls.IThemeVariantProvider? _defaultDarkTheme;
    private Avalonia.Controls.IThemeVariantProvider? _sparxieDarkTheme;

    /// <summary>Aplica o tema escolhido, trocando o dicionário Sparxie e a cor de destaque só enquanto ele está ativo.</summary>
    public static void ApplyTheme(string? theme)
    {
        if (Application.Current is not { } app) return;
        var effective = theme is "light" or "dark" or "sparxie" ? theme : "system";
        app.RequestedThemeVariant = effective switch
        {
            "dark" or "sparxie" => ThemeVariant.Dark,
            "light" => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };
        if (app is App instance) instance.UseSparxieTheme(effective == "sparxie");
    }

    private void UseSparxieTheme(bool enabled)
    {
        // Os dicionários do próprio Application têm prioridade sobre os mesclados:
        // por isso a paleta Sparxie substitui o dicionário escuro, e não é mesclada.
        if (_defaultDarkTheme is null && Resources.ThemeDictionaries.TryGetValue(ThemeVariant.Dark, out var current) && !ReferenceEquals(current, _sparxieDarkTheme))
            _defaultDarkTheme = current;
        if (enabled)
        {
            if (_sparxieDarkTheme is null)
            {
                var theme = new Themes.SparxieTheme();
                theme.ThemeDictionaries.TryGetValue(ThemeVariant.Dark, out _sparxieDarkTheme);
            }
            if (_sparxieDarkTheme is { } sparxie) Resources.ThemeDictionaries[ThemeVariant.Dark] = sparxie;
        }
        else if (_defaultDarkTheme is { } original)
        {
            Resources.ThemeDictionaries[ThemeVariant.Dark] = original;
        }
        foreach (var fluent in Styles.OfType<FluentAvaloniaTheme>())
            fluent.CustomAccentColor = Color.Parse(enabled ? "#E81E3A" : "#0E9F4D");
    }

    /// <summary>Cenários de QA usados com --scenario/--screenshot para conferir telas e diálogos sem precisar de um DVR.</summary>
    private static async Task<bool> ApplyScenarioAsync(MainWindowViewModel vm, string scenario)
    {
        switch (scenario)
        {
            case "connect":
            {
                vm.SelectedIndex = 0;
                if (vm.SelectedRow is { } row) vm.OnSidebarDeviceClicked(row);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (watch.Elapsed < TimeSpan.FromSeconds(20))
                {
                    var tiles = vm.Slots.Take(vm.LayoutSize).Where(s => s.IsAssigned).ToList();
                    if (vm.ActiveVideos > 0 && tiles.Count > 0 && tiles.All(s => s.Status.StartsWith("Sem sinal", StringComparison.Ordinal) || s.Status.StartsWith("Vídeo indisponível", StringComparison.Ordinal))) break;
                    await Task.Delay(100);
                }
                var assigned = vm.Slots.Take(vm.LayoutSize).Where(s => s.IsAssigned).ToList();
                return assigned.Count > 0 && assigned.Any(s => s.Status.StartsWith("Sem sinal", StringComparison.Ordinal) || s.Status.StartsWith("Vídeo indisponível", StringComparison.Ordinal));
            }
            case "photo-writer":
            {
                var folder = Path.Combine(Path.GetTempPath(), "dvrnext-qa-photo");
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                var service = new CameraPhotoService(new PngPhotoWriter(), folder);
                var frame = new PhotoFrame(new byte[32 * 18 * 4], 32, 18);
                var path = await service.SaveAsync(frame, "QA", "Foto", new DateTime(2026, 12, 23, 13, 45, 9));
                using var file = File.OpenRead(path);
                var header = new byte[8];
                await file.ReadExactlyAsync(header);
                return header.SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
            }
            case "names-8x8":
            {
                vm.ShowViewCommand.Execute(null);
                vm.ChooseLayoutCommand.Execute(7);
                var channels = vm.Devices.SelectMany(row => row.Device.Config.Channels.Select(channel => (Row: row, Channel: channel))).ToList();
                if (channels.Count == 0) return false;
                var picture = new WriteableBitmap(new PixelSize(320, 180), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                var pixels = new byte[320 * 180 * 4];
                for (var y = 0; y < 180; y++)
                for (var x = 0; x < 320; x++)
                {
                    var i = (y * 320 + x) * 4;
                    pixels[i] = (byte)(72 + x / 4); pixels[i + 1] = (byte)(86 + y / 3); pixels[i + 2] = 112; pixels[i + 3] = 255;
                }
                using (var locked = picture.Lock())
                for (var y = 0; y < 180; y++) Marshal.Copy(pixels, y * 320 * 4, locked.Address + y * locked.RowBytes, 320 * 4);
                for (var i = 0; i < 64; i++)
                {
                    var entry = channels[i % channels.Count];
                    var slot = vm.Slots[i];
                    slot.IsAssigned = true;
                    slot.Title = $"{entry.Row.Name} · {entry.Channel.Name}";
                    slot.Bitmap = picture;
                    slot.IsPlaying = true;
                }
                vm.SelectSlot(0);
                break;
            }
            case "view": break;
            case "alert":
                var sample = new AlertWindow();
                sample.Set("Gravação com problema. Loja Centro · Cam 2: O DVR não enviou vídeo para gravar.", true);
                sample.Show();
                break;
            case "fake-live":
            case "tv-live":
            case "second-screen":
            {
                vm.SelectedIndex = 0;
                if (vm.SelectedRow is { } fakeRow) vm.OnSidebarDeviceClicked(fakeRow);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (watch.Elapsed < TimeSpan.FromSeconds(20))
                {
                    var tiles = vm.Slots.Take(vm.LayoutSize).ToList();
                    if (tiles.Count > 0 && tiles.All(s => s.IsAssigned && s.IsPlaying)) break;
                    await Task.Delay(150);
                }
                var live = vm.Slots.Take(vm.LayoutSize).ToList();
                var ok = live.Count > 0 && live.All(s => s.IsAssigned && s.IsPlaying);
                if (scenario == "tv-live") vm.ToggleTvModeCommand.Execute(null);
                if (scenario == "second-screen")
                {
                    // Num PC de um monitor só, a segunda tela abre como janela comum; a principal fica nas gravações.
                    vm.SetScreenCount(2);
                    if (!vm.IsSecondScreenOpen) vm.ToggleSecondScreenCommand.Execute(null);
                    vm.TileExpanded = true; // ampliar na principal não muda a segunda tela
                    vm.ShowPlaybackCommand.Execute(null);
                    await Task.Delay(2000);
                }
                return ok;
            }
            case "second-monitor": vm.SetScreenCount(2); break;
            case "tv": vm.ToggleTvModeCommand.Execute(null); break;
            case "tv-cycle":
                vm.ToggleTvModeCommand.Execute(null);
                vm.ToggleTvModeCommand.Execute(null);
                break;
            case "views":
                vm.NewViewName = "Entrada"; await vm.SaveCurrentViewCommand.ExecuteAsync(null); vm.NewViewName = "Caixas"; await vm.SaveCurrentViewCommand.ExecuteAsync(null);
                vm.OpenViewsCommand.Execute(null); break;
            case "layout": vm.OpenLayoutChooserCommand.Execute(null); break;
            case "layout-custom":
                vm.ChooseCustomLayoutCommand.Execute(null);
                vm.CustomColumns = 4; vm.CustomRows = 2;
                vm.OpenLayoutChooserCommand.Execute(null);
                break;
            case "view-custom":
                vm.ChooseCustomLayoutCommand.Execute(null);
                vm.CustomColumns = 4; vm.CustomRows = 2;
                break;
            case "panel-hidden": vm.TogglePanelCommand.Execute(null); break;
            case "layout-highlight": vm.ChooseLayoutCommand.Execute(8); break;
            case "playback": vm.ShowPlaybackCommand.Execute(null); break;
            case "playback-computer":
                // Toca de verdade o que este computador gravou hoje da primeira câmera do cadastro.
                vm.ShowPlaybackCommand.Execute(null);
                vm.Playback.SelectedDeviceIndex = 0; vm.Playback.Channels[0].IsChecked = true;
                if (vm.Playback.CanChooseSource) vm.Playback.SourceIndex = 1;
                await vm.Playback.SearchCommand.ExecuteAsync(null);
                for (var wait = 0; wait < 150 && !vm.Playback.IsPlaying; wait++) await Task.Delay(100);
                await Task.Delay(3000);
                if (!vm.Playback.IsPlaying) return false;
                break;
            case "calendar": vm.ShowPlaybackCommand.Execute(null); vm.Playback.OpenCalendarCommand.Execute(null); break;
            case "devices": vm.ShowDevicesCommand.Execute(null); break;
            case "recording": vm.ShowRecordingCommand.Execute(null); break;
            case "options": vm.ShowOptionsCommand.Execute(null); break;
            case "shortcuts": vm.OpenShortcutsCommand.Execute(null); break;
            case "device-dialog":
                vm.ShowDevicesCommand.Execute(null); vm.NewDeviceCommand.Execute(null);
                vm.DeviceDialog.Name = "DVR Portaria"; vm.DeviceDialog.UseIp = true; vm.DeviceDialog.UseSerial = false;
                vm.DeviceDialog.Address = "192.168.15.40"; vm.DeviceDialog.Username = "admin"; vm.DeviceDialog.ChannelCount = "16";
                break;
            case "device-dialog-server":
                vm.ShowDevicesCommand.Execute(null); vm.NewDeviceCommand.Execute(null);
                vm.DeviceDialog.ManufacturerIndex = 2;
                vm.DeviceDialog.Name = "Servidor da loja"; vm.DeviceDialog.Address = "192.168.15.50"; vm.DeviceDialog.Username = "Ana"; break;
            case "edit-dialog":
                vm.ShowDevicesCommand.Execute(null); vm.SelectedIndex = 1; vm.EditSelectedCommand.Execute(null); break;
            case "device-dialog-both":
                vm.ShowDevicesCommand.Execute(null); vm.NewDeviceCommand.Execute(null);
                vm.DeviceDialog.Name = "DVR Filial"; vm.DeviceDialog.UseIp = true; vm.DeviceDialog.UseSerial = true;
                vm.DeviceDialog.Address = "10.0.0.20"; vm.DeviceDialog.Serial = "ABC1234"; break;
            case "import-dialog":
                vm.ShowDevicesCommand.Execute(null);
                vm.ImportDialog.Open(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SIM Next", "dispositivos.zip"));
                break;
            case "delete-dialog":
                vm.ShowDevicesCommand.Execute(null); vm.SelectedIndex = 0; vm.RequestDeleteCommand.Execute(null); break;
            case "export-dialog":
                vm.ShowPlaybackCommand.Execute(null);
                var export = vm.Playback.Export;
                export.SetFields(() =>
                {
                    export.ChannelName = "Entrada"; export.From = "13:39:36"; export.To = "13:44:36";
                    export.ExportPath = @"C:\Vídeos\DVR Recepção-Entrada-2026-10-26-13-39-36-13-44-36.mp4";
                    export.ExportFileName = "DVR Recepção-Entrada-2026-10-26-13-39-36-13-44-36.mp4";
                    export.Message = "HD: principal. SD: extra gravado no DVR. O MP4 preserva a resolução original, sem áudio.";
                    export.IsOpen = true;
                });
                break;
            default: throw new ArgumentException($"Cenário de QA desconhecido: {scenario}");
        }
        await Task.CompletedTask;
        return true;
    }
}
