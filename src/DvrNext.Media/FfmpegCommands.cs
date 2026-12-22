namespace DvrNext.Media;

public static class FfmpegCommands
{
    public static string ScaleFilter(int maxWidth = 1280, int maxHeight = 720)
    {
        var width = Math.Clamp(maxWidth, 160, 8192);
        var height = Math.Clamp(maxHeight, 120, 8192);
        return $"scale=w='min({width},iw)':h='min({height},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";
    }

    public static List<string> Video(string url, bool hardwareDecode, bool playback, bool rtspInput = true, string? hardwareAccel = null, int maxWidth = 1280, int maxHeight = 720)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "info" };
        AddInputOptions(args, hardwareDecode, rtspInput, hardwareAccel);
        args.Add("-i"); args.Add(url);
        args.AddRange(new[] { "-an", "-sn", "-dn", "-vf", ScaleFilter(maxWidth, maxHeight), "-pix_fmt", "bgra", "-f", "rawvideo" });
        if (playback) args.AddRange(new[] { "-progress", "pipe:2", "-stats_period", "0.1" });
        else args.AddRange(new[] { "-stats_period", "0.5" });
        args.Add("pipe:1");
        return args;
    }

    public static List<string> ExportRemux(string url, string partialPath, int durationSeconds, string? metadataFilter, string aspect, bool rtspInput = true)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-nostats" };
        AddInputOptions(args, false, rtspInput);
        args.Add("-i"); args.Add(url);
        args.AddRange(new[] { "-map", "0:v:0", "-an", "-sn", "-dn", "-c:v", "copy", "-t", durationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        if (!string.IsNullOrEmpty(metadataFilter)) args.AddRange(new[] { "-bsf:v", metadataFilter });
        args.AddRange(new[] { "-aspect", aspect, "-movflags", "+faststart", "-f", "mp4", "-progress", "pipe:1", "-stats_period", "0.1", partialPath });
        return args;
    }

    private static void AddInputOptions(List<string> args, bool hardwareDecode, bool rtspInput, string? hardwareAccel = null)
    {
        if (rtspInput)
        {
            // -timeout é a opção do demuxer RTSP (microssegundos). -rw_timeout foi removida no FFmpeg 8
            // e provocava "Option rw_timeout not found" antes mesmo de conectar ao DVR.
            args.AddRange(new[] { "-rtsp_transport", "tcp", "-allowed_media_types", "video", "-timeout", "8000000", "-analyzeduration", "2000000", "-probesize", "1000000" });
        }
        args.AddRange(new[] { "-threads", "2" });
        if (hardwareDecode)
        {
            // Windows mantém o D3D11VA implícito; nas demais plataformas o chamador resolve o método
            // (HardwareAcceleration.Resolve) e o fallback para CPU é feito pelo RtspVideoPlayer.
            var method = hardwareAccel ?? (OperatingSystem.IsWindows() ? "d3d11va" : null);
            if (!string.IsNullOrWhiteSpace(method)) args.AddRange(new[] { "-hwaccel", method });
        }
    }

    /// <summary>Normaliza a proporção exibida para 16:9 sem recodificar, como o filtro aspect.rs do SIMNeo.</summary>
    public static (string? Filter, string Aspect, string Rational) AspectMetadata(string codecName, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new MediaException("Resolução inválida para exportação.");
        var numerator = (long)height * 16;
        var denominator = (long)width * 9;
        var divisor = Gcd(Math.Abs(numerator), Math.Abs(denominator));
        numerator /= divisor;
        denominator /= divisor;
        var rational = $"{numerator}/{denominator}";
        var filter = codecName.ToLowerInvariant() switch
        {
            "h264" => $"h264_metadata=sample_aspect_ratio={rational}",
            "hevc" => $"hevc_metadata=sample_aspect_ratio={rational}",
            _ => null,
        };
        return (filter, "16:9", rational);
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a == 0 ? 1 : a;
    }
}
