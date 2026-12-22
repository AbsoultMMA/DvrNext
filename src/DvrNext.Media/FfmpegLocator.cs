namespace DvrNext.Media;

public static class FfmpegLocator
{
    public static string FindFfmpeg() => Find("ffmpeg", "FFmpeg não encontrado. Defina DVRNEXT_FFMPEG, instale o ffmpeg no PATH ou coloque o executável na pasta ffmpeg ao lado do aplicativo.");
    public static string FindFfprobe() => Find("ffprobe", "ffprobe não encontrado. Defina DVRNEXT_FFPROBE, instale o ffmpeg no PATH ou coloque o executável na pasta ffmpeg ao lado do aplicativo.");

    private static string Find(string name, string error)
    {
        var envName = name == "ffmpeg" ? "DVRNEXT_FFMPEG" : "DVRNEXT_FFPROBE";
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
