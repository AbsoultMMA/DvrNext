using System.Diagnostics;
using System.Text.RegularExpressions;
using DvrNext.App;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.Tests;

public class EtapaBTests
{
    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dvrnext-b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs && !condition()) await Task.Delay(10);
        Assert.True(condition(), "Condição não satisfeita no prazo.");
    }

    private static string CopyFakeFfmpeg(string mode)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "fakeffmpeg");
        var directory = Path.Combine(Path.GetTempPath(), "dvrnext-fake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        var extension = OperatingSystem.IsWindows() ? ".exe" : "";
        var original = Path.Combine(directory, "FakeFfmpeg" + extension);
        var destination = Path.Combine(directory, $"fake-ffmpeg-{mode}{extension}");
        File.Move(original, destination);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return destination;
    }

    [Fact]
    public void Preferences_new_options_default_and_round_trip_without_breaking_legacy_json()
    {
        var defaults = Preferences.Parse("{}");
        Assert.False(defaults.AutoReopen);
        Assert.True(defaults.PreventSleep);
        var legacy = Preferences.Parse("{\"restore\":false,\"gpu\":false}");
        Assert.False(legacy.Restore); Assert.False(legacy.Gpu); Assert.False(legacy.AutoReopen); Assert.True(legacy.PreventSleep);
        var roundTrip = Preferences.Parse(new Preferences { AutoReopen = true, PreventSleep = false }.Serialize());
        Assert.True(roundTrip.AutoReopen); Assert.False(roundTrip.PreventSleep);
    }

    [Fact]
    public async Task Supervisor_waits_five_seconds_reopens_after_errors_and_exits_on_zero()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(-4));
        var delays = new List<TimeSpan>();
        var settings = new SupervisorSettings
        {
            Clock = () => now,
            DelayAsync = (delay, _) => { delays.Add(delay); now += delay; return Task.CompletedTask; },
        };
        Assert.Equal(TimeSpan.FromSeconds(5), settings.RestartDelay);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Window);
        Assert.Equal(5, settings.MaxRestarts);
        var child = new ScriptedChild(() => 1, () => 1, () => 0);
        var code = await new SupervisorRunner(child, settings).RunAsync();
        Assert.Equal(0, code);
        Assert.Equal(3, child.Calls);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], delays);
    }

    [Fact]
    public async Task Supervisor_stops_after_five_reopenings_in_ten_minutes_and_logs_the_limit()
    {
        var directory = TempDirectory();
        var previous = AppLog.Current;
        var log = new FileLog(directory, new LogOptions());
        AppLog.Attach(log);
        try
        {
            var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(-4));
            var delays = new List<TimeSpan>();
            var settings = new SupervisorSettings
            {
                Clock = () => now,
                DelayAsync = (delay, _) => { delays.Add(delay); now += delay; return Task.CompletedTask; },
            };
            var child = new ScriptedChild(Enumerable.Repeat<Func<int>>(() => 2, 10).ToArray());
            var code = await new SupervisorRunner(child, settings).RunAsync();
            Assert.Equal(2, code);
            Assert.Equal(6, child.Calls);
            Assert.Equal(5, delays.Count); Assert.All(delays, d => Assert.Equal(TimeSpan.FromSeconds(5), d));
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
            var file = Assert.Single(Directory.GetFiles(directory, "dvrnext-*.log"));
            var text = File.ReadAllText(file);
            Assert.Contains("limite de 5 reaberturas em 10 min atingido", text);
            Assert.Contains("encerrou com código 2", text);
        }
        finally { AppLog.Attach(previous); await log.DisposeAsync(); }
    }

    [Fact]
    public async Task Supervisor_forgets_reopenings_older_than_the_window_and_does_not_take_the_instance_lock()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(-4));
        var settings = new SupervisorSettings
        {
            Clock = () => now,
            MaxRestarts = 1,
            DelayAsync = (delay, _) => { now += delay; return Task.CompletedTask; },
        };
        var child = new ScriptedChild(() => 1, () => { now += TimeSpan.FromMinutes(11); return 1; }, () => 0);
        Assert.Equal(0, await new SupervisorRunner(child, settings).RunAsync());
        Assert.Equal(3, child.Calls);

        var db = Path.Combine(TempDirectory(), "dvrnext.db");
        var guardProbe = new ScriptedChild(() =>
        {
            using var guard = SingleInstanceGuard.TryAcquire(db);
            return guard is null ? 9 : 0;
        });
        Assert.Equal(0, await new SupervisorRunner(guardProbe).RunAsync());
        Assert.Equal(1, guardProbe.Calls);
    }

    [Fact]
    public async Task Supervisor_process_child_uses_real_exit_codes_and_relaunches_fake_ffmpeg()
    {
        var settings = new SupervisorSettings { RestartDelay = TimeSpan.FromMilliseconds(5), MaxRestarts = 2, DelayAsync = static (delay, ct) => Task.Delay(delay, ct) };
        var failing = CopyFakeFfmpeg("exit-1");
        var failingDirectory = Path.GetDirectoryName(failing)!;
        var code = await new SupervisorRunner(new ProcessChild(failing), settings).RunAsync();
        Assert.Equal(1, code);
        await WaitUntilAsync(() => Directory.GetFiles(failingDirectory, "live-*.log").Length == 3, 5000);

        var healthy = CopyFakeFfmpeg("exit-0");
        var healthyDirectory = Path.GetDirectoryName(healthy)!;
        Assert.Equal(0, await new SupervisorRunner(new ProcessChild(healthy), settings).RunAsync());
        await WaitUntilAsync(() => Directory.GetFiles(healthyDirectory, "live-*.log").Length == 1, 5000);
    }

    [Fact]
    public async Task Supervisor_never_supervises_automation_flags_or_its_own_child()
    {
        var db = Path.Combine(TempDirectory(), "dvrnext.db");
        using (var store = DvrNextStore.Open(db)) store.SetSetting("preferences", new Preferences { AutoReopen = true }.Serialize());
        Assert.True(SupervisorPolicy.ShouldSupervise(new AppOptions(db, false, null, true)));
        Assert.False(SupervisorPolicy.ShouldSupervise(new AppOptions(db, true, null, true)));
        Assert.False(SupervisorPolicy.ShouldSupervise(new AppOptions(db, false, Path.Combine(TempDirectory(), "qa.png"), true)));
        var previous = Environment.GetEnvironmentVariable(SupervisorPolicy.ChildVariable);
        try
        {
            Environment.SetEnvironmentVariable(SupervisorPolicy.ChildVariable, "1");
            Assert.False(SupervisorPolicy.ShouldSupervise(new AppOptions(db, false, null, true)));
        }
        finally { Environment.SetEnvironmentVariable(SupervisorPolicy.ChildVariable, previous); }
        var path = Path.Combine(TempDirectory(), "naoexiste.db");
        Assert.Null(DvrNextStore.TryReadPreferences(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Linux_systemd_inhibit_backend_builds_sleep_and_tv_blocking_arguments()
    {
        var linuxSleep = LinuxSystemdInhibitBackend.BuildArguments(keepDisplayAwake: false);
        Assert.Contains("--what=sleep", linuxSleep); Assert.DoesNotContain("--what=idle:sleep", linuxSleep);
        var linuxTv = LinuxSystemdInhibitBackend.BuildArguments(keepDisplayAwake: true);
        Assert.Contains("--what=idle:sleep", linuxTv);
        Assert.Contains("--mode=block", linuxTv);
        // O comando inibido termina sozinho quando o app morre e a entrada padrão fecha; "sleep infinity" ficaria órfão.
        Assert.Equal("cat", linuxTv[^1]); Assert.DoesNotContain("infinity", linuxTv);
        Assert.Equal("cat", linuxSleep[^1]);
        Assert.True(LinuxSystemdInhibitBackend.BuildStartInfo("systemd-inhibit", keepDisplayAwake: false).RedirectStandardInput);
        Assert.Equal(0x80000000u, WindowsExecutionStateBackend.Flags(false, false));
        Assert.Equal(0x80000001u, WindowsExecutionStateBackend.Flags(true, false));
        Assert.Equal(0x80000003u, WindowsExecutionStateBackend.Flags(true, true));
    }

    [Fact]
    public async Task Already_open_smoke_instance_exits_zero_without_starting_the_supervisor()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = TempDirectory();
        var db = Path.Combine(directory, "dvrnext.db");
        using (var store = DvrNextStore.Open(db)) store.SetSetting("preferences", new Preferences { AutoReopen = true }.Serialize());
        var exe = Path.Combine(AppContext.BaseDirectory, "DvrNext.exe");
        Assert.True(File.Exists(exe), "O executável do aplicativo deve estar na saída dos testes.");
        var info = new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
        foreach (var arg in new[] { "--db", db, "--smoke-test", "--no-restore" }) info.ArgumentList.Add(arg);
        using var holder = new FileStream(db + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var process = Process.Start(info)!;
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, process.ExitCode);
        }
        finally { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } }
        var logDirectory = AppLog.DirectoryForDatabase(db);
        var file = Assert.Single(Directory.GetFiles(logDirectory, "dvrnext-*.log"));
        var text = File.ReadAllText(file);
        Assert.Contains($"DvrNext {MainWindowViewModel.Version} iniciado", text);
        Assert.Contains("já está aberto para este banco de dados; encerrando com código 0", text);
        Assert.Contains("DvrNext encerrado (código 0)", text);
        Assert.DoesNotContain("Supervisor do DvrNext iniciado", text);
        Assert.DoesNotContain("aplicativo filho", text);
    }

    [Fact]
    public async Task Real_supervisor_does_not_load_Avalonia_and_launches_child_with_the_same_database_arguments()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = TempDirectory();
        var db = Path.Combine(directory, "dvrnext.db");
        using (var store = DvrNextStore.Open(db)) store.SetSetting("preferences", new Preferences { AutoReopen = true }.Serialize());
        var exe = Path.Combine(AppContext.BaseDirectory, "DvrNext.exe");
        var info = new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
        foreach (var arg in new[] { "--db", db, "--no-restore" }) info.ArgumentList.Add(arg);
        using var supervisor = Process.Start(info)!;
        int? childPid = null;
        try
        {
            var logDirectory = AppLog.DirectoryForDatabase(db);
            var version = Regex.Escape(MainWindowViewModel.Version);
            var text = "";
            await WaitUntilAsync(() =>
            {
                try
                {
                    var files = Directory.GetFiles(logDirectory, "dvrnext-*.log");
                    if (files.Length == 0) return false;
                    text = File.ReadAllText(files[0]);
                    return text.Contains("Supervisor do DvrNext iniciado") && Regex.IsMatch(text, $@"DvrNext {version} iniciado \(pid \d+");
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }, 15000);
            var supervisorLine = Regex.Match(text, @"Supervisor do DvrNext iniciado \(pid (\d+)\)");
            var childLine = Regex.Match(text, $@"DvrNext {version} iniciado \(pid (\d+)");
            Assert.True(supervisorLine.Success && childLine.Success, text);
            Assert.Equal(supervisor.Id, int.Parse(supervisorLine.Groups[1].Value));
            childPid = int.Parse(childLine.Groups[1].Value);
            Assert.NotEqual(supervisor.Id, childPid.Value);
            Assert.False(supervisor.HasExited);
            var avalonia = supervisor.Modules.Cast<ProcessModule>().Where(m => m.ModuleName.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)).Select(m => m.ModuleName).ToList();
            Assert.Empty(avalonia);
            using var child = Process.GetProcessById(childPid.Value);
            Assert.False(child.HasExited);
        }
        finally
        {
            try { if (!supervisor.HasExited) supervisor.Kill(); } catch { }
            try { if (childPid is { } pid) { using var child = Process.GetProcessById(pid); if (!child.HasExited) child.Kill(); } } catch { }
            try { await supervisor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (childPid is { } remaining) { try { using var child = Process.GetProcessById(remaining); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { } }
        }
    }

    private sealed class ScriptedChild : ISupervisedChild
    {
        private readonly Queue<Func<int>> _steps;
        public ScriptedChild(params Func<int>[] steps) => _steps = new Queue<Func<int>>(steps);
        public int Calls { get; private set; }
        public Task<int> RunOnceAsync(CancellationToken ct = default)
        {
            Calls++;
            if (!_steps.TryDequeue(out var step)) throw new InvalidOperationException("O supervisor tentou reabrir além do roteiro.");
            return Task.FromResult(step());
        }
    }

    private readonly record struct SleepCall(bool System, bool Display, int ThreadId);

    private sealed class RecordingSleepBackend : ISleepInhibitorBackend
    {
        private readonly object _gate = new();
        private readonly List<SleepCall> _calls = [];
        public bool Apply(bool keepSystemAwake, bool keepDisplayAwake)
        {
            lock (_gate) _calls.Add(new SleepCall(keepSystemAwake, keepDisplayAwake, Environment.CurrentManagedThreadId));
            return true;
        }
        public SleepCall[] Snapshot() { lock (_gate) return [.. _calls]; }
    }

    private static async Task WaitLastSleepAsync(RecordingSleepBackend backend, bool system, bool display, int timeoutMs = 5000)
    {
        await WaitUntilAsync(() => backend.Snapshot() is { Length: > 0 } calls && calls[^1].System == system && calls[^1].Display == display, timeoutMs);
        var last = backend.Snapshot()[^1];
        Assert.Equal(system, last.System); Assert.Equal(display, last.Display);
    }

    [Fact]
    public async Task Sleep_inhibitor_calls_the_backend_on_one_thread_and_releases_it_on_dispose()
    {
        var backend = new RecordingSleepBackend();
        var inhibitor = new SleepInhibitor(backend);
        try
        {
            inhibitor.Update(true, false);
            await WaitLastSleepAsync(backend, true, false);
            inhibitor.Update(true, true);
            await WaitLastSleepAsync(backend, true, true);
            inhibitor.Update(false, false);
            await WaitLastSleepAsync(backend, false, false);
            var calls = backend.Snapshot();
            Assert.Single(calls.Select(c => c.ThreadId).Distinct());
        }
        finally { inhibitor.Dispose(); }

        var disposeBackend = new RecordingSleepBackend();
        var toDispose = new SleepInhibitor(disposeBackend);
        toDispose.Update(true, true);
        await WaitLastSleepAsync(disposeBackend, true, true);
        toDispose.Dispose();
        var afterDispose = disposeBackend.Snapshot();
        Assert.Equal(2, afterDispose.Length);
        Assert.Equal(new SleepCall(false, false, afterDispose[0].ThreadId), afterDispose[1]);
        Assert.Single(afterDispose.Select(c => c.ThreadId).Distinct());
    }

    [Fact]
    public async Task Crash_handlers_log_sanitized_fatal_errors_and_observe_unobserved_tasks()
    {
        var directory = TempDirectory();
        var previous = AppLog.Current;
        var log = new FileLog(directory, new LogOptions());
        AppLog.Attach(log);
        try
        {
            ProcessCrashLogging.HandleAppDomainException(new InvalidOperationException("falha-appdomain rtsp://operador:segredo-app@192.0.2.10/x"), true);
            CrashLogging.HandleUiException(new InvalidOperationException("falha-ui password=segredo-ui"));
            var args = new UnobservedTaskExceptionEventArgs(Task.FromException(new InvalidOperationException("falha-tarefa senha=segredo-task")).Exception!);
            ProcessCrashLogging.OnUnobservedTaskException(null, args);
            Assert.True(args.Observed);
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
            var file = Assert.Single(Directory.GetFiles(directory, "dvrnext-*.log"));
            var text = File.ReadAllText(file);
            Assert.Contains("falha-appdomain", text); Assert.Contains("falha-ui", text); Assert.Contains("falha-tarefa", text);
            Assert.Contains("AppDomain", text); Assert.Contains("Dispatcher", text); Assert.Contains("tarefa não observada", text);
            Assert.DoesNotContain("segredo-app", text); Assert.DoesNotContain("segredo-ui", text); Assert.DoesNotContain("segredo-task", text);
            Assert.DoesNotContain("operador", text);
        }
        finally { AppLog.Attach(previous); await log.DisposeAsync(); }
    }

    [Fact]
    public async Task Health_monitor_emits_lines_periodically_until_disposed()
    {
        var directory = TempDirectory();
        var previous = AppLog.Current;
        var log = new FileLog(directory, new LogOptions());
        AppLog.Attach(log);
        try
        {
            var count = 0;
            var monitor = new HealthMonitor(TimeSpan.FromMilliseconds(40), () => $"Saúde-teste #{Interlocked.Increment(ref count)}");
            monitor.Start();
            await WaitUntilAsync(() => Volatile.Read(ref count) >= 2, 3000);
            monitor.Dispose();
            await Task.Delay(60);
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
            var file = Assert.Single(Directory.GetFiles(directory, "dvrnext-*.log"));
            var lines = Regex.Matches(File.ReadAllText(file), "Saúde-teste #").Count;
            Assert.True(lines >= 2);
            await Task.Delay(160);
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(lines, Regex.Matches(File.ReadAllText(file), "Saúde-teste #").Count);
        }
        finally { AppLog.Attach(previous); await log.DisposeAsync(); }
    }
}
