using Avalonia.Threading;
using DvrNext.Core;

namespace DvrNext.App.Services;

/// <summary>Handler de exceções não tratadas da thread da interface. Só é usado depois de o Avalonia existir.</summary>
public static class CrashLogging
{
    private static int _uiInstalled;

    public static void InstallUi()
    {
        if (Interlocked.Exchange(ref _uiInstalled, 1) != 0) return;
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandled;
    }

    internal static void OnDispatcherUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e) => HandleUiException(e.Exception);

    internal static void HandleUiException(Exception exception) =>
        AppLog.Fatal("Exceção não tratada na thread da interface (Dispatcher).", exception);
}
