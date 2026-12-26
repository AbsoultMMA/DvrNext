using CommunityToolkit.Mvvm.ComponentModel;

namespace DvrNext.App.ViewModels;

/// <summary>Diálogo que exporta o cadastro para o DvrNext Server.</summary>
public sealed partial class ExportDevicesViewModel(MainWindowViewModel owner) : ObservableObject
{
    public MainWindowViewModel Owner { get; } = owner;
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _repeat = "";
    [ObservableProperty] private string _error = "";

    public void Open() { Clear(); IsOpen = true; }
    public void Close() { IsOpen = false; Clear(); }
    private void Clear() { Password = ""; Repeat = ""; Error = ""; }
}
