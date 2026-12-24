using System.Text;
using System.Text.RegularExpressions;

// Processo de teste que imita o comportamento de saída do FFmpeg para o player.
// O modo é escolhido pelo sufixo do nome do executável copiado pelo teste (fake-ffmpeg-<modo>).
var processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "FakeFfmpeg");
var mode = processName.StartsWith("fake-ffmpeg-", StringComparison.OrdinalIgnoreCase) ? processName["fake-ffmpeg-".Length..].ToLowerInvariant() : "live";
var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
var inputIndex = Array.IndexOf(cliArgs, "-i");
var url = inputIndex >= 0 && inputIndex + 1 < cliArgs.Length ? cliArgs[inputIndex + 1] : "";
var channel = Regex.Match(url, "[?&]channel=(\\d+)").Groups[1].Value;
var subtype = Regex.Match(url, "[?&]subtype=(\\d+)").Groups[1].Value;
var quality = subtype == "0" ? "main" : subtype.Length > 0 ? "sub" : "unknown";
var directory = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
File.WriteAllText(Path.Combine(directory, $"live-{Environment.ProcessId}.log"), $"start {Environment.ProcessId} {(channel.Length > 0 ? channel : "?")} {mode} {quality} {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}\n");
if (mode.StartsWith("exit-", StringComparison.Ordinal) && int.TryParse(mode.AsSpan(5), out var exitCode)) return exitCode;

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
if (mode == "silent") { Thread.Sleep(Timeout.Infinite); return 0; }
if (mode == "gpu-slow-fail")
{
    Thread.Sleep(900);
    if (cliArgs.Contains("-hwaccel")) { err.WriteLine("Failed to initialise VAAPI"); err.Flush(); return 1; }
}

var frame = new byte[width * height * 4];
for (var i = 0; i < frame.Length; i++) frame[i] = (byte)(i % 251);
using var stdout = Console.OpenStandardOutput();
var frames = mode switch { "gpu-fail" => 6, "freeze" => 4, "hd-fallback" => 5, _ => int.MaxValue };
for (var sent = 0; sent < frames; sent++)
{
    stdout.Write(frame, 0, frame.Length);
    stdout.Flush();
    if (mode is "live" or "unsupported" or "bad-size" or "hd-fallback" or "gpu-slow-fail")
        Thread.Sleep(mode is "live" or "hd-fallback" or "gpu-slow-fail" ? 20 : 10);
}
if (mode == "freeze") Thread.Sleep(Timeout.Infinite);
return 0;
