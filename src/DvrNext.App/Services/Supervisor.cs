using System.Diagnostics;
using System.Reflection;
using DvrNext.Core;

namespace DvrNext.App.Services;

public sealed class SupervisorSettings
{
    public const int DefaultMaxRestarts = 5;
    public static readonly TimeSpan DefaultRestartDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);

    public TimeSpan RestartDelay { get; init; } = DefaultRestartDelay;
    public TimeSpan Window { get; init; } = DefaultWindow;
    public int MaxRestarts { get; init; } = DefaultMaxRestarts;
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;
    public Func<TimeSpan, CancellationToken, Task> DelayAsync { get; init; } = static (delay, ct) => Task.Delay(delay, ct);
}

public interface ISupervisedChild
{
    Task<int> RunOnceAsync(CancellationToken ct = default);
}

/// <summary>Executa o app filho uma vez por tentativa e devolve o código de saída real.</summary>
public sealed class ProcessChild : ISupervisedChild
{
    private readonly string _fileName;
    private readonly IReadOnlyList<string> _arguments;
    private readonly bool _markSupervised;

    public ProcessChild(string fileName, IReadOnlyList<string>? arguments = null, bool markSupervised = false)
    {
        _fileName = fileName;
        _arguments = arguments ?? [];
        _markSupervised = markSupervised;
    }

    public static ProcessChild ForCurrentApp(IReadOnlyList<string> args)
    {
        var processPath = Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0];
        var name = Path.GetFileNameWithoutExtension(processPath);
        if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var apphost = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DvrNext.exe" : "DvrNext");
            if (File.Exists(apphost)) return new ProcessChild(apphost, args.ToArray(), markSupervised: true);
            var dll = Assembly.GetExecutingAssembly().Location;
            return new ProcessChild(processPath, [dll, .. args], markSupervised: true);
        }
        return new ProcessChild(processPath, args.ToArray(), markSupervised: true);
    }

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        var info = new ProcessStartInfo { FileName = _fileName, UseShellExecute = false };
        foreach (var argument in _arguments) info.ArgumentList.Add(argument);
        if (_markSupervised) { info.Environment[SupervisorPolicy.ChildVariable] = "1"; info.Environment[SupervisorPolicy.ParentVariable] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Não foi possível iniciar o aplicativo filho do supervisor.");
        using var registration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return process.ExitCode;
    }
}

/// <summary>Reabre o filho após saída diferente de zero, respeitando o limite dentro da janela.</summary>
public sealed class SupervisorRunner
{
    private readonly ISupervisedChild _child;
    private readonly SupervisorSettings _settings;

    public SupervisorRunner(ISupervisedChild child, SupervisorSettings? settings = null)
    {
        _child = child;
        _settings = settings ?? new SupervisorSettings();
    }

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var restarts = new Queue<DateTimeOffset>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int exitCode;
            try { exitCode = await _child.RunOnceAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                AppLog.Error("Supervisor: falha ao iniciar ou aguardar o aplicativo filho.", ex);
                exitCode = 1;
            }
            AppLog.Info($"Supervisor: aplicativo filho encerrou com código {exitCode}.");
            if (exitCode == 0) return 0;
            var now = _settings.Clock();
            while (restarts.Count > 0 && now - restarts.Peek() >= _settings.Window) restarts.Dequeue();
            if (restarts.Count >= _settings.MaxRestarts)
            {
                AppLog.Error($"Supervisor: limite de {_settings.MaxRestarts} reaberturas em {_settings.Window.TotalMinutes:0.##} min atingido; o aplicativo não será reaberto.");
                return exitCode;
            }
            AppLog.Warn($"Supervisor: reabrindo o aplicativo após {_settings.RestartDelay.TotalSeconds:0.###} s ({restarts.Count + 1}/{_settings.MaxRestarts} reaberturas na janela).");
            await _settings.DelayAsync(_settings.RestartDelay, ct).ConfigureAwait(false);
            restarts.Enqueue(_settings.Clock());
        }
    }
}

public static class SupervisorPolicy
{
    public const string ChildVariable = "DVRNEXT_SUPERVISED_CHILD";
    /// <summary>Processo do supervisor, que a atualização também precisa esperar fechar.</summary>
    public const string ParentVariable = "DVRNEXT_SUPERVISOR_PID";

    /// <summary>Decide antes do Avalonia: nunca em automação, nunca no filho e somente com a preferência ligada.</summary>
    public static bool ShouldSupervise(AppOptions options)
    {
        if (options.SmokeTest || options.ScreenshotPath is not null) return false;
        if (Environment.GetEnvironmentVariable(ChildVariable) == "1") return false;
        return DvrNextStore.TryReadPreferences(options.DatabasePath)?.AutoReopen == true;
    }
}
