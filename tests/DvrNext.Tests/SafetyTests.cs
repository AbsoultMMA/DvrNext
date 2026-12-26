using System.Net;
using DvrNext.App.ViewModels;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Recording;
using DvrNext.Server;
using Microsoft.Data.Sqlite;

namespace DvrNext.Tests;

/// <summary>Cópias do cadastro e os casos em que a data ou o disco não são os de antes.</summary>
public class SafetyTests
{
    private static readonly DateTime Now = new(2026, 12, 26, 14, 0, 0);

    private static string TempDb()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-safe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, "dvrnext.db");
    }

    private static NewDevice Device(string name, string address) =>
        NewDevice.Create(new DeviceDraft { Name = name, Address = address, Port = 37777, Username = "admin", Channels = [new(0, "Entrada"), new(1, "Caixa")] }, "senha-" + name);

    private static void Add(string db, string name, string address) { using var store = DvrNextStore.Open(db); store.InsertBatch([Device(name, address)]); }

    private static List<RecordingFile> Files(DateTime newest, int count = 48) =>
        [.. Enumerable.Range(0, count).Select(i => new RecordingFile($"f{i}", 1, 0, newest.AddHours(i - count + 1), 1000))];

    [Fact]
    public void Copies_are_daily_keep_the_last_seven_and_ignore_an_empty_registry()
    {
        var db = TempDb();
        Assert.False(DatabaseBackup.Save(db, Now));
        Add(db, "Loja", "192.0.2.1");
        Assert.True(DatabaseBackup.Save(db, Now));
        Assert.False(DatabaseBackup.Save(db, Now.AddHours(2)));
        Add(db, "Sítio", "192.0.2.2");
        Assert.True(DatabaseBackup.Save(db, Now.AddHours(3), refresh: true));
        Assert.Equal(2, Assert.Single(DatabaseBackup.List(db)).Devices);
        for (var day = 1; day <= 9; day++) Assert.True(DatabaseBackup.Save(db, Now.AddDays(day)));
        Assert.Equal(7, DatabaseBackup.List(db).Count);
        Assert.False(File.Exists(Path.Combine(DatabaseBackup.Folder(db), "dvrnext-2026-12-26.db")));

        using (var store = DvrNextStore.Open(db)) foreach (var device in store.List()) store.Delete(device.Id);
        Assert.False(DatabaseBackup.Save(db, Now.AddDays(20), refresh: true));
        Assert.All(DatabaseBackup.List(db), copy => Assert.Equal(2, copy.Devices));
    }

    [Fact]
    public void A_damaged_registry_never_replaces_a_copy_and_comes_back_with_its_passwords()
    {
        var db = TempDb();
        Add(db, "Loja", "192.0.2.1");
        DatabaseBackup.Save(db, Now);
        var garbage = new byte[9000]; new Random(7).NextBytes(garbage);
        File.WriteAllBytes(db, garbage);
        Assert.True(DatabaseBackup.IsDamage(Record.Exception(() => DatabaseBackup.Save(db, Now, refresh: true))));
        var copy = Assert.Single(DatabaseBackup.List(db));
        DatabaseBackup.Restore(db, copy, Now);
        using (var store = DvrNextStore.Open(db))
        {
            var device = Assert.Single(store.List());
            Assert.Equal(("Loja", 2, "senha-Loja"), (device.Config.Name, device.Config.Channels.Count, store.Password(device.Id)));
        }
        // O arquivo com defeito continua lá, só com outro nome.
        Assert.Equal(garbage, File.ReadAllBytes(db + ".defeito-20261226-140000"));
    }

    [Fact]
    public void Damage_in_the_middle_of_the_file_is_found_when_opening()
    {
        var db = TempDb();
        using (var store = DvrNextStore.Open(db)) store.InsertBatch([.. Enumerable.Range(1, 60).Select(i => Device("DVR " + i, "192.0.2." + i))]);
        var data = File.ReadAllBytes(db);
        Array.Fill(data, (byte)0xAB, 4096, data.Length - 4096);
        File.WriteAllBytes(db, data);
        Assert.True(DatabaseBackup.IsDamage(Record.Exception(() => { using var store = DvrNextStore.Open(db); store.EnsureHealthy(); })));
    }

    [Fact]
    public void Changing_the_format_keeps_a_copy_in_the_old_one()
    {
        var db = TempDb();
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE devices (id INTEGER PRIMARY KEY, name TEXT NOT NULL, address TEXT NOT NULL COLLATE NOCASE, port INTEGER NOT NULL, username TEXT NOT NULL, manufacturer TEXT NOT NULL, password_dpapi BLOB NOT NULL,
                    connection_mode TEXT NOT NULL DEFAULT 'address', serial TEXT, UNIQUE (address, port, username, manufacturer));
                CREATE TABLE channels (device_id INTEGER NOT NULL REFERENCES devices(id) ON DELETE CASCADE, number INTEGER NOT NULL, name TEXT NOT NULL, PRIMARY KEY (device_id, number));
                CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO devices VALUES (3, 'Antigo', '192.0.2.9', 37777, 'admin', 'dahua', x'00', 'address', NULL);
                INSERT INTO channels VALUES (3, 0, 'Entrada'), (3, 1, 'Caixa');
                PRAGMA user_version = 4;
                """;
            command.ExecuteNonQuery();
        }
        using (var store = DvrNextStore.Open(db)) Assert.Equal((3L, 2), (store.List()[0].Id, store.List()[0].Config.Channels.Count));
        var copy = Path.Combine(DatabaseBackup.Folder(db), "dvrnext-formato-4.db");
        using var old = new SqliteConnection($"Data Source={copy};Mode=ReadOnly;Pooling=False");
        old.Open();
        using var version = old.CreateCommand(); version.CommandText = "PRAGMA user_version;";
        Assert.Equal(4L, version.ExecuteScalar());
        Assert.Equal(1, Assert.Single(DatabaseBackup.List(db)).Devices);
    }

    [Fact]
    public void Clock_jump_is_remembered_until_the_date_is_confirmed_or_comes_back()
    {
        var path = Path.Combine(Path.GetDirectoryName(TempDb())!, "gravacao.json");
        var memory = new RecordingMemory(path);
        Assert.Null(memory.CheckClock(Now, Files(Now)));
        // Fim de semana com o computador desligado.
        Assert.Null(memory.CheckClock(Now.AddHours(62), Files(Now)));
        var wrong = Now.AddDays(40);
        Assert.Contains("pulou", new RecordingMemory(path).CheckClock(wrong, Files(Now)));
        // Uma gravação nova, já com a data errada, não prova que ela está certa.
        Assert.Contains("pulou", new RecordingMemory(path).CheckClock(wrong.AddHours(1), Files(wrong.AddHours(1))));
        Assert.Null(new RecordingMemory(path).CheckClock(Now.AddDays(3), Files(Now)));

        memory = new RecordingMemory(path);
        Assert.Contains("voltou", memory.CheckClock(new DateTime(2015, 1, 1), Files(Now)));
        memory.TrustClock(wrong);
        Assert.Null(memory.CheckClock(wrong.AddMinutes(1), Files(Now)));
    }

    [Fact]
    public void Without_a_saved_date_the_newest_recording_is_the_reference_and_stays_so()
    {
        var path = Path.Combine(Path.GetDirectoryName(TempDb())!, "gravacao.json");
        var wrong = Now.AddDays(40);
        Assert.Contains("pulou", new RecordingMemory(path).CheckClock(wrong, Files(Now)));
        Assert.Contains("pulou", new RecordingMemory(path).CheckClock(wrong.AddMinutes(5), Files(wrong)));
        // Sem gravações não há o que proteger.
        Assert.Null(new RecordingMemory(null).CheckClock(wrong, []));
    }

    private static string Video(string root, DateTime start)
    {
        var folder = RecordingLibrary.Prepare(root, new RecordingFolderInfo(1, 0, "DVR", "Entrada"), start);
        var path = Path.Combine(folder, start.ToString("yyyy-MM-dd"), start.ToString("HH-mm-ss") + ".mp4");
        File.WriteAllText(path, "x");
        return path;
    }

    private static readonly RecordingPolicy Fast = new() { Tick = TimeSpan.FromMilliseconds(30), SpaceCheckInterval = TimeSpan.FromMilliseconds(30), CleanupInterval = TimeSpan.FromMilliseconds(30) };

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), message);
    }

    [Fact]
    public async Task A_wrong_date_does_not_delete_recordings_until_it_is_confirmed()
    {
        var root = Path.Combine(Path.GetDirectoryName(TempDb())!, "gravacoes");
        var videos = Enumerable.Range(0, 5).Select(i => Video(root, Now.AddDays(-i).AddHours(-1))).ToList();
        var clock = Now;
        await using var service = new RecordingService(_ => null, () => "ffmpeg", policy: Fast, now: () => clock, freeBytes: _ => 500L << 30);
        service.Apply(new RecordingSettings { Folder = root, RetentionDays = 15 }, []);
        await UntilAsync(() => service.Snapshot.UsedBytes == 5, "A pasta deveria ter sido lida.");
        clock = Now.AddDays(30);
        await UntilAsync(() => service.Snapshot.ClockProblem is not null, "O salto da data deveria ser percebido.");
        await Task.Delay(300);
        Assert.All(videos, video => Assert.True(File.Exists(video)));
        service.ConfirmClock();
        await UntilAsync(() => videos.All(v => !File.Exists(v)), "Com a data confirmada, a limpeza por dias volta.");
        await UntilAsync(() => service.Snapshot.ClockProblem is null, "O aviso deveria sumir.");
    }

    [Fact]
    public async Task Lack_of_space_still_deletes_the_oldest_with_the_date_in_doubt()
    {
        var root = Path.Combine(Path.GetDirectoryName(TempDb())!, "gravacoes");
        var oldest = Video(root, Now.AddDays(-9)); var newest = Video(root, Now.AddDays(-1));
        await using var service = new RecordingService(_ => null, () => "ffmpeg", policy: Fast, now: () => Now.AddDays(30),
            freeBytes: _ => File.Exists(oldest) ? (20L << 30) - 1 : 500L << 30);
        service.Apply(new RecordingSettings { Folder = root, RetentionDays = 5, MinFreeGb = 20 }, []);
        await UntilAsync(() => !File.Exists(oldest) && service.Snapshot.ClockProblem is not null, "A falta de espaço ainda apaga o mais antigo.");
        await Task.Delay(200);
        Assert.True(File.Exists(newest));
    }

    [Fact]
    public async Task Recording_stops_when_its_disk_is_not_mounted_and_resumes_when_it_returns_or_is_accepted()
    {
        var root = Path.Combine(Path.GetDirectoryName(TempDb())!, "hd", "gravacoes");
        var disk = Path.GetDirectoryName(root)!; var system = Path.GetPathRoot(root)!;
        var mount = disk; var watch = System.Diagnostics.Stopwatch.StartNew();
        var device = new Device(1, new DeviceDraft { Name = "DVR", Address = "127.0.0.1", Channels = [new(0, "Entrada")] });
        var settings = new RecordingSettings { Folder = root, Cameras = [new RecordingCamera { Device = 1, Channel = 0, Mode = RecordingMode.Continuous }] };
        await using var service = new RecordingService(_ => null, () => "ffmpeg", policy: Fast, now: () => Now + watch.Elapsed, freeBytes: _ => 500L << 30, mount: _ => mount);
        service.Apply(settings, [device]);
        await UntilAsync(() => service.Snapshot is { Wanted: 1, StorageProblem: null } && Directory.Exists(root), "Deveria usar o disco.");
        mount = system;
        await UntilAsync(() => service.Snapshot is { DiskMissing: true, HasProblem: true }, "A falta do disco deveria virar aviso.");
        Directory.Delete(root, true);
        await Task.Delay(200);
        Assert.False(Directory.Exists(root), "A pasta não pode nascer no disco do sistema.");
        mount = disk;
        await UntilAsync(() => service.Snapshot is { DiskMissing: false, StorageProblem: null } && Directory.Exists(root), "O disco voltou.");
        mount = system;
        await UntilAsync(() => service.Snapshot.DiskMissing, "Sem o disco de novo.");
        service.AcceptDisk();
        await UntilAsync(() => service.Snapshot is { DiskMissing: false, StorageProblem: null }, "A pessoa aceitou a pasta.");
    }

    [Fact]
    public void Mount_point_is_the_deepest_one_that_contains_the_folder()
    {
        string[] mounts = ["/", "/boot", "/mnt/hd", "/mnt/hd2", "/proc"];
        Assert.Equal("/mnt/hd", RecordingLibrary.MountOf("/mnt/hd/gravacoes", mounts));
        Assert.Equal("/mnt/hd2", RecordingLibrary.MountOf("/mnt/hd2", mounts));
        Assert.Equal("/", RecordingLibrary.MountOf("/mnt/hd3/gravacoes", mounts));
        Assert.NotNull(RecordingLibrary.MountOf(Path.GetTempPath()));
    }

    [Fact]
    public void Playback_delivers_each_frame_once_and_does_not_checksum_it()
    {
        var args = FfmpegCommands.Video("rtsp://x", false, playback: true);
        Assert.Equal("passthrough", args[args.IndexOf("-fps_mode") + 1]);
        Assert.EndsWith(",showinfo=checksum=0", args[args.IndexOf("-vf") + 1]);
        Assert.DoesNotContain("showinfo", string.Join(' ', FfmpegCommands.Video("rtsp://x", false, playback: false)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Server_with_a_damaged_registry_starts_from_the_newest_copy_and_says_so(bool blank)
    {
        var folder = Path.GetDirectoryName(TempDb())!;
        var options = new ServerOptions(folder, Path.Combine(folder, "gravacoes"), "127.0.0.1", 0);
        Add(options.DatabasePath, "Loja", "127.0.0.1");
        await using (var first = new ServerState(options)) first.Access.Setup(first.SetupCode!, "senha-admin", "teste");
        DatabaseBackup.Save(options.DatabasePath, DateTime.Now, refresh: true, evenWithoutDevices: true);
        SqliteConnection.ClearAllPools();
        File.WriteAllBytes(options.DatabasePath, blank ? [] : new byte[5000]);
        if (!blank) File.WriteAllText(options.DatabasePath, new string('x', 5000));
        await using var state = new ServerState(options);
        Assert.Equal("Loja", Assert.Single(state.Devices).Config.Name);
        // A senha do administrador também volta: senão, qualquer pessoa na rede poderia criar outra.
        Assert.Null(state.SetupCode);
        Assert.Contains(state.Alerting.History, a => a.Text.Contains("voltou da cópia", StringComparison.Ordinal));
    }
}

public partial class AppFlowTests
{
    [Fact]
    public async Task Server_date_and_disk_buttons_are_only_for_the_administrator()
    {
        await using var server = await RunningServer.StartAsync();
        var (admin, _, _) = await server.LoginAsync("admin", "senha-admin");
        var (visitor, _, _) = await server.LoginAsync("admin", "errada");
        foreach (var path in new[] { "/api/admin/gravacao/data-certa", "/api/admin/gravacao/usar-pasta" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.PostAsync(path, null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync(path, null)).StatusCode);
        }
        Assert.Contains("\"semDisco\":false", await admin.GetStringAsync("/api/admin/painel"));
    }

    [Fact]
    public async Task Damaged_registry_offers_the_copy_and_loads_it()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada", "Caixa"]));
        await using (var first = await LoadedVmAsync(db)) await first.KeepCopyAsync();
        File.WriteAllText(db, new string('x', 9000));
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        Assert.True(vm.IsRecoveryOpen && vm.HasModalDialog && vm.HasRecoveryCopy && vm.CanStartEmpty);
        Assert.Equal("O cadastro não abriu", vm.StartTitle);
        Assert.DoesNotContain("Nada cadastrado", vm.EmptyListText);
        Assert.True(vm.HandleEscape());
        Assert.False(vm.IsRecoveryOpen);
        vm.StartCommand.Execute(null);
        await WaitUntilAsync(() => vm.IsRecoveryOpen);
        await vm.RestoreCopyCommand.ExecuteAsync(null);
        Assert.Null(vm.InitializationError);
        Assert.Equal("DVR A", Assert.Single(vm.Devices).Name);
        Assert.False(vm.IsRecoveryOpen || vm.CanRestoreCopy);
    }

    [Fact]
    public async Task Starting_empty_keeps_the_damaged_file_and_the_copies()
    {
        var db = TempDb();
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using (var first = await LoadedVmAsync(db)) await first.KeepCopyAsync();
        File.WriteAllText(db, new string('x', 9000));
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        await vm.StartEmptyCommand.ExecuteAsync(null);
        Assert.Null(vm.InitializationError);
        Assert.Empty(vm.Devices);
        Assert.False(vm.IsRecoveryOpen);
        Assert.True(vm.CanRestoreCopy);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(db)!, "dvrnext.db.defeito-*"), f => !f.EndsWith("-wal", StringComparison.Ordinal) && !f.EndsWith("-shm", StringComparison.Ordinal));
        Assert.Contains("Nada cadastrado", vm.EmptyListText);
    }

    [Fact]
    public async Task Blank_registry_offers_the_copy_but_a_first_use_does_not()
    {
        var db = TempDb();
        await using (var first = await LoadedVmAsync(db)) Assert.False(first.IsRecoveryOpen || first.CanRestoreCopy);
        Seed(db, ("DVR A", "192.0.2.10", "pw", ["Entrada"]));
        await using (var second = await LoadedVmAsync(db)) await second.KeepCopyAsync();
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(db)!, "dvrnext.db*")) File.Delete(file);
        File.WriteAllBytes(db, []);
        await using var vm = await LoadedVmAsync(db);
        Assert.True(vm.IsRecoveryOpen);
        Assert.False(vm.CanStartEmpty);
        await vm.RestoreCopyCommand.ExecuteAsync(null);
        Assert.Single(vm.Devices);
    }

    [Fact]
    public async Task Recording_failure_reaches_the_corner_alert_only_with_the_window_hidden()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        SeedLocal(db, 1, "test-only", "Entrada");
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "gravacoes");
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        var alerts = new List<(string Text, bool Error)>();
        vm.BackgroundAlert += (text, error) => { lock (alerts) alerts.Add((text, error)); };
        // Um arquivo no lugar da pasta: a gravação não tem onde gravar.
        File.WriteAllText(folder, "x");
        vm.LocalRecording.Folder = folder; vm.LocalRecording.Rows[0].ModeIndex = (int)RecordingMode.Continuous;
        await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.LocalRecording.HasStorageProblem);
        Assert.Empty(alerts);
        vm.LocalRecording.Rows[0].ModeIndex = 0;
        await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !vm.LocalRecording.HasProblem);
        vm.SetWindowMinimized(true);
        vm.LocalRecording.Rows[0].ModeIndex = (int)RecordingMode.Continuous;
        await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => { lock (alerts) return alerts.Any(a => a.Error && a.Text.Contains("problema", StringComparison.Ordinal)); });
    }
}
