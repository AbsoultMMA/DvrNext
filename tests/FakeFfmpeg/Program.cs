using System.Text;
using System.Text.RegularExpressions;

// Processo de teste que imita o comportamento de saída do FFmpeg para o player.
// O modo é escolhido pelo sufixo do nome do executável copiado pelo teste (fake-ffmpeg-<modo>).
var processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "FakeFfmpeg");
var mode = processName.StartsWith("fake-ffmpeg-", StringComparison.OrdinalIgnoreCase) ? processName["fake-ffmpeg-".Length..].ToLowerInvariant() : "live";
var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
// Sondagem de métodos de aceleração: não é uma conexão e não deve gerar log nem ficar presa gerando quadros.
if (cliArgs.Contains("-hwaccels")) { Console.WriteLine("Hardware acceleration methods:"); return 0; }
// Teste de dispositivo de GPU: não é uma conexão, então responde sem registrar nada.
if (cliArgs.Contains("-init_hw_device") && cliArgs.Contains("lavfi")) return 0;
// Vídeo de amostra para comparar placa e processador: não gera, então não há medição.
if (cliArgs.Contains("lavfi")) return 1;
// Teste de reduzir a imagem na placa: responde sem a imagem, ou seja, não funciona.
if (cliArgs.Contains("-filter_complex")) return 0;
var inputIndex = Array.IndexOf(cliArgs, "-i");
var url = inputIndex >= 0 && inputIndex + 1 < cliArgs.Length ? cliArgs[inputIndex + 1] : "";
var channel = Regex.Match(url, "[?&]channel=(\\d+)").Groups[1].Value;
var subtype = Regex.Match(url, "[?&]subtype=(\\d+)").Groups[1].Value;
var quality = subtype == "0" ? "main" : subtype.Length > 0 ? "sub" : "unknown";
var directory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
File.WriteAllText(Path.Combine(directory, $"live-{Environment.ProcessId}.log"), $"start {Environment.ProcessId} {(channel.Length > 0 ? channel : "?")} {mode} {quality} {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}\n");
if (mode.StartsWith("exit-", StringComparison.Ordinal) && int.TryParse(mode.AsSpan(5), out var exitCode)) return exitCode;

// Corte de gravações: o "vídeo" gerado é a própria lista recebida, para o teste conferir os horários.
if (cliArgs.Contains("concat")) { File.Copy(url, cliArgs[^1], overwrite: true); return 0; }

// Análise de movimento: 20 s de imagem cinza com uma mudança entre 1 s e 2 s.
if (cliArgs.Contains("-skip_loop_filter") && cliArgs.Contains("-map"))
{
    using var gray = Console.OpenStandardOutput();
    for (var i = 0; i < 100; i++) { var picture = new byte[160 * 90]; if (i is >= 5 and < 10) Array.Fill(picture, (byte)200, 8000, 800); gray.Write(picture); }
    return 0;
}

// Vigia de movimento ao vivo: um quadro por pedaço recebido. Cena parada até aprender, depois algo se mexe no meio.
if (url == "pipe:0" && cliArgs.Contains("rawvideo"))
{
    using var video = Console.OpenStandardInput(); using var gray = Console.OpenStandardOutput(); var received = new byte[64 * 1024];
    for (var i = 0; video.Read(received) > 0; i++) { var picture = new byte[160 * 90]; if (i > 70 && i % 10 < 5) Array.Fill(picture, (byte)200, 6400, 1600); gray.Write(picture); gray.Flush(); }
    return 0;
}

// Imagens para TV simples: uma "foto" mínima para cada pedaço de vídeo recebido.
if (cliArgs.Contains("image2pipe"))
{
    using var video = Console.OpenStandardInput(); using var pictures = Console.OpenStandardOutput(); var received = new byte[64 * 1024];
    while (video.Read(received) > 0) { pictures.Write([0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9]); pictures.Flush(); }
    return 0;
}

if (cliArgs.Contains("segment"))
{
    // Gravação: cria o arquivo do segmento na pasta de trabalho, informa quadros e termina com "q", como o FFmpeg.
    if (File.Exists(Path.Combine(directory, "deny-auth"))) { Console.Error.WriteLine("method DESCRIBE failed: 401 Unauthorized"); return 1; }
    var segment = DateTime.Now.ToString("yyyy-MM-dd/HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture) + ".mp4";
    using var output = new FileStream(segment, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
    using var quit = new ManualResetEventSlim();
    new Thread(() => { if (Console.In.Read() == (int)(char)0x71) quit.Set(); }) { IsBackground = true }.Start();
    // Gravação que também repassa o ao vivo: vídeo na saída padrão e andamento na de erros.
    var shared = cliArgs.Contains("-frag_duration");
    using var live = shared ? Console.OpenStandardOutput() : Stream.Null;
    if (shared) { live.Write(FakeMp4.Init); live.Flush(); }
    for (var written = 1; !quit.Wait(50); written++)
    {
        if (mode == "freeze" && written > 3) continue;
        output.WriteByte(1); output.Flush();
        if (shared) { live.Write(FakeMp4.Fragment(written - 1)); live.Flush(); Console.Error.WriteLine($"frame={written}"); Console.Error.WriteLine("progress=continue"); }
        else { Console.Out.WriteLine($"frame={written}"); Console.Out.Flush(); }
    }
    File.WriteAllText(Path.Combine(directory, $"quit-{Environment.ProcessId}.log"), "q");
    return 0;
}

if (cliArgs.Contains("-frag_duration"))
{
    // Ao vivo do servidor: cabeçalho e fragmentos MP4 mínimos, com um quadro completo a cada cinco.
    if (File.Exists(Path.Combine(directory, "deny-auth"))) { Console.Error.WriteLine("method DESCRIBE failed: 401 Unauthorized"); return 1; }
    using var video = Console.OpenStandardOutput();
    video.Write(FakeMp4.Init); video.Flush();
    for (var index = 0; ; index++)
    {
        video.Write(FakeMp4.Fragment(index)); video.Flush();
        Thread.Sleep(20);
    }
}

if (mode == "gpu-fail" && cliArgs.Contains("-hwaccel"))
{
    Console.Error.WriteLine("Failed to initialise VAAPI");
    Console.Error.Flush();
    return 1;
}

if (mode == "file")
{
    string Option(string name) { var at = Array.IndexOf(cliArgs, name); return at >= 0 ? cliArgs[at + 1] : "0"; }
    File.AppendAllText(Path.Combine(directory, "files.log"), $"{Option("-ss")}|{Option("-t")}|{cliArgs.Contains("nokey")}|{url}\n");
    if (File.Exists(url) && new FileInfo(url).Length == 0) { Console.Error.WriteLine("moov atom not found"); return 1; }
}
var badSize = mode == "bad-size";
var width = badSize ? 65 : 64;
const int height = 64;
var inputCodec = mode == "unsupported" ? "mpeg4" : mode == "hevc" ? "hevc" : "h264";
var err = Console.Error;
err.WriteLine("Input #0, rtsp, from 'rtsp://127.0.0.1/fake':");
err.WriteLine($"  Stream #0:0: Video: {inputCodec}, yuv420p, {width}x{height}, 25 fps, 25 tbr");
// Placa antiga com H.265: o FFmpeg cai para a CPU e o filtro recebe yuv420p.
if (mode == "hevc") err.WriteLine("[graph 0 input from stream 0:0 @ 0] w:64 h:64 pixfmt:yuv420p tb:1/90000 fr:25/1 sar:0/1");
err.WriteLine("Output #0, rawvideo, to 'pipe:1':");
err.WriteLine($"  Stream #0:0: Video: rawvideo, bgra, {width}x{height}, 25 fps, 25 tbr");
err.Flush();

if (mode == "not-found" || (mode == "hd-fallback" && quality == "main"))
{
    err.WriteLine("rtsp://127.0.0.1/fake: 404 Not Found");
    err.Flush();
    return 1;
}
if (mode == "auth-gate" && File.Exists(Path.Combine(directory, "deny-auth")))
{
    err.WriteLine("rtsp://127.0.0.1/fake: 401 Unauthorized");
    err.Flush();
    return 1;
}
if (mode == "gpu-refused" && cliArgs.Contains("-hwaccel"))
    err.WriteLine("[graph -1 input from stream 0:0 @ 0000] w:64 h:64 pixfmt:yuv420p tb:1/90000 fr:25/1");
if (mode == "gpu-hevc" && cliArgs.Contains("-hwaccel"))
    err.WriteLine("[graph -1 input from stream 0:0 @ 0000] w:64 h:64 pixfmt:nv12 tb:1/90000 fr:25/1");
err.Flush();
if (mode == "silent") { Thread.Sleep(Timeout.Infinite); return 0; }
if (mode == "gpu-slow-fail")
{
    Thread.Sleep(900);
    if (cliArgs.Contains("-hwaccel")) { err.WriteLine("Failed to initialise VAAPI"); err.Flush(); return 1; }
}

var frame = new byte[width * height * 4];
for (var i = 0; i < frame.Length; i++) frame[i] = (byte)(i % 251);
using var stdout = Console.OpenStandardOutput();
var filterIndex = Array.IndexOf(cliArgs, "-vf");
var showInfo = filterIndex >= 0 && filterIndex + 1 < cliArgs.Length && cliArgs[filterIndex + 1].Contains("showinfo", StringComparison.Ordinal);
var frames = mode switch { "gpu-fail" => 6, "freeze" => 4, "pts" => 8, "hd-fallback" => 5, "file" => 5, _ => int.MaxValue };
for (var sent = 0; sent < frames; sent++)
{
    if (showInfo)
    {
        var seconds = mode == "pts" ? sent : mode == "file" ? sent * 0.5 : 0;
        err.WriteLine("[Parsed_showinfo_0 @ 0000] n:" + sent + " pts:" + sent * 90000 + " pts_time:" + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " duration:3600 flags:K_ _ _ _");
        err.Flush();
    }
    stdout.Write(frame, 0, frame.Length);
    stdout.Flush();
    if (mode is "live" or "unsupported" or "bad-size" or "hd-fallback" or "gpu-slow-fail")
        Thread.Sleep(mode is "live" or "hd-fallback" or "gpu-slow-fail" ? 20 : 10);
}
if (mode is "freeze" or "pts") Thread.Sleep(Timeout.Infinite);
return 0;

/// <summary>MP4 fragmentado mínimo, com um quadro completo a cada cinco fragmentos.</summary>
internal static class FakeMp4
{
    private static byte[] Box(string type, params byte[][] parts)
    {
        var size = 8 + parts.Sum(p => p.Length);
        return [(byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size, .. Encoding.ASCII.GetBytes(type), .. parts.SelectMany(p => p)];
    }

    public static byte[] Init { get; } = [.. Box("ftyp", new byte[8]), .. Box("moov", new byte[16])];

    public static byte[] Fragment(int index)
    {
        var trun = Box("trun", [0, 0, 0, 4], [0, 0, 0, 1], [0, (byte)(index % 5 == 0 ? 0 : 1), 0, 0]);
        return [.. Box("moof", Box("traf", trun)), .. Box("mdat", [(byte)index])];
    }
}
