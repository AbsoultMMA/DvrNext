using DvrNext.Core;

namespace DvrNext.App;

public sealed record AppOptions(string DatabasePath, bool SmokeTest, string? ScreenshotPath, bool SkipRestore, string? Scenario = null, string? Theme = null, string? MigrateDatabase = null, (int Width, int Height)? WindowSize = null, int RtspPort = 554, bool TvMode = false)
{
    public static AppOptions Parse(string[] args)
    {
        var path = DvrNextPaths.DefaultDatabasePath();
        var smoke = false; var screenshot = (string?)null; var skipRestore = false; string? scenario = null; string? theme = null; string? migrate = null; (int Width, int Height)? windowSize = null; var rtspPort = 554; var tvMode = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--db":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o caminho após --db.");
                    path = args[++i];
                    break;
                case "--smoke-test": smoke = true; break;
                case "--tv": tvMode = true; break;
                case "--no-restore": skipRestore = true; break;
                case "--scenario":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o cenário após --scenario.");
                    scenario = args[++i];
                    break;
                case "--screenshot":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o arquivo após --screenshot.");
                    screenshot = Path.GetFullPath(args[++i]);
                    break;
                case "--theme":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o tema após --theme (system, light, dark ou sparxie).");
                    theme = args[++i].Trim().ToLowerInvariant();
                    if (theme is not ("system" or "light" or "dark" or "sparxie")) throw new ArgumentException("Tema inválido. Use system, light, dark ou sparxie.");
                    break;
                case "--migrate-db":
                case "--migrate-simneo":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe o arquivo simneo.db após --migrate-db.");
                    migrate = Path.GetFullPath(args[++i]);
                    break;
                case "--window-size":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe LARGURAxALTURA após --window-size (ex.: 1000x660).");
                    var size = args[++i].Trim().ToLowerInvariant().Split('x');
                    if (size.Length != 2 || !int.TryParse(size[0], out var width) || !int.TryParse(size[1], out var height) ||
                        width is < 320 or > 10000 || height is < 240 or > 10000)
                        throw new ArgumentException("Tamanho de janela inválido. Use LARGURAxALTURA, por exemplo 1000x660.");
                    windowSize = (width, height);
                    break;
                case "--rtsp-port":
                    if (i + 1 >= args.Length) throw new ArgumentException("Informe a porta RTSP após --rtsp-port (ex.: 8554).");
                    if (!int.TryParse(args[++i], out rtspPort) || rtspPort is < 1 or > 65535)
                        throw new ArgumentException("Porta RTSP inválida. Use um número entre 1 e 65535.");
                    break;
                default: throw new ArgumentException($"Argumento desconhecido: {args[i]}. Uso: DvrNext [--db caminho] [--theme system|light|dark|sparxie] [--smoke-test] [--screenshot arquivo.png]");
            }
        }
        return new AppOptions(Path.GetFullPath(path), smoke, screenshot, skipRestore, scenario, theme, migrate, windowSize, rtspPort, tvMode);
    }
}
