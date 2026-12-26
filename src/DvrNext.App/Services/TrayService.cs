using Avalonia.Controls;
using Avalonia.Platform;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.App.Services;

/// <summary>
/// Ícone na bandeja: com câmera para gravar, fechar a janela só a esconde. Só no Windows, porque em alguns ambientes
/// Linux a bandeja não aparece e a janela escondida ficaria sem caminho de volta.
/// </summary>
internal sealed class TrayService : IDisposable
{
    private readonly Window _window;
    private readonly MainWindowViewModel _vm;
    private readonly TrayIcon _icon;
    private readonly NativeMenuItem _status = new("DvrNext") { IsEnabled = false };

    public TrayService(Window window, MainWindowViewModel vm, Action exit)
    {
        _window = window; _vm = vm;
        var open = new NativeMenuItem("Abrir DvrNext");
        open.Click += (_, _) => Restore();
        var quit = new NativeMenuItem("Encerrar e parar de gravar");
        quit.Click += (_, _) => exit();
        using var image = AssetLoader.Open(new Uri("avares://DvrNext/Assets/icon.ico"));
        _icon = new TrayIcon { Icon = new WindowIcon(image), Menu = new NativeMenu { Items = { _status, open, new NativeMenuItemSeparator(), quit } } };
        _icon.Clicked += (_, _) => Restore();
        _vm.LocalRecording.PropertyChanged += OnRecordingChanged;
        Refresh();
    }

    /// <summary>Esconde a janela e devolve true, ou devolve false se o fechamento deve seguir normalmente.</summary>
    public bool TryHide()
    {
        if (!_vm.LocalRecording.ShouldKeepInTray) return false;
        _icon.IsVisible = true;
        _window.Hide();
        _vm.SetInTray(true);
        _vm.SetWindowMinimized(true);
        AppLog.Info("Janela fechada; a gravação continua na bandeja.");
        return true;
    }

    public void Restore()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _vm.SetWindowMinimized(false);
        _vm.SetInTray(false);
    }

    private void OnRecordingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RecordingViewModel.Summary) or nameof(RecordingViewModel.HasProblem) or nameof(RecordingViewModel.ShouldKeepInTray)) Refresh();
    }

    private void Refresh()
    {
        var text = _vm.LocalRecording.HasProblem ? _vm.LocalRecording.Summary + " (com problema)" : _vm.LocalRecording.Summary;
        _status.Header = text;
        _icon.ToolTipText = "DvrNext · " + text;
        // Com a janela escondida o ícone fica sempre visível: é o único caminho de volta.
        _icon.IsVisible = !_window.IsVisible || _vm.LocalRecording.ShouldKeepInTray;
    }

    public void Dispose()
    {
        _vm.LocalRecording.PropertyChanged -= OnRecordingChanged;
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
