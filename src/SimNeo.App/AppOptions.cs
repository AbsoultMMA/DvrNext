using SimNeo.Core;

namespace SimNeo.App;

public sealed record AppOptions(string DatabasePath, bool SmokeTest, string? ScreenshotPath, bool SkipRestore, string? Scenario = null)
{
    public static AppOptions Parse(string[] args)
    {
        var path = SimNeoPaths.DefaultDatabasePath();
        var smoke = false; var screenshot = (string?)null; var skipRestore = false; string? scenario = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--db":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o caminho após --db.");
                    path = args[++i];
                    break;
                case "--smoke-test": smoke = true; break;
                case "--no-restore": skipRestore = true; break;
                case "--scenario":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o cenário após --scenario.");
                    scenario = args[++i];
                    break;
                case "--screenshot":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o arquivo após --screenshot.");
                    screenshot = Path.GetFullPath(args[++i]);
                    break;
                default: throw new ArgumentException($"Argumento desconhecido: {args[i]}. Uso: SimNeo.Avalonia [--db caminho] [--smoke-test] [--screenshot arquivo.png]");
            }
        }
        return new AppOptions(Path.GetFullPath(path), smoke, screenshot, skipRestore, scenario);
    }
}
