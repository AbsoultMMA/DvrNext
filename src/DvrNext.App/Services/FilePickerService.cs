using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace DvrNext.App.Services;

public interface IFilePickerService
{
    Task<string?> PickZipAsync();
    Task<string?> PickSaveMp4Async(string suggestedName, string? currentPath);
    void OpenFolder(string path);
}

public sealed class FilePickerService : IFilePickerService
{
    private Window? _window;
    public void Attach(Window window) => _window = window;

    public async Task<string?> PickZipAsync()
    {
        if (_window?.StorageProvider is not { CanOpen: true } provider) return null;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Selecionar arquivo ZIP",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Arquivo ZIP do SIM Next") { Patterns = ["*.zip"] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    /// <summary>Abre uma pasta no gerenciador de arquivos do sistema; usado pelo botão de registros.</summary>
    public void OpenFolder(string path)
    {
        var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
        if (OperatingSystem.IsWindows()) info.FileName = "explorer.exe";
        else if (OperatingSystem.IsMacOS()) info.FileName = "open";
        else info.FileName = "xdg-open";
        info.ArgumentList.Add(path);
        Process.Start(info)?.Dispose();
    }

    public async Task<string?> PickSaveMp4Async(string suggestedName, string? currentPath)
    {
        if (_window?.StorageProvider is not { CanSave: true } provider) return null;
        IStorageFolder? start = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(currentPath) && Path.IsPathFullyQualified(currentPath))
            {
                var directory = Path.GetDirectoryName(currentPath);
                if (!string.IsNullOrEmpty(directory)) start = await provider.TryGetFolderFromPathAsync(directory);
            }
        }
        catch { }
        var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Salvar vídeo MP4",
            SuggestedFileName = suggestedName,
            DefaultExtension = "mp4",
            FileTypeChoices = [new FilePickerFileType("Vídeo MP4") { Patterns = ["*.mp4"] }],
            SuggestedStartLocation = start,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }
}
