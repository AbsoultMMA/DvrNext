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
        AppOptions? options = null;
        try { options = AppOptions.Parse(args); } catch { }
        if (options is not null)
        {
            try
            {
                AppLog.Initialize(AppLog.DirectoryForDatabase(options.DatabasePath));
                ProcessCrashLogging.InstallProcessWide();
            }
            catch { }
            if (SupervisorPolicy.ShouldSupervise(options))
            {
                AppLog.Info($"Supervisor do DvrNext iniciado (pid {Environment.ProcessId}).");
                var exitCode = new SupervisorRunner(ProcessChild.ForCurrentApp(args)).RunAsync().GetAwaiter().GetResult();
                AppLog.Info($"Supervisor do DvrNext encerrado (código {exitCode}).");
                AppLog.Shutdown();
                return exitCode;
            }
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
