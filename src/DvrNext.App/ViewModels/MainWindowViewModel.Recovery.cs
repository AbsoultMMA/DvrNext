using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

/// <summary>Cópias do cadastro e o que fazer quando ele não abre.</summary>
public partial class MainWindowViewModel
{
    private DatabaseCopy? _latestCopy;
    private bool _registryDamaged, _startingEmpty;

    [ObservableProperty] private bool _isRecoveryOpen;
    /// <summary>A lista está vazia, mas há uma cópia com equipamentos.</summary>
    [ObservableProperty] private bool _canRestoreCopy;

    public bool HasRecoveryCopy => _latestCopy is not null;
    public bool CanStartEmpty => _registryDamaged;
    public string RecoveryTitle => _registryDamaged ? "O cadastro não abriu" : "Restaurar o cadastro";
    public string RecoveryText => _registryDamaged
        ? "O arquivo com seus DVRs e câmeras está com defeito. Isso costuma acontecer depois de uma queda de energia. As gravações não foram afetadas."
        : "Não há nenhum equipamento cadastrado, mas existe uma cópia guardada.";
    public string RecoveryCopyText => _latestCopy is { } copy
        ? $"Cópia mais nova: {copy.Taken:dd/MM/yyyy} às {copy.Taken:HH:mm}, com {DeviceCount(copy.Devices)}."
        : "Não há cópia guardada. Você pode começar do zero; o arquivo com defeito fica na mesma pasta, com outro nome.";
    public string EmptyListText => InitializationError is null ? "Nada cadastrado ainda. Clique em Adicionar, no alto da tela." : "O cadastro não abriu. Seus equipamentos não aparecem aqui.";

    /// <summary>Guarda a cópia do dia em segundo plano. Uma falha aqui não atrapalha o uso.</summary>
    public Task KeepCopyAsync(bool changed = false) => Task.Run(() =>
    {
        try { DatabaseBackup.Save(_options.DatabasePath, DateTime.Now, refresh: changed); }
        catch (Exception ex) { AppLog.Warn("Não foi possível guardar a cópia do cadastro.", ex); }
    });

    private async Task FindCopiesAsync(bool offer)
    {
        try { _latestCopy = await Task.Run(() => DatabaseBackup.List(_options.DatabasePath).FirstOrDefault(c => c.Devices > 0)); }
        catch (Exception ex) { _latestCopy = null; AppLog.Warn("Não foi possível procurar cópias do cadastro.", ex); }
        CanRestoreCopy = _latestCopy is not null || _registryDamaged;
        foreach (var name in new[] { nameof(HasRecoveryCopy), nameof(CanStartEmpty), nameof(RecoveryTitle), nameof(RecoveryText), nameof(RecoveryCopyText) }) OnPropertyChanged(name);
        if (offer && CanRestoreCopy && !_startingEmpty) IsRecoveryOpen = true;
    }

    [RelayCommand] private async Task OpenRecoveryAsync() { if (!HasModalDialog && _allDevices.Count == 0) await FindCopiesAsync(offer: true); }
    [RelayCommand] private void CloseRecovery() => IsRecoveryOpen = false;

    [RelayCommand]
    private Task RestoreCopyAsync() => _latestCopy is { } copy
        ? ReloadAsync(() => DatabaseBackup.Restore(_options.DatabasePath, copy, DateTime.Now), $"Cadastro restaurado: {DeviceCount(copy.Devices)}.")
        : Task.CompletedTask;

    [RelayCommand]
    private async Task StartEmptyAsync()
    {
        // A cópia continua disponível na página Câmeras, mas não é oferecida de novo logo em seguida.
        _startingEmpty = true;
        try { await ReloadAsync(() => DatabaseBackup.SetAside(_options.DatabasePath, DateTime.Now), ""); }
        finally { _startingEmpty = false; }
    }

    /// <summary>Só é usado com a lista vazia, então não há câmera nem gravação aberta para encerrar.</summary>
    private async Task ReloadAsync(Action prepare, string done)
    {
        if (Busy || _allDevices.Count > 0) return;
        IsRecoveryOpen = false; Busy = true;
        try { await Task.Run(prepare); }
        catch (Exception ex)
        {
            Busy = false;
            Status = $"Não foi possível restaurar o cadastro: {ex.Message}";
            ShowPhotoMessage(Status, true);
            AppLog.Error("Não foi possível restaurar o cadastro.", ex);
            return;
        }
        IsInitialized = false;
        await InitializeAsync();
        if (InitializationError is null && done.Length > 0) { Status = done; ShowPhotoMessage(done, false); }
    }

    // ---------- Aviso com a janela escondida ----------

    /// <summary>Algo que a pessoa precisa saber com a janela minimizada ou na bandeja: texto e se é um problema.</summary>
    public event Action<string, bool>? BackgroundAlert;

    private void NotifyRecording(string message, bool error)
    {
        ShowPhotoMessage(message, error);
        if (_windowMinimized) BackgroundAlert?.Invoke(message, error);
    }
}
