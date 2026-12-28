using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;
using DvrNext.Media.Recording;

namespace DvrNext.Tests;

/// <summary>Proteção das gravações locais pela página Gravações (roadmap 0.56).</summary>
public partial class AppFlowTests
{
    [Fact]
    public async Task Playback_protects_and_unprotects_local_recordings_from_cleanup()
    {
        var root = Path.Combine(Path.GetTempPath(), "dvrnext-protect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var day = DateTime.Today.AddDays(-1).AddHours(8);
        RecordingTests.AddRecording(root, day, 20);
        RecordingTests.AddRecording(root, day.AddMinutes(10), 20);
        var ffmpeg = CopyFakeFfmpeg("file");
        using var ui = new InlineUi();
        var page = new PlaybackViewModel(_ => "pw", ffmpeg, "ffprobe", (_, path) => Task.FromResult<string?>(path), () => false, () => (root, TimeSpan.FromMinutes(5)));
        try
        {
            var device = new Device(1, new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Port = 37777, Username = "u", Channels = [new Channel(0, "Entrada")] });
            page.UpdateDevices([device]);
            page.SelectedDeviceIndex = 0; page.Channels[0].IsChecked = true; page.SourceIndex = 1;
            page.Date = day.ToString("yyyy-MM-dd");
            await page.SearchCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => page.IsReady && page.CanProtectLocal, 15000);
            Assert.False(page.IsLocalProtected);
            Assert.Equal("Proteger", page.LocalProtectionLabel);
            var files = RecordingLibrary.Scan(root);
            Assert.Equal(2, files.Count);
            Assert.All(files, f => Assert.False(f.Protected));

            page.ToggleLocalProtectionCommand.Execute(null);
            Assert.True(page.IsLocalProtected);
            Assert.Equal("Desproteger", page.LocalProtectionLabel);
            Assert.All(RecordingLibrary.Scan(root), f => Assert.True(f.Protected));
            Assert.Contains("Proteção ativada", page.Message);
            var settings = new RecordingSettings { RetentionDays = 1, MinFreeGb = RecordingSettings.MinimumFreeGbFloor };
            Assert.Empty(RecordingLibrary.PlanCleanup(RecordingLibrary.Scan(root), settings, DateTime.Now, 0, TimeSpan.Zero));

            page.ToggleLocalProtectionCommand.Execute(null);
            Assert.False(page.IsLocalProtected);
            Assert.Equal("Proteger", page.LocalProtectionLabel);
            Assert.All(RecordingLibrary.Scan(root), f => Assert.False(f.Protected));
            Assert.Contains("Proteção removida", page.Message);
        }
        finally
        {
            await page.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
