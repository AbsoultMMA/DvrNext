using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.App;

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

    [Fact]
    public void Single_instance_guard_blocks_second_instance_for_same_database_and_releases_after_dispose()
    {
        var directory = TempDirectory();
        var database = Path.Combine(directory, "dvrnext.db");
        using (var first = SingleInstanceGuard.TryAcquire(database))
        {
            Assert.NotNull(first);
            Assert.Null(SingleInstanceGuard.TryAcquire(database));
            using var other = SingleInstanceGuard.TryAcquire(Path.Combine(directory, "outro.db"));
            Assert.NotNull(other);
        }
        using var again = SingleInstanceGuard.TryAcquire(database);
        Assert.NotNull(again);
        Assert.True(File.Exists(again!.LockPath));
    }

    [Fact]
    public void Legacy_database_migration_copies_data_creates_backup_and_validates_source()
    {
        var directory = TempDirectory();
        var source = Path.Combine(directory, "simneo.db");
        var destination = Path.Combine(directory, "dest", "dvrnext.db");
        var draft = new DeviceDraft { Name = "Novo", Address = "192.0.2.77", Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua, Channels = [new Channel(0, "Entrada")] };
        using (var legacy = DvrNextStore.Open(source))
        {
            legacy.InsertBatch([NewDevice.Create(draft, "pw")]);
            legacy.SetSetting("preferences", "{}");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var oldDraft = new DeviceDraft { Name = "Antigo", Address = "192.0.2.88", Port = 37777, Username = "admin", Manufacturer = Manufacturer.Dahua, Channels = [new Channel(0, "Portão")] };
        using (var existing = DvrNextStore.Open(destination)) existing.InsertBatch([NewDevice.Create(oldDraft, "pw")]);

        var result = DatabaseMigration.MigrateSimNeoDatabase(source, destination);
        Assert.Equal(1, result.DeviceCount);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
        using (var backup = DvrNextStore.Open(result.BackupPath!)) Assert.Equal("Antigo", backup.List().Single().Config.Name);
        using (var migrated = DvrNextStore.Open(destination))
        {
            Assert.Equal("Novo", migrated.List().Single().Config.Name);
            Assert.Equal("{}", migrated.GetSetting("preferences"));
        }
        if (OperatingSystem.IsWindows()) Assert.Empty(result.Warnings);
        else Assert.Contains(result.Warnings, w => w.Contains("DPAPI", StringComparison.OrdinalIgnoreCase));

        var bogus = Path.Combine(directory, "bogus.db");
        File.WriteAllText(bogus, "não é sqlite");
        Assert.ThrowsAny<Exception>(() => DatabaseMigration.MigrateSimNeoDatabase(bogus, Path.Combine(directory, "saida.db")));
        Assert.Throws<FileNotFoundException>(() => DatabaseMigration.MigrateSimNeoDatabase(Path.Combine(directory, "ausente.db"), destination));
        Assert.Throws<InvalidOperationException>(() => DatabaseMigration.MigrateSimNeoDatabase(source, source));
    }

    [Fact]
    public void App_options_parse_theme_and_migrate_db_arguments()
    {
        var directory = TempDirectory();
        var database = Path.Combine(directory, "dvrnext.db");
        var legacy = Path.Combine(directory, "simneo.db");
        var options = AppOptions.Parse(["--db", database, "--theme", "dark", "--migrate-db", legacy]);
        Assert.Equal(Path.GetFullPath(database), options.DatabasePath);
        Assert.Equal("dark", options.Theme);
        Assert.Equal(Path.GetFullPath(legacy), options.MigrateDatabase);
        Assert.Null(AppOptions.Parse(["--db", database]).Theme);
        Assert.Equal("dark", AppOptions.Parse(["--db", database, "--theme", "dark"]).Theme);
        Assert.Equal("sparxie", AppOptions.Parse(["--db", database, "--theme", " Sparxie "]).Theme);
        var sized = AppOptions.Parse(["--db", database, "--window-size", "1000x660"]);
        Assert.Equal((1000, 660), sized.WindowSize);
        Assert.Equal(554, AppOptions.Parse(["--db", database]).RtspPort);
        Assert.Equal(8554, AppOptions.Parse(["--db", database, "--rtsp-port", "8554"]).RtspPort);
        Assert.False(AppOptions.Parse(["--db", database]).TvMode);
        Assert.True(AppOptions.Parse(["--db", database, "--tv"]).TvMode);
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--theme", "azul"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--theme"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--window-size", "abc"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--window-size", "100x50"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--rtsp-port", "0"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--rtsp-port"]));
    }
}
