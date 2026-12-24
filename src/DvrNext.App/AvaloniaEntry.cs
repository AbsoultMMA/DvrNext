using Avalonia;

namespace DvrNext.App;

/// <summary>Entrada da interface. Fica num tipo separado para o supervisor não carregar o Avalonia.</summary>
internal static class AvaloniaEntry
{
    public static int Run(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
