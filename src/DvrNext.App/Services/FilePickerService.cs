using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace DvrNext.App.Services;

public interface IFilePickerService
{
    Task<string?> PickZipAsync();
    Task<string?> PickSaveMp4Async(string suggestedName, string? currentPath);
    Task<string?> PickFolderAsync(string? currentPath);
    Task<string?> PickSaveDevicesAsync(string suggestedName);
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
            Title = "Selecionar o arquivo para importar",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Cópia do DvrNext ou ZIP do SIM Next") { Patterns = ["*.dvrnext", "*.zip"] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string? currentPath)
    {
        if (_window?.StorageProvider is not { CanPickFolder: true } provider) return null;
        var start = !string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath) ? await provider.TryGetFolderFromPathAsync(currentPath) : null;
        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Pasta das gravações", AllowMultiple = false, SuggestedStartLocation = start });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    public async Task<string?> PickSaveDevicesAsync(string suggestedName)
    {
        if (_window?.StorageProvider is not { CanSave: true } provider) return null;
        var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Salvar cópia do cadastro",
            SuggestedFileName = suggestedName,
            DefaultExtension = "dvrnext",
            FileTypeChoices = [new FilePickerFileType("Cadastro do DvrNext") { Patterns = ["*.dvrnext"] }],
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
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
