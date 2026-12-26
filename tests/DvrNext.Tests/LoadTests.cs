using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Media;

namespace DvrNext.Tests;

public sealed class LoadTests
{
    [Theory]
    [InlineData(480, 270, 180, 480, 270)]
    [InlineData(500, 281, 180, 480, 270)]   // até 10% de ampliação não troca de tamanho
    [InlineData(480, 270, 360, 640, 360)]
    [InlineData(1920, 1080, 360, 1920, 1080)]
    [InlineData(3840, 2160, 360, 1920, 1080)]
    [InlineData(1200, 270, 180, 480, 270)]  // tile largo e baixo: quem limita é a altura
    [InlineData(300, 900, 180, 480, 270)]   // tile estreito: um vídeo 4:3 precisa de 225 linhas
    public void Picture_size_follows_the_tile(double width, double height, int minimum, int expectedWidth, int expectedHeight) =>
        Assert.Equal(new LiveTarget(expectedWidth, expectedHeight), LiveTarget.ForTile(width, height, minimum));

    [Fact]
    public void Governor_ignores_short_peaks_and_waits_longer_after_a_relapse()
    {
        var governor = new LoadGovernor();
        var clock = 0;
        int Run(double cpu, int seconds) { for (var end = clock + seconds; clock < end; clock += 5) governor.Update(cpu, TimeSpan.FromSeconds(clock)); return governor.Level; }
        Assert.Equal(0, Run(95, 15)); Assert.Equal(0, Run(70, 10)); Assert.Equal(0, Run(95, 15));
        Assert.Equal(1, Run(95, 10));
        Assert.Equal(1, Run(30, 295)); Assert.Equal(0, Run(30, 15));
        Assert.Equal(1, Run(95, 25));
        Assert.Equal(1, Run(30, 590)); Assert.Equal(0, Run(30, 20)); // depois da recaída, o dobro do tempo
    }

    [Fact]
    public void Linux_cpu_line_is_understood()
    {
        Assert.Equal((90UL, 200UL), SystemLoad.ParseProcStat("cpu  50 0 50 80 10 5 5 0 0 0"));
        Assert.Null(SystemLoad.ParseProcStat("intr 1 2 3 4 5 6"));
    }

    [Fact]
    public void Frame_limit_is_only_used_in_lite_mode()
    {
        Assert.DoesNotContain(FfmpegCommands.Video("rtsp://x", false, false), a => a.Contains("select", StringComparison.Ordinal));
        var lite = FfmpegCommands.Video("rtsp://x", false, false, maxFps: 12);
        Assert.StartsWith("select=", lite[lite.IndexOf("-vf") + 1]);
        Assert.Equal("passthrough", lite[lite.IndexOf("-fps_mode") + 1]);
    }
}
