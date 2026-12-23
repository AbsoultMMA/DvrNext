using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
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
            RequestedThemeVariant = options.Theme switch
            {
                "dark" => ThemeVariant.Dark,
                "light" => ThemeVariant.Light,
                _ => ThemeVariant.Default,
            };
            string? migrationNotice = null;
            if (options.MigrateDatabase is { } migrationSource)
            {
                try
                {
                    var result = DatabaseMigration.MigrateSimNeoDatabase(migrationSource, options.DatabasePath);
                    var notice = new StringBuilder($"Banco SIMNeo migrado de {migrationSource}: {result.DeviceCount} dispositivo(s).");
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
                desktop.MainWindow = MessageWindow("O DvrNext já está aberto para este banco de dados.");
                base.OnFrameworkInitializationCompleted();
                return;
            }
            desktop.Exit += (_, _) => guard.Dispose();
            var picker = new FilePickerService();
            var viewModel = new MainWindowViewModel(options, picker);
            var window = new MainWindow { DataContext = viewModel };
            if (options.WindowSize is { } size) { window.Width = size.Width; window.Height = size.Height; }
            picker.Attach(window);
            desktop.MainWindow = window;
            var shutDown = false;
            window.Closing += (_, _) => { if (shutDown) return; shutDown = true; viewModel.Shutdown(); guard.Dispose(); };
            window.Opened += async (_, _) =>
            {
                await viewModel.InitializeAsync();
                if (migrationNotice is not null) viewModel.Status = migrationNotice;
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
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var size = new PixelSize(Math.Max(1, (int)Math.Round(window.Bounds.Width)), Math.Max(1, (int)Math.Round(window.Bounds.Height)));
                using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
                bitmap.Render(window);
                bitmap.Save(path, new PngBitmapEncoderOptions());
            }
            desktop.Shutdown(scenarioOk && vm.InitializationError is null ? 0 : 4);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"DvrNext automation: {ex}");
            try { desktop.Shutdown(3); } catch { }
        }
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
            case "view": break;
            case "fake-live":
            case "tv-live":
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
                return ok;
            }
            case "tv": vm.ToggleTvModeCommand.Execute(null); break;
            case "tv-cycle":
                vm.ToggleTvModeCommand.Execute(null);
                vm.ToggleTvModeCommand.Execute(null);
                break;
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
            case "calendar": vm.ShowPlaybackCommand.Execute(null); vm.Playback.OpenCalendarCommand.Execute(null); break;
            case "devices": vm.ShowDevicesCommand.Execute(null); break;
            case "options": vm.ShowOptionsCommand.Execute(null); break;
            case "device-dialog":
                vm.ShowDevicesCommand.Execute(null); vm.NewDeviceCommand.Execute(null);
                vm.DeviceDialog.Name = "DVR Portaria"; vm.DeviceDialog.UseIp = true; vm.DeviceDialog.UseSerial = false;
                vm.DeviceDialog.Address = "192.168.15.40"; vm.DeviceDialog.Username = "admin"; vm.DeviceDialog.ChannelCount = "16";
                break;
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
