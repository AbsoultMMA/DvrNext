using System.Collections.Concurrent;
using System.Diagnostics;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>Uma forma de decodificar na GPU: método do FFmpeg e, no VAAPI, a placa e o driver da libva.</summary>
public sealed record HardwareChoice(string Method, string? Device = null, string? LibvaDriver = null);

/// <summary>
/// Escolhe a aceleração de decodificação do FFmpeg conforme a plataforma, tentando opções em ordem.
/// Windows: D3D11VA e depois DXVA2 (GPUs antigas). Linux: NVDEC e depois VAAPI em cada placa; nas Intel, também com
/// os drivers i965 (HD 2000 a 5000) e iHD (Broadwell em diante). A variável DVRNEXT_HWACCEL força um método ou desliga.
/// </summary>
public static class HardwareAcceleration
{
    private static readonly ConcurrentDictionary<string, IReadOnlyCollection<string>> ProbeCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string Path, HardwareChoice Choice), Lazy<string?>> DeviceCache = new();
    private static readonly ConcurrentDictionary<HardwareChoice, long> Rejected = new();
    private static readonly ConcurrentDictionary<HardwareChoice, bool> Proven = new();
    private static readonly TimeSpan RejectionTime = TimeSpan.FromMinutes(30);
    private static readonly string[] KnownMethods = ["d3d11va", "dxva2", "vaapi", "cuda", "qsv", "videotoolbox"];

    /// <summary>Método preferido para a configuração, sem testar o dispositivo.</summary>
    public static string? Resolve(string ffmpegPath, bool requested, string? configured = null) =>
        requested ? Choices(ffmpegPath, configured).FirstOrDefault()?.Method : null;

    /// <summary>Opções em ordem de preferência, ainda sem testar o dispositivo.</summary>
    public static IReadOnlyList<HardwareChoice> Choices(string ffmpegPath, string? configured = null)
    {
        configured ??= Environment.GetEnvironmentVariable("DVRNEXT_HWACCEL");
        var value = configured?.Trim().ToLowerInvariant();
        if (value is "none" or "cpu" or "off" or "0" or "false") return [];
        if (value is "nvdec" or "nvidia") return [new("cuda")];
        if (value is not (null or "" or "auto"))
        {
            if (!KnownMethods.Contains(value)) return [];
            if (value == "vaapi" && OperatingSystem.IsLinux() && VaapiChoices(RenderNodes(), LibvaOverride()) is { Count: > 0 } vaapi) return vaapi;
            return [new(value)];
        }
        if (OperatingSystem.IsWindows()) return [new("d3d11va"), new("dxva2")];

        // Automático: só oferece o que o FFmpeg suporta e que tem dispositivo.
        var methods = Probe(ffmpegPath);
        if (OperatingSystem.IsMacOS()) return methods.Contains("videotoolbox") ? [new("videotoolbox")] : [];
        if (!OperatingSystem.IsLinux()) return [];
        var result = new List<HardwareChoice>();
        if (methods.Contains("cuda") && HasAnyDevice("/dev/nvidia0", "/dev/nvidiactl")) result.Add(new("cuda"));
        if (methods.Contains("vaapi")) result.AddRange(VaapiChoices(RenderNodes(), LibvaOverride()));
        return result;
    }

    private static string? LibvaOverride() => Environment.GetEnvironmentVariable("LIBVA_DRIVER_NAME") is { Length: > 0 } driver ? driver : null;

    /// <summary>
    /// VAAPI em cada placa, com a Intel primeiro. Sem LIBVA_DRIVER_NAME definido pelo usuário, tenta a escolha da libva
    /// e depois força cada driver Intel: com os dois instalados, a libva pode parar no que não atende a GPU antiga.
    /// </summary>
    public static List<HardwareChoice> VaapiChoices(IEnumerable<(string Path, string Vendor)> nodes, string? libvaOverride)
    {
        const string intel = "0x8086", amd = "0x1002";
        var result = new List<HardwareChoice>();
        foreach (var (path, vendor) in nodes.OrderBy(n => n.Vendor switch { intel => 0, amd => 1, _ => 2 }).ThenBy(n => n.Path, StringComparer.Ordinal))
        {
            result.Add(new("vaapi", path));
            if (vendor != intel || libvaOverride is not null) continue;
            result.Add(new("vaapi", path, "i965"));
            result.Add(new("vaapi", path, "iHD"));
        }
        return result;
    }

    /// <summary>
    /// Opções que iniciam neste computador (testadas uma vez por execução), sem as que recusaram vídeo há pouco.
    /// Um método forçado pelo usuário é mantido mesmo se o teste falhar, para o erro aparecer nos registros.
    /// </summary>
    public static IReadOnlyList<HardwareChoice> WorkingChoices(string ffmpegPath, string? configured = null)
    {
        var all = Choices(ffmpegPath, configured);
        // Primeiro as opções sem driver forçado. Num computador em que o VAAPI padrão funciona, não vale esperar
        // o teste de um i965/iHD que seria descartado de qualquer forma logo abaixo.
        var primary = all.Where(c => c.LibvaDriver is null).ToList();
        var variants = all.Where(c => c.LibvaDriver is not null).ToList();
        // Cada teste abre um processo que quase só espera o driver; juntos, a primeira câmera aparece antes.
        if (primary.Count > 1) Parallel.ForEach(primary, c => DeviceError(ffmpegPath, c));
        var working = new HashSet<HardwareChoice>(primary.Where(c => DeviceError(ffmpegPath, c) is null && !IsRejected(c)));
        // Só testa os drivers forçados nas placas em que o padrão não funcionou (ou em todas, se nada funcionou).
        var failed = working.Count == 0
            ? variants
            : [.. variants.Where(c => primary.Any(p => p.Device == c.Device && DeviceError(ffmpegPath, p) is not null))];
        if (failed.Count > 1) Parallel.ForEach(failed, c => DeviceError(ffmpegPath, c));
        foreach (var choice in failed.Where(c => DeviceError(ffmpegPath, c) is null && !IsRejected(c))) working.Add(choice);
        if (working.Count == 0 && all.Count > 0 && (configured ?? Environment.GetEnvironmentVariable("DVRNEXT_HWACCEL"))?.Trim().ToLowerInvariant() is not (null or "" or "auto"))
            return [all[0]];
        // Se a libva já funciona sozinha numa placa, repetir com o driver forçado não acrescenta nada.
        return [.. all.Where(c => working.Contains(c) && (c.LibvaDriver is null || !working.Contains(c with { LibvaDriver = null })))];
    }

    /// <summary>A GPU não decodificou este vídeo. Pula a opção por um tempo, a menos que ela já tenha funcionado em outro.</summary>
    public static void ReportRejected(HardwareChoice choice, string reason)
    {
        if (Proven.ContainsKey(choice)) return;
        if (Rejected.TryAdd(choice, Stopwatch.GetTimestamp())) AppLog.Warn($"Aceleração {Label(choice)} não decodificou o vídeo ({reason}); tentando a próxima opção.");
    }

    public static void ReportWorking(HardwareChoice choice)
    {
        Rejected.TryRemove(choice, out _);
        if (Proven.TryAdd(choice, true)) AppLog.Info($"Aceleração de vídeo em uso: {Label(choice)}.");
    }

    private static bool IsRejected(HardwareChoice choice)
    {
        if (!Rejected.TryGetValue(choice, out var since)) return false;
        if (Stopwatch.GetElapsedTime(since) < RejectionTime) return true;
        Rejected.TryRemove(choice, out _);
        return false;
    }

    public static string Label(HardwareChoice choice)
    {
        var details = string.Join(", ", new[] { choice.Device, choice.LibvaDriver is null ? null : "driver " + choice.LibvaDriver }.Where(d => d is not null));
        return BackendLabel(choice.Method) + (details.Length > 0 ? $" ({details})" : "");
    }

    /// <summary>Resumo para a tela de Opções, com o que instalar quando falta driver no Linux.</summary>
    public static string Describe(string ffmpegPath)
    {
        var all = Choices(ffmpegPath);
        if (WorkingChoices(ffmpegPath) is [var first, ..]) return "Detectado neste computador: " + Label(first) + ".";
        if (!OperatingSystem.IsLinux()) return "Nenhuma aceleração disponível neste computador; o vídeo usa a CPU.";
        var nodes = RenderNodes();
        if (nodes.Count == 0) return "Nenhuma placa de vídeo com aceleração encontrada em /dev/dri; o vídeo usa a CPU.";
        if (all.Select(c => DeviceError(ffmpegPath, c)).Any(e => e?.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) == true))
            return "Sem permissão para usar a placa de vídeo; o vídeo usa a CPU. Adicione seu usuário ao grupo render e entre de novo na sessão.";
        return "A placa existe, mas nenhum driver VAAPI funcionou; o vídeo usa a CPU. Intel HD 2000 a 5000 (2ª a 4ª geração): instale i965-va-driver. Intel mais nova: intel-media-va-driver. AMD: mesa-va-drivers.";
    }

    /// <summary>Inicia só o dispositivo, sem vídeo. Devolve null se funcionou ou a última linha de erro.</summary>
    public static string? DeviceError(string ffmpegPath, HardwareChoice choice) =>
        DeviceCache.GetOrAdd((ffmpegPath, choice), static key => new Lazy<string?>(() => TestDevice(key.Path, key.Choice))).Value;

    private static string? TestDevice(string ffmpegPath, HardwareChoice choice)
    {
        try
        {
            var info = new ProcessStartInfo { FileName = ffmpegPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            ApplyEnvironment(info, choice);
            var device = $"{choice.Method}=dvr" + (choice.Device is { } path ? ":" + path : "");
            foreach (var argument in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-init_hw_device", device, "-f", "lavfi", "-i", "nullsrc=s=16x16", "-frames:v", "1", "-f", "null", "-" })
                info.ArgumentList.Add(argument);
            using var process = FfmpegProcess.Start(info);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(2000); } catch { }
                try { Task.WhenAll(stdout, stderr).Wait(TimeSpan.FromSeconds(2)); } catch { }
                return "o driver não respondeu em 5 s";
            }
            var error = stderr.GetAwaiter().GetResult().Trim();
            _ = stdout.GetAwaiter().GetResult();
            if (process.ExitCode == 0) return null;
            var summary = error.Length == 0 ? $"código {process.ExitCode}" : string.Join(" | ", error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(3));
            AppLog.Info($"Aceleração {Label(choice)} indisponível: {summary}");
            return summary;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Não foi possível testar a aceleração {Label(choice)}.", ex);
            return ex.Message;
        }
    }

    internal static void ApplyEnvironment(ProcessStartInfo info, HardwareChoice? choice)
    {
        if (choice?.LibvaDriver is { } driver) info.Environment["LIBVA_DRIVER_NAME"] = driver;
    }

    private static List<(string Path, string Vendor)> RenderNodes()
    {
        try
        {
            if (!Directory.Exists("/dev/dri")) return [];
            return [.. Directory.EnumerateFileSystemEntries("/dev/dri", "renderD*").Select(path => (path, Vendor(Path.GetFileName(path))))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }

        static string Vendor(string node)
        {
            try { return File.ReadAllText($"/sys/class/drm/{node}/device/vendor").Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
        }
    }
    public static string BackendLabel(string? hwaccel) => hwaccel switch
    {
        null or "" => "CPU",
        "d3d11va" => "GPU D3D11VA",
        "dxva2" => "GPU DXVA2",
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
                try { process.WaitForExit(2000); } catch { }
                try { Task.WhenAll(stdout, stderr).Wait(TimeSpan.FromSeconds(2)); } catch { }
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
}
