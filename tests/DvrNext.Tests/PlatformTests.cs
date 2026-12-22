using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.Tests;

public class PlatformTests
{
    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dvrnext-platform-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public void Aes_file_protector_creates_key_with_user_only_permissions_and_hardens_existing_key()
    {
        var directory = TempDirectory();
        var keyPath = Path.Combine(directory, "credential.key");
        using (var protector = new AesFileCredentialProtector(keyPath))
        {
            var protectedBytes = protector.Protect("segredo");
            Assert.Equal("segredo", protector.Unprotect(protectedBytes));
        }
        Assert.True(File.Exists(keyPath));
        if (OperatingSystem.IsWindows()) return;

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        using (var hardened = new AesFileCredentialProtector(keyPath))
        {
            var protectedBytes = hardened.Protect("outro");
            Assert.Equal("outro", hardened.Unprotect(protectedBytes));
        }
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
    }

    [Fact]
    public void DvrNext_paths_respect_xdg_and_platform_defaults()
    {
        var home = Path.Combine(Path.GetTempPath(), "dvrnext-home");
        if (OperatingSystem.IsWindows())
        {
            Assert.EndsWith("DvrNext", DvrNextPaths.DataDirectory(), StringComparison.Ordinal);
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(Path.Combine(home, "Library", "Application Support", "DvrNext"), DvrNextPaths.DataDirectory(userProfile: home));
        }
        else
        {
            Assert.Equal(Path.Combine("/tmp/xdg-data", "dvrnext"), DvrNextPaths.DataDirectory(xdgDataHome: "/tmp/xdg-data", userProfile: home));
            Assert.Equal(Path.Combine(home, ".local", "share", "dvrnext"), DvrNextPaths.DataDirectory(xdgDataHome: "", userProfile: home));
            Assert.Equal(Path.Combine(home, ".local", "share", "dvrnext", "dvrnext.db"), DvrNextPaths.DefaultDatabasePath(xdgDataHome: "", userProfile: home));
        }
    }

    [Fact]
    public void Startup_service_writes_and_removes_linux_desktop_entry()
    {
        if (!OperatingSystem.IsLinux()) return;
        var home = TempDirectory();
        var service = new StartupService(home: home, configHome: Path.Combine(home, "config"));
        var executable = Path.Combine(home, "Dvr Next", "DvrNext");
        var database = Path.Combine(home, "db$dir", "dvrnext.db");
        Assert.True(service.IsSupported);
        Assert.False(service.IsEnabled(executable, database));
        service.SetEnabled(true, executable, database);
        var path = Path.Combine(home, "config", "autostart", "dvrnext.desktop");
        Assert.True(File.Exists(path));
        var content = File.ReadAllText(path);
        Assert.Contains("[Desktop Entry]", content);
        Assert.Contains("Exec=" + StartupService.DesktopCommand(executable, database), content);
        Assert.Contains("\\$dir", content);
        Assert.True(service.IsEnabled(executable, database));
        Assert.False(service.IsEnabled(executable, database + ".outro"));
        service.SetEnabled(false, executable, database);
        Assert.False(File.Exists(path));
        Assert.False(service.IsEnabled(executable, database));
    }

    [Fact]
    public void Startup_service_respects_xdg_config_home_when_not_injected()
    {
        if (!OperatingSystem.IsLinux()) return;
        var previous = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            var home = TempDirectory();
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(home, "xdg"));
            var service = new StartupService(home: home);
            Assert.Equal(Path.Combine(home, "xdg", "autostart", "dvrnext.desktop"), service.DesktopEntryPath);
        }
        finally { Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previous); }
    }

    [Fact]
    public void Startup_service_writes_and_removes_macos_launch_agent()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var home = TempDirectory();
        var service = new StartupService(home: home);
        var executable = Path.Combine(home, "DvrNext & Co", "DvrNext");
        var database = Path.Combine(home, "dados", "dvrnext.db");
        service.SetEnabled(true, executable, database);
        Assert.True(File.Exists(service.LaunchAgentPath));
        Assert.True(service.IsEnabled(executable, database));
        Assert.False(service.IsEnabled(executable, database + ".outro"));
        service.SetEnabled(false, executable, database);
        Assert.False(File.Exists(service.LaunchAgentPath));
    }
}
