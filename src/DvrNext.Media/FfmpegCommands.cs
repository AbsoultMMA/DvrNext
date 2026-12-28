namespace DvrNext.Media;

/// <summary>Parte de um arquivo gravado: pula os primeiros segundos, toca até Length (0 = até o fim) e na velocidade pedida.</summary>
public sealed record FileWindow(double Skip, double Length = 0, int Speed = 1);

public static class FfmpegCommands
{
    public static string ScaleFilter(int maxWidth = 1280, int maxHeight = 720)
    {
        var width = Math.Clamp(maxWidth, 160, 8192);
        var height = Math.Clamp(maxHeight, 120, 8192);
        return $"scale=w='min({width},iw)':h='min({height},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=area";
    }

    /// <summary>Reduz a imagem na placa e só então a traz para a memória comum.</summary>
    internal static string GpuScaleFilter(string method, int maxWidth, int maxHeight)
    {
        var size = $"w='min({Math.Clamp(maxWidth, 160, 8192)},iw)':h='min({Math.Clamp(maxHeight, 120, 8192)},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:format=nv12";
        return (method == "vaapi" ? "scale_vaapi=" + size + ":mode=fast" : "scale_cuda=" + size) + ",hwdownload,format=nv12";
    }

    internal static string DeviceSpec(string method, string? device) => $"{method}=dvr" + (string.IsNullOrWhiteSpace(device) ? "" : ":" + device);

    public static List<string> Video(string url, bool hardwareDecode, bool playback, bool rtspInput = true, string? hardwareAccel = null, int maxWidth = 1280, int maxHeight = 720, string? hardwareDevice = null, int maxFps = 0, GpuFrameMode gpuFrames = GpuFrameMode.None, bool nv12 = false, bool skipLoopFilter = false, FileWindow? file = null)
    {
        // Com GPU, o nível verbose informa o formato do quadro: é a única forma de saber se o FFmpeg caiu para a CPU.
        var usesGpu = hardwareDecode && !string.IsNullOrWhiteSpace(hardwareAccel);
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", usesGpu ? "verbose" : "info" };
        // A taxa de quadros vem do próprio vídeo; medi-la antes de abrir atrasava a primeira imagem em mais de um segundo.
        if (rtspInput && !playback) args.AddRange(new[] { "-fpsprobesize", "0" });
        // Pesa menos no processador e deixa a imagem um pouco menos lisa; só para câmera pequena no modo leve.
        if (skipLoopFilter) args.AddRange(new[] { "-skip_loop_filter", "all" });
        if (!usesGpu) gpuFrames = GpuFrameMode.None;
        if (gpuFrames == GpuFrameMode.Scale) args.AddRange(new[] { "-init_hw_device", DeviceSpec(hardwareAccel!, hardwareDevice), "-filter_hw_device", "dvr" });
        AddInputOptions(args, hardwareDecode, rtspInput, hardwareAccel, gpuFrames == GpuFrameMode.Scale ? "dvr" : hardwareDevice);
        // Mantém o quadro na placa para os filtros abaixo.
        if (gpuFrames != GpuFrameMode.None) args.AddRange(new[] { "-hwaccel_output_format", hardwareAccel == "d3d11va" ? "d3d11" : hardwareAccel! });
        // Ao vivo de um servidor DvrNext: não há como voltar no arquivo, e a análise curta mostra a imagem antes.
        if (!rtspInput && !playback && url.StartsWith("http://", StringComparison.Ordinal)) args.AddRange(new[] { "-seekable", "0", "-analyzeduration", "1000000", "-probesize", "1000000" });
        if (file is not null)
        {
            // Muito rápido, só os quadros completos: decodificar todos pesaria demais e a tela nem conseguiria mostrar.
            if (file.Speed >= 8) args.AddRange(new[] { "-skip_frame", "nokey" });
            if (file.Skip > 0) args.AddRange(new[] { "-ss", file.Skip.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) });
            if (file.Length > 0) args.AddRange(new[] { "-t", file.Length.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) });
        }
        args.Add("-i"); args.Add(url);
        // O select só descarta quadros; o filtro fps repetiria quadros de câmera mais lenta que o limite.
        var filter = maxFps > 0 ? $"select='isnan(prev_selected_t)+gt(floor(t*{maxFps}),floor(prev_selected_t*{maxFps}))'," : "";
        var videoFilter = filter + gpuFrames switch
        {
            // Se a placa não decodificar o formato (H.265 em GPU antiga), o quadro chega do processador e o hwupload o envia; se já está nela, ele só passa.
            GpuFrameMode.Scale => $"format=nv12|{hardwareAccel},hwupload,{GpuScaleFilter(hardwareAccel!, maxWidth, maxHeight)}",
            GpuFrameMode.Drop => "hwdownload,format=nv12|p010le," + ScaleFilter(maxWidth, maxHeight),
            _ => ScaleFilter(maxWidth, maxHeight),
        };
        // A reprodução liga cada quadro ao próprio PTS para o relógio não adiantar sobre a imagem exibida.
        // Sem a soma de verificação, que percorria a imagem inteira e pesava em PC antigo.
        if (playback) videoFilter += ",showinfo=checksum=0";
        args.AddRange(new[] { "-an", "-sn", "-dn", "-vf", videoFilter });
        // Entrega só os quadros que chegaram. Ao vivo, sem a taxa medida, o FFmpeg repetiria quadros sem parar; na reprodução,
        // cada quadro repetido desencontraria a contagem do showinfo e o relógio andaria errado.
        args.AddRange(new[] { "-fps_mode", "passthrough" });
        args.AddRange(new[] { "-pix_fmt", nv12 ? "nv12" : "bgra", "-f", "rawvideo" });
        if (playback) args.AddRange(new[] { "-progress", "pipe:2", "-stats_period", "0.1" });
        else args.AddRange(new[] { "-stats_period", "0.5" });
        args.Add("pipe:1");
        return args;
    }

    public static List<string> ExportRemux(string url, string partialPath, int durationSeconds, string? metadataFilter, string? aspect, bool rtspInput = true)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-nostats" };
        AddInputOptions(args, false, rtspInput);
        args.Add("-i"); args.Add(url);
        args.AddRange(new[] { "-map", "0:v:0", "-an", "-sn", "-dn", "-c:v", "copy", "-t", durationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        if (!string.IsNullOrEmpty(metadataFilter)) args.AddRange(new[] { "-bsf:v", metadataFilter });
        if (!string.IsNullOrEmpty(aspect)) args.AddRange(new[] { "-aspect", aspect });
        args.AddRange(new[] { "-movflags", "+faststart", "-f", "mp4", "-progress", "pipe:1", "-stats_period", "0.1", partialPath });
        return args;
    }

    /// <summary>
    /// Gravação contínua sem recodificar. O MP4 é fragmentado e cada fragmento vai logo para o disco (flush_packets no
    /// segmento), então o arquivo abre mesmo se o processo for morto. Sem -nostdin: "q" encerra com o arquivo fechado.
    /// </summary>
    public static List<string> RecordSegments(string url, string pattern, int segmentSeconds, bool rtspInput = true, bool live = false)
    {
        var args = new List<string> { "-hide_banner", "-y", "-loglevel", "warning", "-nostats" };
        AddInputOptions(args, false, rtspInput);
        args.Add("-i"); args.Add(url);
        args.AddRange(new[] { "-map", "0:v:0", "-an", "-sn", "-dn", "-c:v", "copy",
            "-f", "segment", "-segment_time", segmentSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-segment_format", "mp4", "-segment_format_options", "movflags=+frag_keyframe+empty_moov+default_base_moof:flush_packets=1",
            // 0,25 s: o primeiro andamento chega em ~1,2 s em vez de ~2,2 s (medido no DVR sintético),
            // então a gravação aparece como "Gravando" cerca de 1 s mais cedo.
            "-reset_timestamps", "1", "-strftime", "1", "-progress", live ? "pipe:2" : "pipe:1", "-stats_period", "0.25", pattern });
        // Segunda saída da mesma conexão: o vídeo ao vivo das TVs. O andamento passa para a saída de erros.
        if (live) args.AddRange(LiveOutput);
        return args;
    }

    /// <summary>Junta a lista de arquivos num MP4 comum, que abre em qualquer programa e pode ser enviado por mensagem.</summary>
    public static List<string> JoinClip(string list, string output) =>
        ["-hide_banner", "-nostdin", "-y", "-loglevel", "warning", "-f", "concat", "-safe", "0", "-i", list, "-map", "0:v:0", "-an", "-c:v", "copy", "-movflags", "+faststart", "-f", "mp4", output];

    /// <summary>Quadros cinza pequenos para achar movimento. Sem o filtro de suavização do H.264, que não faz falta aqui e pesa.</summary>
    public static List<string> MotionFrames(string file, int width, int height, int rate) =>
        ["-hide_banner", "-nostdin", "-loglevel", "error", "-threads", "1", "-skip_loop_filter", "all", "-i", file, "-map", "0:v:0", "-an",
            "-vf", $"fps={rate}:start_time=0,scale={width}:{height}:flags=area,format=gray", "-f", "rawvideo", "pipe:1"];

    /// <summary>Vídeo ao vivo (MP4 pela entrada) em quadros cinza pequenos, até 5 por segundo, para notar movimento na hora.</summary>
    public static List<string> LiveMotion() =>
    [
        "-hide_banner", "-loglevel", "error", "-nostats", "-fflags", "nobuffer", "-flags", "low_delay", "-analyzeduration", "0", "-threads", "1", "-skip_loop_filter", "all", "-f", "mp4", "-i", "pipe:0",
        "-an", "-vf", $"select='isnan(prev_selected_t)+gte(t-prev_selected_t,0.19)',scale={Recording.MotionDetector.Width}:{Recording.MotionDetector.Height}:flags=area,format=gray",
        "-fps_mode", "passthrough", "-flush_packets", "1", "-f", "rawvideo", "pipe:1",
    ];

    private static readonly string[] LiveOutput = ["-map", "0:v:0", "-an", "-sn", "-dn", "-c:v", "copy", "-f", "mp4",
        "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-frag_duration", "200000", "-flush_packets", "1", "pipe:1"];

    /// <summary>Vídeo ao vivo (MP4 pela entrada) em fotos JPEG, até 10 por segundo e 960 de largura. Só descarta quadros, nunca repete.</summary>
    public static List<string> LiveImages() =>
    [
        "-hide_banner", "-loglevel", "error", "-nostats", "-fflags", "nobuffer", "-flags", "low_delay", "-analyzeduration", "0", "-threads", "1", "-f", "mp4", "-i", "pipe:0",
        "-an", "-vf", "select='isnan(prev_selected_t)+gte(t-prev_selected_t,0.095)',scale='min(960,iw)':-2", "-fps_mode", "passthrough",
        "-c:v", "mjpeg", "-threads", "1", "-pix_fmt", "yuvj420p", "-q:v", "6", "-flush_packets", "1", "-f", "image2pipe", "pipe:1",
    ];

    /// <summary>Ao vivo para o navegador: mesma imagem do DVR em MP4 fragmentado curto, sem recodificar.</summary>
    public static List<string> LiveFragments(string url, bool rtspInput = true)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "warning", "-nostats" };
        AddInputOptions(args, false, rtspInput);
        args.Add("-i"); args.Add(url);
        args.AddRange(LiveOutput);
        return args;
    }

    private static void AddInputOptions(List<string> args, bool hardwareDecode, bool rtspInput, string? hardwareAccel = null, string? hardwareDevice = null)
    {
        if (rtspInput)
        {
            // -timeout é a opção do demuxer RTSP (microssegundos). -rw_timeout foi removida no FFmpeg 8
            // e provocava "Option rw_timeout not found" antes mesmo de conectar ao DVR.
            // 0,5 s/500 KB de sondagem bastam para H.264/H.265 e iniciam a gravação/ao vivo uns 2 s mais rápido
            // que os 2 s/1 MB anteriores (medido no DVR sintético: 1,2 s contra 3,45 s até o primeiro quadro).
            args.AddRange(new[] { "-rtsp_transport", "tcp", "-allowed_media_types", "video", "-timeout", "8000000", "-analyzeduration", "500000", "-probesize", "500000" });
        }
        args.AddRange(new[] { "-threads", "2" });
        if (hardwareDecode)
        {
            // O método é escolhido exclusivamente por HardwareAcceleration.Resolve; null significa CPU.
            var method = hardwareAccel;
            if (!string.IsNullOrWhiteSpace(method))
            {
                // Muitos DVRs marcam o substream como Baseline puro, que os drivers recusam embora saibam decodificar.
                args.AddRange(new[] { "-hwaccel", method, "-hwaccel_flags", "+allow_profile_mismatch" });
                if (!string.IsNullOrWhiteSpace(hardwareDevice)) args.AddRange(new[] { "-hwaccel_device", hardwareDevice });
            }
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
