using CommunityToolkit.Mvvm.ComponentModel;

namespace DvrNext.App.ViewModels;

public sealed partial class ImportDialogViewModel : ObservableObject
{
    public ImportDialogViewModel(MainWindowViewModel owner) => Owner = owner;
    public MainWindowViewModel Owner { get; }
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _path = "";
    [ObservableProperty] private string _password = "";

    public void Open(string path) { Path = path; Password = ""; IsOpen = true; }
    public void Close() { IsOpen = false; Password = ""; }
}
