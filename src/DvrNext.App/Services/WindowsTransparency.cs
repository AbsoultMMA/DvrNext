using Microsoft.Win32;

namespace DvrNext.App.Services;

internal static class WindowsTransparency
{
    /// <summary>
    /// Lê "Efeitos de transparência" do Windows. Desligado, o Windows troca o Mica por um cinza liso; o app usa o próprio tom.
    /// Só lê a configuração, nunca altera.
    /// </summary>
    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            return key?.GetValue("EnableTransparency") is not 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }
}
