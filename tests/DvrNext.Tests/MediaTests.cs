using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.Tests;

public class MediaTests
{
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DvrNext.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Raiz do repositório não encontrada.");
    }

    private static string Rid => OperatingSystem.IsWindows() ? "win-x64"
        : OperatingSystem.IsMacOS() ? (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64")
        : (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64");

    private static string FindTool(string name)
    {
        var env = Environment.GetEnvironmentVariable(name == "ffmpeg" ? "DVRNEXT_FFMPEG" : "DVRNEXT_FFPROBE");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return Path.GetFullPath(env);
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var local = Path.Combine(Root(), "third_party", "ffmpeg", Rid, "bin", file);
        if (File.Exists(local)) return local;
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
        return local;
    }

    private static string Ffmpeg => FindTool("ffmpeg");
    private static string Ffprobe => FindTool("ffprobe");

    /// <summary>Copia o processo auxiliar de testes com um sufixo que seleciona o modo simulado.</summary>
    private static string CopyFakeFfmpeg(string mode)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "fakeffmpeg");
        var directory = Path.Combine(Path.GetTempPath(), "dvrnext-fake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        var extension = OperatingSystem.IsWindows() ? ".exe" : "";
        var original = Path.Combine(directory, "FakeFfmpeg" + extension);
        var destination = Path.Combine(directory, $"fake-ffmpeg-{mode}{extension}");
        File.Move(original, destination);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return destination;
    }

    private static int[] ReadFakePids(string executablePath)
    {
        var directory = Path.GetDirectoryName(executablePath)!;
        var pids = new List<int>();
        foreach (var path in Directory.EnumerateFiles(directory, "live-*.log"))
        {
            try
            {
                var parts = File.ReadAllText(path).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0] == "start" && int.TryParse(parts[1], out var pid)) pids.Add(pid);
            }
            catch (IOException) { }
        }
        return pids.ToArray();
    }

    private static bool IsProcessAlive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static async Task WaitForFakeProcessesToExitAsync(string executablePath, int timeoutMs = 5000)
    {
        await WaitUntilAsync(() => ReadFakePids(executablePath).All(pid => !IsProcessAlive(pid)), timeoutMs);
    }
    private static string SampleEncoder()
    {
        var info = new ProcessStartInfo { FileName = Ffmpeg, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        info.ArgumentList.Add("-hide_banner"); info.ArgumentList.Add("-encoders");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Não foi possível executar o FFmpeg.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (Regex.IsMatch(output, @"\blibx264\b")) return "libx264";
        if (Regex.IsMatch(output, @"\blibopenh264\b")) return "libopenh264";
        throw new InvalidOperationException("Nenhum encoder H.264 (libx264/libopenh264) encontrado no FFmpeg usado nos testes.");
    }

    [Fact]
    public void RtspUrls_match_the_upstream_contract()
    {
        var endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 554);
        Assert.Equal("rtsp://admin:p%40ss%3Aword%2Fx@192.0.2.10:554/cam/realmonitor?channel=2&subtype=0", RtspUrls.Live(endpoint, "admin", "p@ss:word/x", 1, true));
        Assert.Equal("rtsp://admin:pw@192.0.2.10:554/cam/realmonitor?channel=1&subtype=1", RtspUrls.Live(endpoint, "admin", "pw", 0, false));
        var (start, end) = RecordingPeriod.Parse("2026-10-26 13:39:36", "2026-10-26 13:44:36");
        Assert.Equal("rtsp://admin:pw@192.0.2.10:554/cam/playback?channel=2&starttime=2026_10_26_13_39_36&endtime=2026_10_26_13_44_36", RtspUrls.Playback(endpoint, "admin", "pw", 1, start, end));
        Assert.Equal(RtspUrls.Playback(endpoint, "admin", "pw", 1, start, end), RtspUrls.Export(endpoint, "admin", "pw", 1, start, end, true));
        Assert.EndsWith("&subtype=1", RtspUrls.Export(endpoint, "admin", "pw", 1, start, end, false));
    }

    [Fact]
    public void Ffmpeg_commands_include_rtsp_options_scale_and_aspect_metadata()
    {
        var args = FfmpegCommands.Video("rtsp://example/stream", false, playback: true);
        Assert.Contains("-rtsp_transport", args); Assert.Contains("tcp", args); Assert.Contains("-allowed_media_types", args);
        Assert.Contains("-timeout", args); Assert.DoesNotContain("-rw_timeout", args);
        var hdFull = FfmpegCommands.Video("rtsp://example/stream", false, playback: false, maxWidth: 1920, maxHeight: 1080);
        Assert.Contains(hdFull, a => a.StartsWith("scale=w='min(1920,iw)'", StringComparison.Ordinal) && a.Contains("min(1080,ih)", StringComparison.Ordinal));
        Assert.Contains("-stats_period", args);
        Assert.Contains("-progress", args); Assert.Equal("pipe:2", args[args.IndexOf("-progress") + 1]);
        Assert.Contains(args, a => a.StartsWith("scale=w='min(1280,iw)'", StringComparison.Ordinal));
        Assert.Contains("bgra", args); Assert.Contains("rawvideo", args); Assert.Equal("pipe:1", args[^1]);
        Assert.DoesNotContain("-hwaccel", args);
        Assert.DoesNotContain("-hwaccel", FfmpegCommands.Video("rtsp://x", true, playback: false));
        var vaapi = FfmpegCommands.Video("rtsp://x", true, playback: false, hardwareAccel: "vaapi");
        Assert.Contains("-hwaccel", vaapi);
        Assert.Equal("vaapi", vaapi[vaapi.IndexOf("-hwaccel") + 1]);
        Assert.DoesNotContain("-hwaccel", FfmpegCommands.Video("rtsp://x", false, playback: false, hardwareAccel: "vaapi"));
        Assert.Contains("vaapi", HardwareAcceleration.ParseHwaccels("Hardware acceleration methods:\nvdpau\nvaapi\nqsv\n"));
        Assert.Empty(HardwareAcceleration.ParseHwaccels("sem secao"));
        Assert.Equal("CPU", HardwareAcceleration.BackendLabel(null));
        Assert.Equal("GPU VAAPI", HardwareAcceleration.BackendLabel("vaapi"));
        Assert.Equal("GPU NVDEC", HardwareAcceleration.BackendLabel("cuda"));
        Assert.Null(HardwareAcceleration.Resolve(Ffmpeg, requested: false));
        Assert.Null(HardwareAcceleration.Resolve(Ffmpeg, requested: true, configured: "none"));
        Assert.Equal("vaapi", HardwareAcceleration.Resolve(Ffmpeg, requested: true, configured: "vaapi"));
        var export = FfmpegCommands.ExportRemux("rtsp://x", "out.partial", 13, "h264_metadata=sample_aspect_ratio=16/11", "16:9");
        Assert.Contains("copy", export); Assert.Contains("+faststart", export); Assert.Contains("-aspect", export);
        var rawExport = FfmpegCommands.ExportRemux("rtsp://x", "out.partial", 13, null, null);
        Assert.DoesNotContain("-aspect", rawExport); Assert.DoesNotContain("-bsf:v", rawExport);
        var (filter, aspect, rational) = FfmpegCommands.AspectMetadata("h264", 704, 576);
        Assert.Equal("h264_metadata=sample_aspect_ratio=16/11", filter); Assert.Equal("16:9", aspect); Assert.Equal("16/11", rational);
        Assert.Equal("hevc_metadata=sample_aspect_ratio=1/1", FfmpegCommands.AspectMetadata("hevc", 1920, 1080).Filter);
        Assert.Null(FfmpegCommands.AspectMetadata("mpeg4", 640, 480).Filter);
        Assert.Throws<MediaException>(() => FfmpegCommands.AspectMetadata("h264", 0, 480));
    }

    [Fact]
    public void Frame_buffer_copies_straight_into_a_bitmap_with_wider_rows_and_rejects_a_changed_size()
    {
        var frames = new VideoFrameBuffer();
        var destination = System.Runtime.InteropServices.Marshal.AllocHGlobal(24);
        try
        {
            for (var i = 0; i < 24; i++) System.Runtime.InteropServices.Marshal.WriteByte(destination, i, 0xEE);
            Assert.False(frames.CopyLatestTo(destination, 12, 2, 2, out _));
            var back = frames.GetBackBuffer(16); for (var i = 0; i < 16; i++) back[i] = (byte)(i + 1);
            frames.Publish(2, 2, 7);
            Assert.False(frames.CopyLatestTo(destination, 12, 4, 1, out _));
            Assert.False(frames.CopyLatestTo(destination, 4, 2, 2, out _));
            Assert.False(frames.CopyLatestTo(IntPtr.Zero, 12, 2, 2, out _));
            Assert.Equal(0xEE, System.Runtime.InteropServices.Marshal.ReadByte(destination, 0));
            Assert.True(frames.CopyLatestTo(destination, 12, 2, 2, out var info));
            Assert.Equal(1, info.Version); Assert.Equal(7, info.Generation);
            var copied = new byte[24]; System.Runtime.InteropServices.Marshal.Copy(destination, copied, 0, 24);
            Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 0xEE, 0xEE, 0xEE, 0xEE, 9, 10, 11, 12, 13, 14, 15, 16, 0xEE, 0xEE, 0xEE, 0xEE], copied);
            Assert.True(frames.CopyLatestTo(destination, 8, 2, 2, out _));
            System.Runtime.InteropServices.Marshal.Copy(destination, copied, 0, 16);
            Assert.Equal(Enumerable.Range(1, 16).Select(i => (byte)i), copied.Take(16));
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(destination); }
    }

    [Fact]
    public void Frame_buffer_swaps_buffers_and_copies_latest_frame()
    {
        var frames = new VideoFrameBuffer();
        Assert.Null(frames.Peek());
        var first = frames.GetBackBuffer(8); for (var i = 0; i < 8; i++) first[i] = (byte)(i + 1);
        frames.Publish(2, 1, 5);
        var info = frames.Peek()!.Value;
        Assert.Equal(2, info.Width); Assert.Equal(1, info.Height); Assert.Equal(5, info.Generation); Assert.Equal(8, info.ByteCount); Assert.Equal(1, info.Version);
        var second = frames.GetBackBuffer(8); Assert.NotSame(first, second);
        for (var i = 0; i < 8; i++) second[i] = (byte)(i + 10);
        frames.Publish(2, 1, 5);
        var destination = new byte[8]; Assert.True(frames.CopyLatest(destination, out var copied));
        Assert.Equal(2, copied.Version); Assert.Equal((byte)10, destination[0]); Assert.Equal((byte)17, destination[7]);
        Assert.False(frames.CopyLatest(new byte[4], out _));
        frames.Reset(); Assert.Null(frames.Peek());
    }

    [Fact]
    public void Player_parses_ffmpeg_stats_and_progress_lines()
    {
        var stats = RtspVideoPlayer.ParseStats("frame=  123 fps= 24.9 q=28.0 size= 123kB time=00:00:04.93 bitrate= 204.5kbits/s speed=1x");
        Assert.Equal(123, stats.Frames); Assert.Equal(24.9, stats.Fps!.Value, 3); Assert.Equal(204.5, stats.BitrateKbps!.Value, 3);
        var frames = RtspVideoPlayer.ParseStats("frame=7");
        Assert.Equal(7, frames.Frames); Assert.Null(frames.Fps); Assert.Null(frames.BitrateKbps);
        var fps = RtspVideoPlayer.ParseStats("fps=25.5");
        Assert.Null(fps.Frames); Assert.Equal(25.5, fps.Fps!.Value, 3);
        var bitrate = RtspVideoPlayer.ParseStats("bitrate=N/A");
        Assert.Null(bitrate.BitrateKbps);
        var megabits = RtspVideoPlayer.ParseStats("frame=1 fps=1 bitrate=2.5Mbits/s");
        Assert.Equal(2500, megabits.BitrateKbps!.Value, 3);
    }

    private static async Task<byte[]> ReadHeaderAsync(Stream stream, int maximum = 65536)
    {
        using var buffer = new MemoryStream(); var one = new byte[1];
        while (buffer.Length < maximum)
        {
            var read = await stream.ReadAsync(one);
            if (read == 0) break;
            buffer.WriteByte(one[0]);
            if (buffer.Length >= 4)
            {
                var bytes = buffer.GetBuffer(); var length = (int)buffer.Length;
                if (bytes[length - 4] == (byte)'\r' && bytes[length - 3] == (byte)'\n' && bytes[length - 2] == (byte)'\r' && bytes[length - 1] == (byte)'\n') break;
            }
        }
        return buffer.ToArray();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public async Task Rtsp_speed_proxy_adds_scale_only_to_play_and_forwards_rtp(int speed)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var rtpFromServer = new byte[] { 0x24, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c' };
        var rtpFromClient = new byte[] { 0x24, 0, 0, 3, (byte)'x', (byte)'y', (byte)'z' };
        var server = Task.Run(async () =>
        {
            using var serverClient = await listener.AcceptTcpClientAsync();
            var stream = serverClient.GetStream();
            var play = Encoding.UTF8.GetString(await ReadHeaderAsync(stream));
            Assert.Contains("Authorization: synthetic", play);
            Assert.EndsWith($"Scale: {speed}.0\r\n\r\n", play);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"));
            await stream.WriteAsync(rtpFromServer);
            var options = Encoding.UTF8.GetString(await ReadHeaderAsync(stream));
            Assert.StartsWith("OPTIONS ", options); Assert.DoesNotContain("Scale:", options);
            var forwarded = new byte[rtpFromClient.Length]; await stream.ReadExactlyAsync(forwarded); Assert.Equal(rtpFromClient, forwarded);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 2\r\n\r\n"));
        });
        await using var proxy = RtspSpeedProxy.Start((IPEndPoint)listener.LocalEndpoint, speed);
        using var client = new TcpClient();
        await client.ConnectAsync(proxy.LocalEndpoint);
        var clientStream = client.GetStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await clientStream.WriteAsync(Encoding.UTF8.GetBytes("PLAY rtsp://127.0.0.1/cam/playback RTSP/1.0\r\nCSeq: 1\r\nAuthorization: synthetic\r\n\r\n"), timeout.Token);
        var received = new List<byte>(); var one = new byte[1];
        while (true)
        {
            var read = await clientStream.ReadAsync(one, timeout.Token); Assert.NotEqual(0, read);
            received.Add(one[0]);
            if (received.Count >= rtpFromServer.Length && received.Skip(received.Count - rtpFromServer.Length).SequenceEqual(rtpFromServer)) break;
        }
        Assert.Contains("RTSP/1.0 200 OK", Encoding.UTF8.GetString(received.ToArray()));
        await clientStream.WriteAsync(Encoding.UTF8.GetBytes("OPTIONS rtsp://127.0.0.1/cam/playback RTSP/1.0\r\nCSeq: 2\r\n\r\n"), timeout.Token);
        await clientStream.WriteAsync(rtpFromClient, timeout.Token);
        using var all = new MemoryStream(); await clientStream.CopyToAsync(all, timeout.Token);
        Assert.Contains("CSeq: 2", Encoding.UTF8.GetString(all.ToArray()));
        await server.WaitAsync(TimeSpan.FromSeconds(10));
        listener.Stop();
        Assert.Throws<ArgumentOutOfRangeException>(() => RtspSpeedProxy.Start((IPEndPoint)listener.LocalEndpoint, 3));
    }

    [Fact]
    public async Task Rtsp_counting_proxy_rewrites_control_urls_and_measures_received_bytes()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var sdp = $"v=0\r\nm=video 0 RTP/AVP 96\r\na=control:rtsp://127.0.0.1:{upstreamPort}/cam/track1\r\n";
        var rtpBody = Enumerable.Repeat((byte)0xAB, 20).ToArray();
        var rtpPacket = new byte[4 + 12 + rtpBody.Length];
        rtpPacket[0] = (byte)'$'; rtpPacket[1] = 0; rtpPacket[2] = 0; rtpPacket[3] = (byte)(12 + rtpBody.Length);
        rtpPacket[4] = 0x80; rtpPacket[5] = 96;
        rtpBody.CopyTo(rtpPacket, 16);
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            var stream = connection.GetStream();
            var describe = Encoding.UTF8.GetString(await ReadHeaderAsync(stream));
            Assert.StartsWith("DESCRIBE ", describe);
            var response = $"RTSP/1.0 200 OK\r\nCSeq: 1\r\nContent-Base: rtsp://127.0.0.1:{upstreamPort}/cam/realmonitor?channel=1&subtype=0/\r\nContent-Type: application/sdp\r\nContent-Length: {Encoding.UTF8.GetByteCount(sdp)}\r\n\r\n{sdp}";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
            await stream.FlushAsync();
            var play = Encoding.UTF8.GetString(await ReadHeaderAsync(stream));
            Assert.StartsWith("PLAY ", play);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 2\r\n\r\n"));
            for (var i = 0; i < 4; i++) await stream.WriteAsync(rtpPacket);
            await stream.FlushAsync();
            await Task.Delay(900);
        });
        await using var proxy = RtspCountingProxy.Start($"rtsp://admin:pw@127.0.0.1:{upstreamPort}/cam/realmonitor?channel=1&subtype=0");
        Assert.DoesNotContain($"127.0.0.1:{upstreamPort}", proxy.Url);
        Assert.Equal($"rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0", proxy.Url);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var clientStream = client.GetStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await clientStream.WriteAsync(Encoding.UTF8.GetBytes($"DESCRIBE rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0 RTSP/1.0\r\nCSeq: 1\r\n\r\n"), timeout.Token);
        var describeHeader = Encoding.UTF8.GetString(await ReadHeaderAsync(clientStream));
        Assert.Contains($"Content-Base: rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0/", describeHeader);
        var contentLength = 0;
        foreach (var line in describeHeader.Split("\r\n"))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) contentLength = int.Parse(line.Split(':')[1].Trim());
        var body = new byte[contentLength]; await clientStream.ReadExactlyAsync(body, timeout.Token);
        var sdpReceived = Encoding.UTF8.GetString(body);
        Assert.Contains($"a=control:rtsp://127.0.0.1:{proxy.Port}/cam/track1", sdpReceived);
        Assert.DoesNotContain($":{upstreamPort}", describeHeader + sdpReceived);
        await clientStream.WriteAsync(Encoding.UTF8.GetBytes($"PLAY rtsp://127.0.0.1:{proxy.Port}/cam/realmonitor?channel=1&subtype=0 RTSP/1.0\r\nCSeq: 2\r\n\r\n"), timeout.Token);
        var playResponse = Encoding.UTF8.GetString(await ReadHeaderAsync(clientStream));
        Assert.Contains("200 OK", playResponse);
        var receivedPacket = new byte[rtpPacket.Length];
        await clientStream.ReadExactlyAsync(receivedPacket, timeout.Token);
        Assert.Equal(rtpPacket, receivedPacket);
        await WaitUntilAsync(() => proxy.SampleKbps() > 0, 3000);
        Assert.True(proxy.SampleKbps() > 0);
        await server.WaitAsync(TimeSpan.FromSeconds(10));
        listener.Stop();
    }

    [Fact]
    public async Task Stream_probe_reports_failure_for_unreachable_channel()
    {
        Assert.True(File.Exists(Ffmpeg), "FFmpeg local não encontrado para o teste.");
        var result = await StreamProbe.ProbeAsync(Ffmpeg, "rtsp://127.0.0.1:1/cam/realmonitor?channel=1&subtype=1", TimeSpan.FromSeconds(4));
        Assert.False(result.Ok);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    private static async Task CreateSampleAsync(string path, int width, int height, int seconds = 2)
    {
        var startInfo = new ProcessStartInfo { FileName = Ffmpeg, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"testsrc=size={width}x{height}:rate=25", "-t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "-c:v", SampleEncoder(), "-pix_fmt", "yuv420p", "-b:v", "600k", path }) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stderr = await stderrTask;
        Assert.True(process.ExitCode == 0, $"FFmpeg falhou ao gerar amostra: {stderr}");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condição não satisfeita no prazo.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Player_decodes_h264_to_bgra_frames_and_reports_progress_and_pause()
    {
        Assert.True(File.Exists(Ffmpeg), "FFmpeg local não encontrado para o teste.");
        var directory = Path.Combine(Path.GetTempPath(), "simneo-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var sample = Path.Combine(directory, "sample.mp4");
        await CreateSampleAsync(sample, 640, 360);

        PlayerStartedInfo? started = null;
        await using (var player = new RtspVideoPlayer(Ffmpeg, sample, hardwareDecode: false, playback: true, generation: 42, rtspInput: false))
        {
            // Pausa já no primeiro quadro: o arquivo é lido sem ritmo e, com o PC ocupado, acabaria antes de uma pausa feita daqui.
            player.Started += info => { player.Pause(); started = info; };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var running = player.RunAsync(cts.Token);
            await WaitUntilAsync(() => started is not null, 15000);
            await Task.Delay(120);
            var pausedAt = player.Frames.Peek()!.Value.Version;
            await Task.Delay(350);
            Assert.Equal(pausedAt, player.Frames.Peek()!.Value.Version);
            player.Resume();
            await WaitUntilAsync(() => player.Frames.Peek()!.Value.Version > pausedAt, 10000);
            await running;
            Assert.NotNull(started);
            Assert.Equal("H264", started!.Codec);
            Assert.Equal(640, started.SourceWidth); Assert.Equal(360, started.SourceHeight);
            Assert.Contains("CPU", started.Backend);
            var latest = player.Frames.Peek()!.Value;
            Assert.Equal(640, latest.Width); Assert.Equal(360, latest.Height); Assert.Equal(42, latest.Generation);
            Assert.True(latest.Version >= 30, $"Quadros insuficientes: {latest.Version}");
            Assert.True(player.PositionMs >= 1500, $"Posição final inesperada: {player.PositionMs}");
            Assert.True(player.DecodedFrames >= 30, $"Quadros decodificados insuficientes: {player.DecodedFrames}");
            Assert.True(player.BitrateKbps > 0, $"Bitrate não reportado pelo FFmpeg: {player.BitrateKbps}");
            var pixels = new byte[latest.ByteCount]; Assert.True(player.Frames.CopyLatest(pixels, out _));
            Assert.Contains(pixels, b => b != 0);
        }
    }

    [Fact]
    public async Task Player_falls_back_to_cpu_when_hardware_decode_fails_before_first_frame()
    {
        // Processo auxiliar multiplataforma: falha quando recebe -hwaccel e gera quadros válidos em CPU.
        var wrapper = CopyFakeFfmpeg("gpu-fail");
        PlayerStartedInfo? started = null;
        await using var player = new RtspVideoPlayer(wrapper, "rtsp://127.0.0.1:1/fake", hardwareDecode: true, playback: true, generation: 7, hardwareAccelOverride: "vaapi");
        player.Started += info => started = info;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await player.RunAsync(cts.Token);
        Assert.NotNull(started);
        Assert.Equal("CPU", started!.Backend);
        Assert.True(player.Frames.Peek()?.Version >= 1);
    }

    [Theory]
    [InlineData("gpu-refused", "CPU")]
    [InlineData("gpu-hevc", "GPU VAAPI")]
    [InlineData("live", "GPU VAAPI")]
    public async Task Player_reports_cpu_when_ffmpeg_silently_skips_the_gpu(string mode, string expected)
    {
        var started = new TaskCompletionSource<PlayerStartedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var player = new RtspVideoPlayer(CopyFakeFfmpeg(mode), "rtsp://127.0.0.1:1/fake", hardwareDecode: true, playback: false, generation: 1, hardwareAccelOverride: "vaapi");
        player.Started += info => started.TrySetResult(info);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = player.RunAsync(cts.Token);
        Assert.Equal(expected, (await started.Task.WaitAsync(cts.Token)).Backend);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Refused_password_is_not_repeated_on_the_cpu()
    {
        var fake = CopyFakeFfmpeg("auth-gate");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fake)!, "deny-auth"), "");
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: true, playback: false, generation: 1, hardwareAccelOverride: "cuda");
        var error = await Assert.ThrowsAsync<VideoPipelineException>(() => player.RunAsync(CancellationToken.None));
        Assert.Equal(VideoFailureKind.Authentication, error.Kind);
        Assert.Single(ReadFakePids(fake));
    }

    [Fact]
    public void Old_intel_gpus_on_linux_try_every_driver_on_the_intel_card_first()
    {
        (string, string)[] nodes = [("/dev/dri/renderD128", "0x10de"), ("/dev/dri/renderD129", "0x8086"), ("/dev/dri/renderD130", "0x1002")];
        Assert.Equal(
        [
            new("vaapi", "/dev/dri/renderD129"), new("vaapi", "/dev/dri/renderD129", "i965"), new("vaapi", "/dev/dri/renderD129", "iHD"),
            new("vaapi", "/dev/dri/renderD130"), new("vaapi", "/dev/dri/renderD128"),
        ], HardwareAcceleration.VaapiChoices(nodes, null));
        Assert.All(HardwareAcceleration.VaapiChoices(nodes, "i965"), c => Assert.Null(c.LibvaDriver));
        var info = new ProcessStartInfo();
        HardwareAcceleration.ApplyEnvironment(info, new HardwareChoice("vaapi", "/dev/dri/renderD129", "i965"));
        Assert.Equal("i965", info.Environment["LIBVA_DRIVER_NAME"]);
        var args = FfmpegCommands.Video("rtsp://x", true, playback: false, hardwareAccel: "vaapi", hardwareDevice: "/dev/dri/renderD129");
        Assert.Equal("/dev/dri/renderD129", args[args.IndexOf("-hwaccel_device") + 1]);
        Assert.Contains("+allow_profile_mismatch", args);
    }

    /// <summary>Usa a GPU real quando existe; sem GPU, a CPU também é um resultado válido, desde que informado.</summary>
    [Fact]
    public async Task Real_video_plays_with_every_working_choice_and_the_label_is_true()
    {
        var directory = Directory.CreateTempSubdirectory("dvrnext-gpu-").FullName;
        var sample = Path.Combine(directory, "sample.mp4");
        await CreateSampleAsync(sample, 640, 360);
        foreach (var choice in HardwareAcceleration.WorkingChoices(Ffmpeg, "auto"))
        {
            PlayerStartedInfo? started = null;
            await using var player = new RtspVideoPlayer(Ffmpeg, sample, hardwareDecode: true, playback: true, generation: 1, rtspInput: false, hardwareAccelOverride: choice.Method);
            player.Started += info => started = info;
            await player.RunAsync(new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token);
            Assert.True(player.DecodedFrames >= 30);
            Assert.True(started!.Backend == "CPU" || started.Backend == HardwareAcceleration.BackendLabel(choice.Method), started.Backend);
        }
    }

    [Fact]
    public void Device_test_reports_what_this_ffmpeg_cannot_start()
    {
        Assert.NotNull(HardwareAcceleration.DeviceError(Ffmpeg, new HardwareChoice("vaapi", "/dev/dri/nao-existe")));
        if (OperatingSystem.IsWindows())
            Assert.Equal(["d3d11va", "dxva2"], HardwareAcceleration.Choices(Ffmpeg, "auto").Select(c => c.Method));
    }

    [Fact]
    public async Task Player_kills_ffmpeg_and_reports_unsupported_codec_quickly()
    {
        var fake = CopyFakeFfmpeg("unsupported");
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: false, playback: false, generation: 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<VideoPipelineException>(() => player.RunAsync(cts.Token));
        Assert.Equal(VideoFailureKind.Unsupported, error.Kind);
        Assert.Contains("H.264", error.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"O player demorou {watch.Elapsed.TotalSeconds:0.0} s para encerrar um codec não suportado.");
    }

    [Fact]
    public async Task Player_kills_ffmpeg_and_reports_invalid_resolution_quickly()
    {
        var fake = CopyFakeFfmpeg("bad-size");
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: false, playback: false, generation: 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<VideoPipelineException>(() => player.RunAsync(cts.Token));
        Assert.Equal(VideoFailureKind.Other, error.Kind);
        Assert.Contains("resolução não suportada", error.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"O player demorou {watch.Elapsed.TotalSeconds:0.0} s para encerrar uma resolução inválida.");
    }

    [Fact]
    public async Task Player_live_watchdog_kills_stalled_ffmpeg_after_frames_stop()
    {
        var fake = CopyFakeFfmpeg("freeze");
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: false, playback: false, generation: 1,
            firstFrameTimeout: TimeSpan.FromSeconds(3), frameTimeout: TimeSpan.FromMilliseconds(250));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var run = player.RunAsync(cts.Token);
        await WaitUntilAsync(() => player.DecodedFrames > 0, 3000);
        var error = await Assert.ThrowsAsync<VideoPipelineException>(() => run);
        Assert.Equal(VideoFailureKind.Timeout, error.Kind);
        Assert.Contains("Imagem congelada", error.Message);
        Assert.Contains("sem quadro novo", error.Message);
        Assert.True(error.Retryable);
        await WaitForFakeProcessesToExitAsync(fake);
    }

    [Fact]
    public async Task Player_live_watchdog_kills_ffmpeg_when_no_first_frame_arrives()
    {
        var fake = CopyFakeFfmpeg("silent");
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: false, playback: false, generation: 1,
            firstFrameTimeout: TimeSpan.FromMilliseconds(250), frameTimeout: TimeSpan.FromSeconds(2));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var error = await Assert.ThrowsAsync<VideoPipelineException>(() => player.RunAsync(cts.Token));
        Assert.Equal(VideoFailureKind.Timeout, error.Kind);
        Assert.Contains("Sem primeiro quadro", error.Message);
        await WaitForFakeProcessesToExitAsync(fake);
    }

    [Fact]
    public async Task Player_live_watchdog_uses_decoded_frames_even_without_screen_drawing()
    {
        var fake = CopyFakeFfmpeg("live");
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: false, playback: false, generation: 1,
            firstFrameTimeout: TimeSpan.FromSeconds(2), frameTimeout: TimeSpan.FromSeconds(2));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var run = player.RunAsync(cts.Token);
        await Task.Delay(2400);
        if (run.IsCompleted) await run;
        Assert.False(run.IsCompleted);
        Assert.True(player.DecodedFrames >= 5);
        Assert.True(player.Frames.Peek() is not null);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await WaitForFakeProcessesToExitAsync(fake);
    }

    [Fact]
    public async Task Playback_player_does_not_use_live_watchdog()
    {
        var fake = CopyFakeFfmpeg("freeze");
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: false, playback: true, generation: 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var run = player.RunAsync(cts.Token);
        await WaitUntilAsync(() => player.DecodedFrames > 0, 3000);
        await Task.Delay(500);
        Assert.False(run.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await WaitForFakeProcessesToExitAsync(fake);
    }

    [Fact]
    public async Task Player_first_frame_watchdog_restarts_when_gpu_falls_back_to_cpu()
    {
        var fake = CopyFakeFfmpeg("gpu-slow-fail");
        PlayerStartedInfo? started = null;
        await using var player = new RtspVideoPlayer(fake, "rtsp://127.0.0.1:1/fake", hardwareDecode: true, playback: false, generation: 1,
            hardwareAccelOverride: "vaapi", firstFrameTimeout: TimeSpan.FromMilliseconds(3000), frameTimeout: TimeSpan.FromMilliseconds(3000));
        player.Started += info => started = info;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var run = player.RunAsync(cts.Token);
        // Cada tentativa de GPU dorme 900 ms no FFmpeg falso; em máquina carregada o CPU pode demorar mais que 6 s.
        await WaitUntilAsync(() => player.DecodedFrames > 0, 15000);
        Assert.NotNull(started);
        Assert.Equal("CPU", started!.Backend);
        Assert.False(run.IsCompleted);
        Assert.True(ReadFakePids(fake).Length >= 2);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await WaitForFakeProcessesToExitAsync(fake);
    }
    [Fact]
    public void Hardware_acceleration_respects_environment_and_configured_value_before_windows_default()
    {
        var previous = Environment.GetEnvironmentVariable("DVRNEXT_HWACCEL");
        try
        {
            Environment.SetEnvironmentVariable("DVRNEXT_HWACCEL", "none");
            Assert.Null(HardwareAcceleration.Resolve(Ffmpeg, requested: true));
            Assert.Null(HardwareAcceleration.Resolve(Ffmpeg, requested: true, configured: "none"));
            Environment.SetEnvironmentVariable("DVRNEXT_HWACCEL", "vaapi");
            Assert.Equal("vaapi", HardwareAcceleration.Resolve(Ffmpeg, requested: true));
            Assert.Equal("vaapi", HardwareAcceleration.Resolve(Ffmpeg, requested: true, configured: "vaapi"));
            if (OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("DVRNEXT_HWACCEL", null);
                Assert.Equal("d3d11va", HardwareAcceleration.Resolve(Ffmpeg, requested: true));
                Assert.Equal("d3d11va", HardwareAcceleration.Resolve(Ffmpeg, requested: true, configured: "auto"));
                Assert.Equal("d3d11va", HardwareAcceleration.Resolve(Ffmpeg, requested: true, configured: ""));
                Assert.Equal("d3d11va", HardwareAcceleration.Resolve(Ffmpeg, requested: true, configured: "d3d11va"));
            }
        }
        finally { Environment.SetEnvironmentVariable("DVRNEXT_HWACCEL", previous); }
    }

    [Fact]
    public async Task Video_command_options_are_accepted_by_installed_ffmpeg()
    {
        Assert.True(File.Exists(Ffmpeg), "FFmpeg local não encontrado para o teste.");
        var startInfo = new ProcessStartInfo { FileName = Ffmpeg, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in FfmpegCommands.Video("rtsp://127.0.0.1:1/cam/realmonitor?channel=1&subtype=1", hardwareDecode: false, playback: false)) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await process.WaitForExitAsync(cts.Token);
        var stderr = await stderrTask;
        _ = await stdoutTask;
        Assert.False(stderr.Contains("Option not found", StringComparison.OrdinalIgnoreCase), stderr);
        Assert.False(stderr.Contains("Unrecognized option", StringComparison.OrdinalIgnoreCase), stderr);
        Assert.False(stderr.Contains("Option rw_timeout", StringComparison.OrdinalIgnoreCase), stderr);
    }

    [Fact]
    public async Task Player_reports_ffmpeg_option_error_instead_of_not_found()
    {
        if (OperatingSystem.IsWindows()) return; // invólucro shell específico de Unix
        var directory = Path.Combine(Path.GetTempPath(), "simneo-option-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var wrapper = Path.Combine(directory, "ffmpeg-bad-option");
        await File.WriteAllTextAsync(wrapper, "#!/bin/sh\necho 'Option rw_timeout not found.' >&2\nexit 8\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var player = new RtspVideoPlayer(wrapper, "rtsp://127.0.0.1:1/x", hardwareDecode: false, playback: false, generation: 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Assert.ThrowsAsync<VideoPipelineException>(() => player.RunAsync(cts.Token));
        Assert.NotEqual(VideoFailureKind.NotFound, error.Kind);
        Assert.DoesNotContain("Stream não encontrado", error.Message);
    }

    [Fact]
    public async Task Exporter_remuxes_to_16_9_mp4_with_progress_and_refuses_to_overwrite()
    {
        Assert.True(File.Exists(Ffmpeg) && File.Exists(Ffprobe), "FFmpeg/ffprobe locais não encontrados para o teste.");
        var directory = Path.Combine(Path.GetTempPath(), "simneo-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var sample = Path.Combine(directory, "sample-4x3.mp4");
        await CreateSampleAsync(sample, 640, 480);
        var destination = Path.Combine(directory, "exportado.mp4");
        var progress = new List<int>();
        await Mp4Exporter.ExportAsync(Ffmpeg, Ffprobe, sample, destination, 2, new SyncProgress(progress.Add), rtspInput: false);
        Assert.True(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(directory, "*.partial-*"));
        Assert.Equal(100, progress[^1]); Assert.Contains(progress, p => p is > 0 and < 100);
        var info = new ProcessStartInfo { FileName = Ffprobe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height,display_aspect_ratio,sample_aspect_ratio", "-of", "json", destination }) info.ArgumentList.Add(argument);
        using var probe = Process.Start(info)!;
        var json = await probe.StandardOutput.ReadToEndAsync(); await probe.WaitForExitAsync();
        using var document = JsonDocument.Parse(json);
        var stream = document.RootElement.GetProperty("streams")[0];
        Assert.Equal("h264", stream.GetProperty("codec_name").GetString());
        Assert.Equal(640, stream.GetProperty("width").GetInt32()); Assert.Equal(480, stream.GetProperty("height").GetInt32());
        Assert.Equal("16:9", stream.GetProperty("display_aspect_ratio").GetString());
        // Sem normalizar a proporção, o fluxo é copiado como está e nem precisa do ffprobe.
        var rawDestination = Path.Combine(directory, "copiado-como-esta.mp4");
        await Mp4Exporter.ExportAsync(Ffmpeg, "", sample, rawDestination, 2, null, rtspInput: false, normalizeAspect: false);
        Assert.True(File.Exists(rawDestination));
        var rawInfo = new ProcessStartInfo { FileName = Ffprobe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height,display_aspect_ratio", "-of", "json", rawDestination }) rawInfo.ArgumentList.Add(argument);
        using var rawProbe = Process.Start(rawInfo)!;
        var rawJson = await rawProbe.StandardOutput.ReadToEndAsync(); await rawProbe.WaitForExitAsync();
        using var rawDocument = JsonDocument.Parse(rawJson);
        var rawStream = rawDocument.RootElement.GetProperty("streams")[0];
        Assert.Equal("h264", rawStream.GetProperty("codec_name").GetString());
        Assert.Equal("4:3", rawStream.GetProperty("display_aspect_ratio").GetString());
        var existing = await Assert.ThrowsAsync<ExportException>(() => Mp4Exporter.ExportAsync(Ffmpeg, Ffprobe, sample, destination, 2, null, rtspInput: false));
        Assert.Contains("já existe", existing.Message);
        var invalid = await Assert.ThrowsAsync<ExportException>(() => Mp4Exporter.ExportAsync(Ffmpeg, Ffprobe, sample, destination + "2.mp4", 0, null, rtspInput: false));
        Assert.Contains("Intervalo inválido", invalid.Message);
    }

    [Fact]
    public async Task Windows_job_object_kills_assigned_fake_ffmpeg_when_job_handle_closes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var exe = CopyFakeFfmpeg("silent");
        using var job = new WindowsJob();
        var info = new ProcessStartInfo { FileName = exe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var process = Process.Start(info)!;
        try
        {
            Assert.True(job.Assign(process), "O Job Object deveria aceitar o processo FFmpeg.");
            await Task.Delay(150);
            Assert.False(process.HasExited);
            job.Dispose();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(process.HasExited);
        }
        finally { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } }
    }

    [Fact]
    public async Task Ffmpeg_process_helper_assigns_children_to_shared_job_and_tracks_active_count()
    {
        if (!OperatingSystem.IsWindows()) return;
        var exe = CopyFakeFfmpeg("silent");
        var before = FfmpegProcess.ActiveCount;
        var info = new ProcessStartInfo { FileName = exe, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var process = FfmpegProcess.Start(info);
        try
        {
            Assert.True(FfmpegProcess.IsInSharedJob(process), "O processo iniciado pelo app deve pertencer ao Job Object compartilhado.");
            Assert.True(FfmpegProcess.ActiveCount >= before + 1);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } }
        await WaitUntilAsync(() => FfmpegProcess.ActiveCount <= before, 3000);
    }

}

file sealed class SyncProgress(Action<int> callback) : IProgress<int>
{
    public void Report(int value) => callback(value);
}
