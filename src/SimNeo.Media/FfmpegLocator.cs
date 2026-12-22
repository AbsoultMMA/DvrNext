namespace SimNeo.Media;

public static class FfmpegLocator
{
    public static string FindFfmpeg() => Find("ffmpeg", "FFmpeg não encontrado. Coloque ffmpeg.exe na pasta ffmpeg ao lado do aplicativo ou defina SIMNEO_FFMPEG.");
    public static string FindFfprobe() => Find("ffprobe", "ffprobe não encontrado. Coloque ffprobe.exe na pasta ffmpeg ao lado do aplicativo ou defina SIMNEO_FFPROBE.");

    private static string Find(string name, string error)
    {
        var envName = name == "ffmpeg" ? "SIMNEO_FFMPEG" : "SIMNEO_FFPROBE";
        var env = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return Path.GetFullPath(env);
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var baseDirectory = AppContext.BaseDirectory;
        foreach (var candidate in new[] { Path.Combine(baseDirectory, "ffmpeg", file), Path.Combine(baseDirectory, file) })
        {
            if (File.Exists(candidate)) return candidate;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), file);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        throw new MediaException(error);
    }
}
