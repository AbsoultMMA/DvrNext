using System.Net;
using System.Net.Sockets;
using System.Text;
using DvrNext.App.ViewModels;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.Tests;

public sealed class HardwareTuningTests
{
    [Fact]
    public void On_card_filters_keep_the_frame_there_until_it_is_small()
    {
        var scale = FfmpegCommands.Video("rtsp://x", true, false, hardwareAccel: "vaapi", maxWidth: 640, maxHeight: 360, hardwareDevice: "/dev/dri/renderD128", maxFps: 6, gpuFrames: GpuFrameMode.Scale);
        var filter = scale[scale.IndexOf("-vf") + 1];
        Assert.StartsWith("select=", filter);
        Assert.Contains("format=nv12|vaapi,hwupload,scale_vaapi=w='min(640,iw)'", filter);
        Assert.EndsWith("hwdownload,format=nv12", filter);
        Assert.Equal("vaapi=dvr:/dev/dri/renderD128", scale[scale.IndexOf("-init_hw_device") + 1]);
        Assert.Equal("dvr", scale[scale.IndexOf("-hwaccel_device") + 1]);
        Assert.True(scale.IndexOf("-hwaccel_output_format") < scale.IndexOf("-i"));

        var drop = FfmpegCommands.Video("rtsp://x", true, false, hardwareAccel: "d3d11va", maxFps: 6, gpuFrames: GpuFrameMode.Drop);
        Assert.Equal("d3d11", drop[drop.IndexOf("-hwaccel_output_format") + 1]);
        Assert.Matches("^select=.*,hwdownload,", drop[drop.IndexOf("-vf") + 1]);
        // Sem placa, nada disso vale.
        Assert.DoesNotContain("-hwaccel_output_format", FfmpegCommands.Video("rtsp://x", false, false, gpuFrames: GpuFrameMode.Scale));
    }

    [Fact]
    public void Wrong_picture_from_the_driver_is_refused()
    {
        const int half = 64 * 36;
        var good = new byte[half * 2];
        for (var i = 0; i < half; i++) { good[i] = (byte)(i % 200 + 2); good[half + i] = (byte)(i % 200); }
        Assert.True(HardwareTuning.SameImage(good));
        Array.Clear(good, 0, half);
        Assert.False(HardwareTuning.SameImage(good));
        Assert.False(HardwareTuning.SameImage([]));
        Assert.Equal(140, HardwareTuning.ParseCpuTime("bench: utime=0.125s stime=0.015s rtime=0.200s")!.Value, 3);
        Assert.Null(HardwareTuning.ParseCpuTime("frame=1"));
    }

    [Fact]
    public void Processor_choice_is_only_for_the_small_h264_stream()
    {
        var target = LiveTarget.Full with { SmallOnCpu = true };
        Assert.True(LiveSlotViewModel.LiveSpec.For(QualityMode.Sd, target).Cpu);
        Assert.False(LiveSlotViewModel.LiveSpec.For(QualityMode.Sd, target, subIsHevc: true).Cpu);
        Assert.False(LiveSlotViewModel.LiveSpec.For(QualityMode.Hd, target).Cpu);
        Assert.True(LiveSlotViewModel.LiveSpec.For(QualityMode.Hd, target with { Substream = true }).Cpu);
    }

    [Fact]
    public void Light_mode_skips_the_loop_filter_only_without_the_card()
    {
        var small = new LiveTarget(480, 270, 12);
        Assert.False(LiveSlotViewModel.LiveSpec.For(QualityMode.Hd, small).Rough);
        Assert.True(LiveSlotViewModel.LiveSpec.For(QualityMode.Hd, small, decodedOnCpu: true).Rough);
        Assert.False(LiveSlotViewModel.LiveSpec.For(QualityMode.Hd, small with { Fps = 0 }, decodedOnCpu: true).Rough);
        var args = FfmpegCommands.Video("rtsp://x", false, false, skipLoopFilter: true);
        Assert.True(args.IndexOf("-skip_loop_filter") < args.IndexOf("-i"));
        Assert.Contains("-fpsprobesize", args);
        // Sem isto, o FFmpeg repete quadros para completar uma taxa que não mediu.
        Assert.Equal("passthrough", args[args.IndexOf("-fps_mode") + 1]);
        Assert.DoesNotContain("-fpsprobesize", FfmpegCommands.Video("rtsp://x", false, playback: true));
    }

    [Theory]
    [InlineData("nv12(tv, bt709, progressive), 640x360", FrameColor.Bt709)]
    [InlineData("nv12(pc, bt470bg/unknown/unknown, progressive), 640x360", FrameColor.Bt601Full)]
    [InlineData("nv12(progressive), 640x360", FrameColor.Bt601)]
    [InlineData("nv12, 640x360", FrameColor.Bt601)]
    public void Colors_come_from_the_output_description(string text, FrameColor expected) =>
        Assert.Equal(expected, Nv12Colors.Parse("  Stream #0:0: Video: rawvideo (NV12 / 0x3231564E), " + text));

    [Fact]
    public void Many_cameras_do_not_wait_for_new_threads()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        try { MediaThreads.Reserve(); ThreadPool.GetMinThreads(out var reserved, out var sameIo); Assert.True(reserved >= 200); Assert.Equal(io, sameIo); }
        finally { ThreadPool.SetMinThreads(workers, io); }
    }

    [Fact]
    public void NV12_photo_uses_the_last_drawn_frame_and_not_the_newest_decoded_one()
    {
        const int width = 16, height = 16;
        byte[] Frame(byte luma)
        {
            var bytes = new byte[width * height * 3 / 2];
            Array.Fill(bytes, luma, 0, width * height);
            Array.Fill(bytes, (byte)128, width * height, width * height / 2);
            return bytes;
        }
        void Publish(VideoFrameBuffer frames, byte luma)
        {
            var frame = Frame(luma);
            frame.CopyTo(frames.GetBackBuffer(frame.Length), 0);
            frames.Publish(width, height, 1, FrameColor.Bt601);
        }

        var source = new VideoFrameBuffer();
        Publish(source, 16);
        var viewed = Frame(16);
        var image = new Nv12Image(source, width, height);
        foreach (var onCard in new[] { false, true })
        {
            image.RefreshForTest(onCard);
            Publish(source, 200);
            var photo = PhotoCapture.Copy(image);
            Assert.NotNull(photo);
            Assert.Equal(Nv12Colors.ToBgra(viewed, width, height, FrameColor.Bt601), photo.Pixels);
            image.RefreshForTest(onCard);
            var next = PhotoCapture.Copy(image);
            Assert.Equal(Nv12Colors.ToBgra(Frame(200), width, height, FrameColor.Bt601), next!.Pixels);
            Publish(source, 16);
        }
    }

    [Fact]
    public void Shader_and_processor_give_the_same_colors()
    {
        using var surface = SkiaSharp.SKSurface.Create(DvrNext.App.Services.Nv12Image.CheckInfo);
        Assert.True(DvrNext.App.Services.Nv12Image.ConvertsWell(surface));
    }

    /// <summary>O NV12 convertido aqui tem as mesmas cores que o FFmpeg entregava em BGRA.</summary>
    [Theory]
    [InlineData("tv", "smpte170m", 64)]
    [InlineData("tv", "bt709", 64)]
    [InlineData("pc", "bt709", 64)]
    public async Task Compact_video_keeps_the_colors(string range, string matrix, int side)
    {
        var ffmpeg = FfmpegLocator.FindFfmpeg();
        var sample = Path.Combine(Directory.CreateTempSubdirectory("dvrnext-cor-").FullName, "cor.mkv");
        using (var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg,
            $"-loglevel error -f lavfi -i smptebars=s={side * 4}x{side * 4}:d=0.4 -vf scale=out_range={range}:out_color_matrix={matrix},format=yuv420p,setparams=range={range}:colorspace={matrix} -c:v ffv1 \"{sample}\"") { CreateNoWindow = true })!)
        {
            await make.WaitForExitAsync();
            Assert.Equal(0, make.ExitCode);
        }
        async Task<(byte[] Pixels, FrameInfo Info)> Decode(bool nv12)
        {
            await using var player = new RtspVideoPlayer(ffmpeg, sample, false, playback: true, generation: 1, rtspInput: false, nv12: nv12);
            await player.RunAsync(CancellationToken.None);
            var pixels = new byte[player.Frames.Peek()!.Value.ByteCount];
            Assert.True(player.Frames.CopyLatest(pixels, out var info));
            return (nv12 ? Nv12Colors.ToBgra(pixels, info.Width, info.Height, info.Color) : pixels, info);
        }
        var (compact, compactInfo) = await Decode(true);
        var (common, _) = await Decode(false);
        // Faixa completa: o FFmpeg pode entregar já na limitada; vale o que ele declarar, e as cores abaixo confirmam.
        if (range == "tv") Assert.Equal(matrix == "bt709" ? FrameColor.Bt709 : FrameColor.Bt601, compactInfo.Color);
        Assert.Equal(common.Length, compact.Length);
        var average = common.Select((value, i) => Math.Abs(value - compact[i])).Average();
        Assert.True(average < 3, $"Diferença média de cor: {average:0.0}");
    }

    /// <summary>Pacotes que chegam juntos seguem juntos, sem mudar nenhum byte e sem segurar o que chegou sozinho.</summary>
    [Fact]
    public async Task Relay_sends_a_burst_at_once_and_unchanged()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        await using var proxy = RtspCountingProxy.Start($"rtsp://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/x");
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        using var upstream = await server.AcceptTcpClientAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.GetStream().WriteAsync("PLAY rtsp://x RTSP/1.0\r\n\r\n"u8.ToArray(), timeout.Token);
        await upstream.GetStream().ReadExactlyAsync(new byte[26], timeout.Token);

        var random = new Random(7);
        var expected = new MemoryStream();
        for (var i = 0; i < 200; i++)
        {
            var body = new byte[i == 50 ? 65535 : random.Next(0, 1500)];
            random.NextBytes(body);
            expected.Write([(byte)'$', 0, (byte)(body.Length >> 8), (byte)body.Length]);
            expected.Write(body);
            if (i == 100) expected.Write(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 9\r\n\r\n"));
        }
        var sending = upstream.GetStream().WriteAsync(expected.ToArray(), timeout.Token);
        var received = new byte[expected.Length];
        await client.GetStream().ReadExactlyAsync(received, timeout.Token);
        await sending;
        Assert.Equal(expected.ToArray(), received);
        Assert.True(proxy.SampleKbps() >= 0);

        byte[] single = [(byte)'$', 0, 0, 3, 1, 2, 3];
        await upstream.GetStream().WriteAsync(single, timeout.Token);
        var alone = new byte[7];
        await client.GetStream().ReadExactlyAsync(alone, timeout.Token);
        Assert.Equal(single, alone);
    }
}
