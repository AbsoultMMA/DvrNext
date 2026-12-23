using System.Text;
using System.Text.RegularExpressions;

// Processo de teste que imita o comportamento de saída do FFmpeg para o player.
// O modo é escolhido pelo sufixo do nome do executável copiado pelo teste (fake-ffmpeg-<modo>).
var processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "FakeFfmpeg");
var mode = processName.StartsWith("fake-ffmpeg-", StringComparison.OrdinalIgnoreCase) ? processName["fake-ffmpeg-".Length..].ToLowerInvariant() : "live";
var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();

if (mode == "gpu-fail" && cliArgs.Contains("-hwaccel"))
{
    Console.Error.WriteLine("Failed to initialise VAAPI");
    Console.Error.Flush();
    return 1;
}

var badSize = mode == "bad-size";
var width = badSize ? 65 : 64;
const int height = 64;
var inputCodec = mode == "unsupported" ? "mpeg4" : "h264";
var err = Console.Error;
err.WriteLine("Input #0, rtsp, from 'rtsp://127.0.0.1/fake':");
err.WriteLine($"  Stream #0:0: Video: {inputCodec}, yuv420p, {width}x{height}, 25 fps, 25 tbr");
err.WriteLine("Output #0, rawvideo, to 'pipe:1':");
err.WriteLine($"  Stream #0:0: Video: rawvideo, bgra, {width}x{height}, 25 fps, 25 tbr");
err.Flush();

if (mode == "live")
{
    var url = "";
    var index = Array.IndexOf(cliArgs, "-i");
    if (index >= 0 && index + 1 < cliArgs.Length) url = cliArgs[index + 1];
    var channel = Regex.Match(url, "[?&]channel=(\\d+)").Groups[1].Value;
    var directory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    File.WriteAllText(Path.Combine(directory, $"live-{Environment.ProcessId}.log"), $"start {Environment.ProcessId} {(channel.Length > 0 ? channel : "?")}\n");
}

var frame = new byte[width * height * 4];
for (var i = 0; i < frame.Length; i++) frame[i] = (byte)(i % 251);
using var stdout = Console.OpenStandardOutput();
var frames = mode == "gpu-fail" ? 6 : int.MaxValue;
for (var sent = 0; sent < frames; sent++)
{
    stdout.Write(frame, 0, frame.Length);
    stdout.Flush();
    if (mode == "live" || mode == "unsupported" || badSize) Thread.Sleep(mode == "live" ? 20 : 10);
}
return 0;
