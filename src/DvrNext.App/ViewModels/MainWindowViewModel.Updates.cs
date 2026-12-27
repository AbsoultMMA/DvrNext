using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

/// <summary>Versões novas: o que aparece nos Ajustes e o pedido para reiniciar.</summary>
public partial class MainWindowViewModel
{
    private UpdateService? _updates;
    private Action? _quit;
    private string? _announced;

    [ObservableProperty] private int _optionUpdatesIndex;
    partial void OnOptionUpdatesIndexChanged(int value) => RaiseOptions();
    public IReadOnlyList<string> UpdateOptions { get; } = ["Baixar e avisar quando estiver pronta", "Instalar sozinho de madrugada", "Não procurar"];
    private static string UpdateModeName(int index) => index switch { 1 => UpdateModes.Auto, 2 => UpdateModes.Off, _ => UpdateModes.Notify };
    private static int UpdateModeIndex(string? mode) => UpdateModes.Normalize(mode) switch { UpdateModes.Auto => 1, UpdateModes.Off => 2, _ => 0 };

    public string UpdateText => _updates is not { } u ? $"Versão {Version}." : u.Stage switch
    {
        UpdateStage.Checking => "Procurando uma versão nova…",
        UpdateStage.Current => $"Versão {Version}. É a mais nova publicada.",
        UpdateStage.Downloading => $"Baixando a versão {u.Release?.Version}: {u.Percent}%.",
        UpdateStage.Ready when u.Release?.Version == u.RejectedVersion => $"A versão {u.Release?.Version} não abriu neste computador e a anterior voltou. Você pode tentar de novo.",
        UpdateStage.Ready => $"A versão {u.Release?.Version} está pronta. O DvrNext fecha e abre sozinho; a gravação para por alguns segundos.",
        UpdateStage.Available => $"A versão {u.Release?.Version} saiu. Esta instalação não se atualiza sozinha; baixe o pacote na página.",
        UpdateStage.Failed => u.Error,
        _ => $"Versão {Version}.",
    };
    public string UpdateActionText => _updates?.Stage switch { UpdateStage.Ready => "Reiniciar e atualizar", UpdateStage.Available => "Abrir a página", _ => "Procurar agora" };
    public bool CanUpdateAction => _updates is { Stage: not (UpdateStage.Checking or UpdateStage.Downloading) };

    public void AttachUpdates(UpdateService updates, Action quit)
    {
        _updates = updates; _quit = quit;
        updates.Mode = _preferences.Updates;
        updates.Changed += () => UiDispatch.Post(OnUpdateChanged);
        updates.NightInstall += () => UiDispatch.Post(() =>
        {
            // Sem "abrir com as mesmas câmeras", reiniciar deixaria a tela vazia.
            if (!_closed && !Playback.Export.IsBusy && (_preferences.Restore || !Slots.Any(s => s.IsAssigned))) InstallUpdate();
        });
        OnUpdateChanged();
    }

    private void OnUpdateChanged()
    {
        if (_closed) return;
        OnPropertyChanged(nameof(UpdateText)); OnPropertyChanged(nameof(UpdateActionText)); OnPropertyChanged(nameof(CanUpdateAction));
        if (_updates is not { Stage: UpdateStage.Ready, Release: { } release } || _announced == release.Version || release.Version == _updates.RejectedVersion || IsTvMode || Page == "options") return;
        _announced = release.Version;
        ShowPhotoMessage($"A versão {release.Version} está pronta para instalar.", false, "Ver", ShowOptions);
    }

    [RelayCommand]
    private void UpdateAction()
    {
        if (_updates is not { } updates) return;
        if (updates.Stage == UpdateStage.Ready) InstallUpdate();
        else if (updates is { Stage: UpdateStage.Available, Release: { } release })
        {
            try { Process.Start(new ProcessStartInfo(release.Page) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { AppLog.Warn("Não foi possível abrir o navegador.", ex); ShowPhotoMessage("Não foi possível abrir o navegador.", true); }
        }
        else if (CanUpdateAction) _ = updates.CheckAsync();
    }

    private void InstallUpdate()
    {
        if (Playback.Export.IsBusy) { ShowPhotoMessage("Espere o vídeo terminar de salvar para atualizar.", true); return; }
        try
        {
            string[] arguments = [.. Environment.GetCommandLineArgs().Skip(1).Where(a => a != "--tv"), .. IsTvMode ? new[] { "--tv" } : []];
            _updates!.LaunchInstall(arguments);
        }
        catch (Exception ex)
        {
            AppLog.Error("Não foi possível começar a atualização.", ex);
            ShowPhotoMessage("Não foi possível começar a atualização. O DvrNext continua como está.", true);
            return;
        }
        _quit?.Invoke();
    }
}
