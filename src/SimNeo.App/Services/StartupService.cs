using Microsoft.Win32;

namespace SimNeo.App.Services;

/// <summary>Inicialização automática no Windows via HKCU\...\Run, valor "SimNEO", igual ao SIMNeo.</summary>
public sealed class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SimNEO";

    public bool IsSupported => OperatingSystem.IsWindows();

    public static string Command(string executable, string database) => $"\"{executable}\" --db \"{database}\"";

    public bool IsEnabled(string executable, string database)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) as string == Command(executable, database);
        }
        catch { return false; }
    }

    public void SetEnabled(bool enabled, string executable, string database)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
            ?? throw new InvalidOperationException("Não foi possível acessar a inicialização do Windows.");
        if (enabled) key.SetValue(ValueName, Command(executable, database), RegistryValueKind.String);
        else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
