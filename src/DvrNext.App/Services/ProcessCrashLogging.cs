using DvrNext.Core;

namespace DvrNext.App.Services;

/// <summary>Handlers de erro fatal sem qualquer tipo do Avalonia; usados também pelo supervisor leve.</summary>
public static class ProcessCrashLogging
{
    private static int _installed;

    public static void InstallProcessWide()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0) return;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    internal static void OnAppDomainUnhandled(object? sender, UnhandledExceptionEventArgs e) =>
        HandleAppDomainException(e.ExceptionObject as Exception, e.IsTerminating);

    internal static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("Exceção de tarefa não observada.", e.Exception);
        e.SetObserved();
    }

    internal static void HandleAppDomainException(Exception? exception, bool terminating) =>
        AppLog.Fatal($"Exceção não tratada (AppDomain; encerrando={terminating}).", exception);
}
