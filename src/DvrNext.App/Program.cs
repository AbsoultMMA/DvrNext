using System.Runtime.InteropServices;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App;

internal sealed class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var updating = args.Length > 0 && args[0] == UpdateApplier.Argument;
        AppOptions? options = null;
        try { options = AppOptions.Parse(updating ? args[Math.Min(5, args.Length)..] : args); } catch { }
        if (options is not null)
        {
            try
            {
                AppLog.Initialize(AppLog.DirectoryForDatabase(options.DatabasePath));
                ProcessCrashLogging.InstallProcessWide();
            }
            catch { }
            if (!updating && SupervisorPolicy.ShouldSupervise(options))
            {
                AppLog.Info($"Supervisor do DvrNext iniciado (pid {Environment.ProcessId}).");
                var exitCode = new SupervisorRunner(ProcessChild.ForCurrentApp(args)).RunAsync().GetAwaiter().GetResult();
                AppLog.Info($"Supervisor do DvrNext encerrado (código {exitCode}).");
                AppLog.Shutdown();
                return exitCode;
            }
        }
        if (updating)
        {
            var result = UpdateApplier.Run(args);
            AppLog.Shutdown();
            return result;
        }
        MediaThreads.Reserve();
        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "";
        AppLog.Info($"DvrNext {version} iniciado (pid {Environment.ProcessId}, SO {RuntimeInformation.OSDescription}).");
        int code;
        try { code = AvaloniaEntry.Run(args); }
        catch (Exception ex)
        {
            AppLog.Fatal("Falha fatal ao iniciar a interface do DvrNext.", ex);
            throw;
        }
        AppLog.Info($"DvrNext encerrado (código {code}).");
        AppLog.Shutdown();
        return code;
    }

}
