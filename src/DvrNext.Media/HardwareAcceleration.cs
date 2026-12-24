using System.Collections.Concurrent;
using System.Diagnostics;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>
/// Escolhe a aceleração de decodificação do FFmpeg conforme a plataforma.
/// No Windows usa D3D11VA (como no SIMNeo); no Linux detecta VAAPI/CUDA/QSV e permite
/// forçar/desligar com a variável de ambiente DVRNEXT_HWACCEL (auto, vaapi, cuda, qsv, none).
/// </summary>
public static class HardwareAcceleration
{
    private static readonly ConcurrentDictionary<string, IReadOnlyCollection<string>> ProbeCache = new(StringComparer.Ordinal);
    private static readonly string[] KnownMethods = ["d3d11va", "vaapi", "cuda", "qsv", "videotoolbox"];

    public static string? Resolve(string ffmpegPath, bool requested, string? configured = null)
    {
        if (!requested) return null;
        configured ??= Environment.GetEnvironmentVariable("DVRNEXT_HWACCEL");
        var value = configured?.Trim().ToLowerInvariant();
        if (value is "none" or "cpu" or "off" or "0" or "false") return null;
        if (value == "nvdec" || value == "nvidia") return "cuda";
        if (value is not (null or "" or "auto")) return KnownMethods.Contains(value) ? value : null;
        // No Windows o padrão (auto/vazio) é D3D11VA; uma configuração explícita acima é respeitada.
        if (OperatingSystem.IsWindows()) return "d3d11va";

        // Automático: só liga se o FFmpeg suportar e o dispositivo existir.
        if (OperatingSystem.IsMacOS())
            return Probe(ffmpegPath).Contains("videotoolbox", StringComparer.OrdinalIgnoreCase) ? "videotoolbox" : null;
        if (!OperatingSystem.IsLinux()) return null;
        var methods = Probe(ffmpegPath);
        if (methods.Contains("cuda", StringComparer.OrdinalIgnoreCase) && HasAnyDevice("/dev/nvidia0", "/dev/nvidiactl")) return "cuda";
        if (methods.Contains("vaapi", StringComparer.OrdinalIgnoreCase) && HasDriRenderNode()) return "vaapi";
        return null;
    }

    public static string BackendLabel(string? hwaccel) => hwaccel switch
    {
        null or "" => "CPU",
        "d3d11va" => "GPU D3D11VA",
        "vaapi" => "GPU VAAPI",
        "cuda" => "GPU NVDEC",
        "qsv" => "GPU QSV",
        "videotoolbox" => "GPU VideoToolbox",
        _ => "GPU " + hwaccel.ToUpperInvariant(),
    };

    /// <summary>Lista os métodos de aceleração suportados pelo binário do FFmpeg (com cache por caminho).</summary>
    public static IReadOnlyCollection<string> Probe(string ffmpegPath)
    {
        string fullPath;
        try { fullPath = Path.GetFullPath(ffmpegPath); } catch { return []; }
        return ProbeCache.GetOrAdd(fullPath, static path => RunProbe(path));
    }

    public static IReadOnlyCollection<string> ParseHwaccels(string output)
    {
        var result = new List<string>();
        var inList = false;
        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("Hardware acceleration methods:", StringComparison.OrdinalIgnoreCase)) { inList = true; continue; }
            if (!inList) continue;
            if (line.Contains(':')) break;
            result.Add(line.ToLowerInvariant());
        }
        return result;
    }

    private static IReadOnlyCollection<string> RunProbe(string ffmpegPath)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("-hide_banner");
            info.ArgumentList.Add("-hwaccels");
            using var process = FfmpegProcess.Start(info);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(4000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return [];
            }
            return ParseHwaccels(stdout.GetAwaiter().GetResult() + "\n" + stderr.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            AppLog.Warn("Não foi possível consultar os métodos de aceleração do FFmpeg.", ex);
            return [];
        }
    }

    private static bool HasAnyDevice(params string[] paths) => paths.Any(p => File.Exists(p) || Directory.Exists(p));

    private static bool HasDriRenderNode()
    {
        try { return Directory.Exists("/dev/dri") && Directory.EnumerateFileSystemEntries("/dev/dri", "renderD*").Any(); }
        catch { return false; }
    }
}
