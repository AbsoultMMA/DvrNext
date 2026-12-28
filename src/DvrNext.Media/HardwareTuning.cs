using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>Onde o quadro decodificado pela placa é tratado antes de vir para a memória comum.</summary>
public enum GpuFrameMode
{
    /// <summary>O FFmpeg copia todos os quadros inteiros e o resto acontece no processador. Funciona sempre.</summary>
    None,
    /// <summary>Descarta na placa os quadros além do limite e só copia os que serão mostrados.</summary>
    Drop,
    /// <summary>Também reduz a imagem na placa; só a imagem pequena é copiada.</summary>
    Scale,
}

/// <summary>Testes curtos que decidem o que compensa fazer na placa deste computador.</summary>
public static partial class HardwareTuning
{
    private const int CheckWidth = 64, CheckHeight = 36;
    private static readonly ConcurrentDictionary<(string Path, HardwareChoice Choice), Lazy<bool>> ScaleCache = new();
    private static readonly ConcurrentDictionary<(HardwareChoice Choice, GpuFrameMode Mode), bool> Failed = new();

    /// <summary>Melhor modo para este vídeo. Reduzir na placa só compensa quando a origem é grande.</summary>
    public static GpuFrameMode ModeFor(string ffmpegPath, HardwareChoice choice, bool large, int maxFps)
    {
        if (large && choice.Method is ("vaapi" or "cuda") && !Failed.ContainsKey((choice, GpuFrameMode.Scale)) && ScaleWorks(ffmpegPath, choice)) return GpuFrameMode.Scale;
        return maxFps > 0 && choice.Method is ("vaapi" or "d3d11va") && !Failed.ContainsKey((choice, GpuFrameMode.Drop)) ? GpuFrameMode.Drop : GpuFrameMode.None;
    }

    /// <summary>O vídeo não abriu neste modo; o app volta ao jeito comum e não insiste até ser reaberto.</summary>
    public static void ReportFailed(HardwareChoice choice, GpuFrameMode mode, string reason)
    {
        if (Failed.TryAdd((choice, mode), true)) AppLog.Warn($"{HardwareAcceleration.Label(choice)}: tratar o quadro na placa ({mode}) falhou ({reason}); voltando ao modo comum.");
    }

    /// <summary>Reduz uma imagem conhecida na placa e compara com a feita no processador: driver com defeito pode devolver tela verde sem erro.</summary>
    public static bool ScaleWorks(string ffmpegPath, HardwareChoice choice) =>
        ScaleCache.GetOrAdd((ffmpegPath, choice), static key => new Lazy<bool>(() =>
        {
            try
            {
                var (code, output, error) = Run(key.Path, key.Choice, ScaleCheck(key.Choice), 20000);
                var works = code == 0 && SameImage(output);
                AppLog.Info($"Reduzir a imagem na placa, {HardwareAcceleration.Label(key.Choice)}: {(works ? "funciona" : code == 0 ? "imagem errada" : "indisponível: " + error.Split('\n')[0].Trim())}.");
                return works;
            }
            catch (Exception ex) { AppLog.Warn("Não foi possível testar a redução na placa.", ex); return false; }
        })).Value;

    internal static List<string> ScaleCheck(HardwareChoice choice) =>
    [
        "-hide_banner", "-nostdin", "-loglevel", "error", "-init_hw_device", FfmpegCommands.DeviceSpec(choice.Method, choice.Device), "-filter_hw_device", "dvr",
        "-filter_complex",
        $"testsrc2=s=1280x720,format=nv12,split[a][b];[a]hwupload,{FfmpegCommands.GpuScaleFilter(choice.Method, 640, 360)},scale={CheckWidth}:{CheckHeight}:flags=area,format=gray[x];" +
        $"[b]scale=640:360:flags=area,scale={CheckWidth}:{CheckHeight}:flags=area,format=gray[y];[x][y]vstack",
        "-frames:v", "1", "-f", "rawvideo", "pipe:1",
    ];

    /// <summary>A primeira metade veio da placa e a segunda do processador.</summary>
    internal static bool SameImage(byte[] both)
    {
        const int size = CheckWidth * CheckHeight;
        if (both.Length != size * 2) return false;
        long difference = 0;
        for (var i = 0; i < size; i++) difference += Math.Abs(both[i] - both[size + i]);
        return difference / (double)size < 10;
    }

    // ---------- Vídeo pequeno: placa ou processador? ----------

    /// <summary>Identifica placa, driver e FFmpeg, para a medição guardada valer só enquanto nada mudar.</summary>
    public static string? SmallVideoSignature(string ffmpegPath)
    {
        if (Environment.GetEnvironmentVariable("DVRNEXT_HWACCEL")?.Trim().ToLowerInvariant() is not (null or "" or "auto")) return null;
        if (HardwareAcceleration.WorkingChoices(ffmpegPath) is not [var choice, ..]) return null;
        var size = File.Exists(ffmpegPath) ? new FileInfo(ffmpegPath).Length : 0;
        return $"1;{HardwareAcceleration.Label(choice)};{size}";
    }

    /// <summary>
    /// Decodifica o mesmo vídeo pequeno dos dois jeitos e compara o tempo de processador. Na placa há o custo de trazer
    /// cada quadro de volta, que num vídeo pequeno pode passar do custo de decodificar. Devolve null se não deu para medir.
    /// </summary>
    public static bool? CpuIsLighterForSmallVideo(string ffmpegPath)
    {
        if (HardwareAcceleration.WorkingChoices(ffmpegPath) is not [var choice, ..]) return null;
        var directory = Directory.CreateTempSubdirectory("dvrnext-medida-").FullName;
        try
        {
            var sample = Path.Combine(directory, "amostra.mp4");
            if (!new[] { "libopenh264", "libx264" }.Any(encoder => Run(ffmpegPath, null,
                ["-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=704x480:r=25,noise=alls=10:allf=t", "-frames:v", "300",
                    "-pix_fmt", "yuv420p", "-c:v", encoder, "-b:v", "600k", "-g", "50", sample], 60000).Code == 0)) return null;
            double cpu = double.MaxValue, gpu = double.MaxValue;
            for (var round = 0; round < 2; round++)
            {
                if (Cost(null) is not { } c || Cost(choice) is not { } g) return null;
                cpu = Math.Min(cpu, c); gpu = Math.Min(gpu, g);
            }
            AppLog.Info(string.Create(CultureInfo.InvariantCulture, $"Vídeo pequeno: {cpu:0.00} ms por quadro no processador e {gpu:0.00} ms com {HardwareAcceleration.Label(choice)}."));
            return cpu < gpu * 0.9;

            // Desconta a abertura (iniciar o driver), que só acontece uma vez.
            double? Cost(HardwareChoice? with) => Time(with, 290) is { } many && Time(with, 10) is { } few ? Math.Max(0, many - few) / 280 : null;
            double? Time(HardwareChoice? with, int frames)
            {
                var args = FfmpegCommands.Video(sample, with is not null, playback: false, rtspInput: false, with?.Method, 640, 360, with?.Device);
                args.InsertRange(args.Count - 1, ["-frames:v", frames.ToString(CultureInfo.InvariantCulture), "-benchmark"]);
                args[^1] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
                args.Insert(0, "-y");
                var result = Run(ffmpegPath, with, args, 60000);
                return result.Code == 0 ? ParseCpuTime(result.Error) : null;
            }
        }
        catch (Exception ex) { AppLog.Warn("Não foi possível comparar placa e processador.", ex); return null; }
        finally { try { Directory.Delete(directory, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Tempo de processador em ms da linha "bench: utime=0.1s stime=0.0s rtime=0.2s".</summary>
    internal static double? ParseCpuTime(string log) =>
        BenchLine().Match(log) is { Success: true } match
            ? 1000 * (double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) + double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)) : null;

    [GeneratedRegex(@"utime=\s*([\d.]+)s\s+stime=\s*([\d.]+)s")]
    private static partial Regex BenchLine();

    private static (int Code, byte[] Output, string Error) Run(string ffmpegPath, HardwareChoice? choice, IEnumerable<string> args, int timeoutMs)
    {
        var info = new ProcessStartInfo { FileName = ffmpegPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        HardwareAcceleration.ApplyEnvironment(info, choice);
        foreach (var argument in args) info.ArgumentList.Add(argument);
        using var process = FfmpegProcess.Start(info);
        var error = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { process.WaitForExit(2000); } catch { }
            try { copy.Wait(TimeSpan.FromSeconds(2)); } catch { }
            try { error.Wait(TimeSpan.FromSeconds(2)); } catch { }
            return (-1, [], "o FFmpeg não respondeu a tempo");
        }
        copy.GetAwaiter().GetResult();
        return (process.ExitCode, output.ToArray(), error.GetAwaiter().GetResult());
    }
}
