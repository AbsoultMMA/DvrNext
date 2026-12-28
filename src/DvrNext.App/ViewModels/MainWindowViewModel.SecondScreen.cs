using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

/// <summary>
/// Segundo monitor: mostra as mesmas câmeras em tela cheia, sem abrir outro vídeo nem outra conexão, enquanto a janela
/// principal fica livre para gravações e ajustes.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const string SecondScreenKey = "second_screen";
    private bool _secondScreenWanted;
    private bool _inTray;
    private bool _screensKnown;
    private Task _secondScreenWrite = Task.CompletedTask;

    /// <summary>Há outro monitor ligado além do que mostra a janela principal.</summary>
    [ObservableProperty] private bool _hasSecondScreen;
    /// <summary>As câmeras estão no segundo monitor. Some com o monitor e volta com ele, se a pessoa não tiver fechado.</summary>
    [ObservableProperty] private bool _isSecondScreenOpen;

    /// <summary>As câmeras aparecem em algum lugar: na janela principal ou no segundo monitor.</summary>
    public bool IsLiveShown => ShouldDrawLive || IsSecondScreenOpen;

    partial void OnIsSecondScreenOpenChanged(bool value)
    {
        if (!value) _secondArea = default;
        UpdateLiveTargets();
        UpdateLiveNeed();
        UpdateSleepInhibition();
        AppLog.Info(value ? "Câmeras abertas no segundo monitor." : "Segundo monitor fechado.");
    }

    /// <summary>Chamado pela janela ao abrir e sempre que um monitor é ligado, desligado ou reposicionado.</summary>
    public void SetScreenCount(int count)
    {
        var plugged = _screensKnown && count > 1 && !HasSecondScreen;
        _screensKnown = true;
        HasSecondScreen = count > 1;
        ApplySecondScreen();
        if (plugged && !IsSecondScreenOpen) ShowPhotoMessage("Segundo monitor encontrado. Use o botão “Segunda tela” para mostrar as câmeras nele.", false);
    }

    /// <summary>Na bandeja, a pessoa fechou o app: as câmeras saem também do segundo monitor e voltam com a janela.</summary>
    public void SetInTray(bool inTray) { _inTray = inTray; ApplySecondScreen(); }

    [RelayCommand]
    private void ToggleSecondScreen()
    {
        if (IsSecondScreenOpen) { CloseSecondScreen(); return; }
        if (HasSecondScreen) SetSecondScreenWanted(true);
    }

    public void CloseSecondScreen() => SetSecondScreenWanted(false);

    private void SetSecondScreenWanted(bool wanted)
    {
        _secondScreenWanted = wanted;
        ApplySecondScreen();
        var previous = _secondScreenWrite;
        _secondScreenWrite = PersistSecondScreenAsync(previous, wanted);
    }

    private async Task PersistSecondScreenAsync(Task previous, bool wanted)
    {
        try { await previous.ConfigureAwait(false); } catch { }
        try
        {
            await Task.Run(() =>
            {
                using var store = DvrNextStore.Open(_options.DatabasePath);
                store.SetSetting(SecondScreenKey, wanted ? "1" : "0");
            }).ConfigureAwait(false);
        }
        catch (Exception ex) { AppLog.Warn("Não foi possível lembrar o segundo monitor.", ex); }
    }

    private void ApplySecondScreen() => IsSecondScreenOpen = _secondScreenWanted && HasSecondScreen && !_inTray;
}
