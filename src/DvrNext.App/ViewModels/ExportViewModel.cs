using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DvrNext.App.ViewModels;

public sealed partial class ExportViewModel : ObservableObject
{
    private readonly PlaybackViewModel _owner;
    private bool _suppressRefresh;

    public ExportViewModel(PlaybackViewModel owner) => _owner = owner;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _channelName = "";
    [ObservableProperty] private string _from = "00:00:00";
    [ObservableProperty] private string _to = "00:05:00";
    [ObservableProperty] private string _exportPath = "";
    [ObservableProperty] private string _exportFileName = "";
    [ObservableProperty] private int _qualityIndex;
    [ObservableProperty] private bool _isBusy;
    /// <summary>Só o DVR guarda duas qualidades; um arquivo sai como foi gravado.</summary>
    [ObservableProperty] private bool _hasQuality = true;
    [ObservableProperty] private string _message = "";

    public string CloseButtonText => IsBusy ? "Cancelar exportação" : "Fechar";
    public bool CanStartExport => !IsBusy;
    public IReadOnlyList<string> QualityOptions { get; } = ["HD", "SD"];

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CloseButtonText));
        OnPropertyChanged(nameof(CanStartExport));
    }

    partial void OnFromChanged(string value) { if (!_suppressRefresh) _owner.RefreshExportName(this, false); }
    partial void OnToChanged(string value) { if (!_suppressRefresh) _owner.RefreshExportName(this, false); }

    public void SetFields(Action action)
    {
        _suppressRefresh = true;
        try { action(); }
        finally { _suppressRefresh = false; }
    }

    [RelayCommand] private async Task BrowseAsync() => await _owner.BrowseExportAsync(this);
    [RelayCommand] private async Task ExportAsync() => await _owner.StartExportAsync(this);

    [RelayCommand]
    private void CloseOrCancel()
    {
        if (IsBusy) _owner.CancelExport();
        else IsOpen = false;
    }
}
