using System.Diagnostics;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Live;
using DvrNext.Media.Recording;

namespace DvrNext.Tests;

public class RecordingTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0);

    private static string TempFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dvrnext-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    // 24/12/2026 é quinta-feira.
    [Theory]
    [InlineData(RecordingMode.Off, RecordingCamera.EveryDay, 0, 0, "2026-12-24 12:00", false)]
    [InlineData(RecordingMode.Continuous, 0, 0, 0, "2026-12-24 12:00", true)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 480, 1080, "2026-12-24 08:00", true)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 480, 1080, "2026-12-24 18:00", false)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 480, 1080, "2026-12-26 12:00", false)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 1080, 360, "2026-12-25 23:00", true)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 1080, 360, "2026-12-26 05:59", true)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 1080, 360, "2026-12-26 06:00", false)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 1080, 360, "2026-12-27 23:00", false)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.WorkDays, 1080, 360, "2026-12-28 05:00", false)]
    [InlineData(RecordingMode.Schedule, RecordingCamera.Weekend, 600, 600, "2026-12-26 03:00", true)]
    public void Schedule_covers_midnight_and_counts_the_day_it_started(RecordingMode mode, int days, int start, int end, string now, bool expected)
    {
        var camera = new RecordingCamera { Mode = mode, Days = days, StartMinute = start, EndMinute = end };
        Assert.Equal(expected, camera.ShouldRecord(DateTime.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void Settings_round_trip_and_never_accept_unsafe_limits()
    {
        Assert.Empty(RecordingSettings.Parse(null).Cameras);
        var parsed = RecordingSettings.Parse("""{"segment_minutes":0,"retention_days":-5,"min_free_gb":0,"cameras":[{"device":1,"channel":2,"mode":9,"start":5000}]}""");
        Assert.Equal((1, 0, RecordingSettings.MinimumFreeGbFloor), (parsed.SegmentMinutes, parsed.RetentionDays, parsed.MinFreeGb));
        Assert.Equal(RecordingMode.Off, parsed.Cameras[0].Mode);
        Assert.Equal(1439, parsed.Cameras[0].StartMinute);
        parsed.Cameras[0].Mode = RecordingMode.Schedule;
        Assert.Equal(RecordingMode.Schedule, parsed.Clone().Cameras[0].Mode);
    }

    private static List<RecordingFile> Hourly(int count, long bytes = Gb) =>
        [.. Enumerable.Range(1, count).Select(h => new RecordingFile($"f{h}", 1, 0, Now.AddHours(-h), bytes))];

    [Fact]
    public void Cleanup_removes_only_the_oldest_files_needed_by_each_limit()
    {
        var recent = TimeSpan.FromMinutes(10);
        var files = Hourly(48);
        Assert.Empty(RecordingLibrary.PlanCleanup(files, new RecordingSettings(), Now, 100 * Gb, recent));
        Assert.Equal(24, RecordingLibrary.PlanCleanup(files, new RecordingSettings { RetentionDays = 1 }, Now, 100 * Gb, recent).Count);
        var bySize = RecordingLibrary.PlanCleanup(files, new RecordingSettings { MaxGb = 45 }, Now, 100 * Gb, recent);
        Assert.Equal(["f48", "f47", "f46"], bySize.Select(f => f.Path));
        Assert.Equal(["f48", "f47"], RecordingLibrary.PlanCleanup(files, new RecordingSettings { MinFreeGb = 20 }, Now, 18 * Gb, recent).Select(f => f.Path));
        Assert.Empty(RecordingLibrary.PlanCleanup(files, new RecordingSettings { MinFreeGb = 20 }, Now, null, recent));
    }

    [Fact]
    public void Protected_recordings_survive_every_limit_and_do_not_push_out_new_ones()
    {
        var recent = TimeSpan.FromMinutes(10);
        List<RecordingFile> files = [.. Hourly(48).Select(f => f with { Protected = f.Path is "f48" or "f47" })];
        var plan = RecordingLibrary.PlanCleanup(files, new RecordingSettings { MaxGb = 45, MinFreeGb = 5 }, Now, 100 * Gb, recent);
        Assert.Equal(["f46"], plan.Select(f => f.Path));
        Assert.DoesNotContain(RecordingLibrary.PlanCleanup(files, new RecordingSettings { MinFreeGb = 500 }, Now, 0, recent), f => f.Protected);
    }

    internal static string AddRecording(string root, DateTime start, int seconds, byte format = 1, bool withStsd = true, long device = 1)
    {
        static byte[] Box(string type, params byte[] body) => [0, 0, 0, (byte)(8 + body.Length), .. System.Text.Encoding.ASCII.GetBytes(type), .. body];
        var folder = RecordingLibrary.Prepare(root, new RecordingFolderInfo(device, 0, "Loja d'Ana", "Entrada"), start);
        var path = Path.Combine(folder, start.ToString("yyyy-MM-dd"), start.ToString("HH-mm-ss") + ".mp4");
        var description = new byte[94]; description[0] = format;
        var stbl = withStsd ? Box("stbl", Box("stsd", description)) : Box("stbl");
        var init = Box("moov", Box("trak", Box("mdia", Box("minf", stbl))));
        File.WriteAllBytes(path, [.. Box("ftyp", new byte[8]), .. init, .. Box("moof", Box("traf", Box("trun", 0, 0, 0, 0, 0, 0, 0, 1))), .. Box("mdat", 1)]);
        File.SetLastWriteTime(path, start.AddSeconds(seconds));
        return path;
    }

    [Fact]
    public void Protection_is_kept_on_disk_and_respected_even_if_set_after_the_plan()
    {
        var root = TempFolder(); var old = Now.AddDays(-3);
        var kept = AddRecording(root, old, 60); var removed = AddRecording(root, old.AddMinutes(1), 60);
        var plan = RecordingLibrary.PlanCleanup(RecordingLibrary.Scan(root), new RecordingSettings { RetentionDays = 1 }, Now, 100 * Gb, TimeSpan.FromMinutes(10));
        Assert.Equal(2, plan.Count);
        RecordingLibrary.SetProtected(plan[0], true);
        Assert.Equal(1, RecordingLibrary.Delete(plan).Count);
        Assert.True(File.Exists(kept)); Assert.False(File.Exists(removed));
        Assert.True(Assert.Single(RecordingLibrary.Scan(root)).Protected);
        RecordingLibrary.SetProtected(plan[0], false);
        Assert.False(Assert.Single(RecordingLibrary.Scan(root)).Protected);
    }

    [Fact]
    public void A_recording_in_progress_shows_its_current_size()
    {
        var root = TempFolder(); var now = DateTime.Now;
        var folder = RecordingLibrary.Prepare(root, new RecordingFolderInfo(1, 0, "Loja", "Entrada"), now);
        using var open = new FileStream(Path.Combine(folder, now.ToString("yyyy-MM-dd"), now.ToString("HH-mm-ss") + ".mp4"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        open.Write(new byte[1000]); open.Flush();
        Assert.Equal(1000, Assert.Single(RecordingLibrary.ScanDay(root, 1, 0, DateOnly.FromDateTime(now))).Bytes);
    }

    [Fact]
    public void Spans_end_at_the_last_write_or_fall_back_when_the_file_was_copied()
    {
        var copied = Now.AddDays(30);
        List<RecordingFile> files =
        [
            new("normal", 1, 0, Now, 1) { Written = Now.AddMinutes(4) },
            new("copiado", 1, 0, Now.AddMinutes(5), 1) { Written = copied },
            new("ultimo", 1, 0, Now.AddMinutes(9), 1) { Written = copied },
        ];
        Assert.Equal([Now.AddMinutes(4), Now.AddMinutes(9), Now.AddMinutes(14)], RecordingLibrary.Spans(files, TimeSpan.FromMinutes(5)).Select(s => s.End));
    }

    [Fact]
    public async Task Clip_joins_files_across_midnight_and_refuses_a_format_change()
    {
        var root = TempFolder(); var ffmpeg = AppFlowTests.CopyFakeFfmpeg("live"); var output = Path.Combine(root, "corte.mp4");
        var midnight = new DateTime(2026, 12, 24);
        AddRecording(root, midnight.AddMinutes(-1), 120); AddRecording(root, midnight.AddMinutes(1), 60); AddRecording(root, midnight.AddMinutes(2), 60, format: 2);
        var spans = RecordingLibrary.Spans(RecordingLibrary.Scan(root), TimeSpan.FromMinutes(1));

        await ClipExporter.ExportAsync(ffmpeg, spans, midnight.AddSeconds(-30), midnight.AddSeconds(90), output, default);
        var lines = File.ReadAllLines(output);
        Assert.Equal(5, lines.Length);
        Assert.Contains("Loja d'\\''Ana", lines[1]);
        Assert.Equal(("inpoint 30", "outpoint 30"), (lines[2], lines[4]));
        Assert.False(File.Exists(output + ".txt"));

        var change = await Assert.ThrowsAsync<MediaException>(() => ClipExporter.ExportAsync(ffmpeg, spans, midnight, midnight.AddSeconds(150), output, default));
        Assert.Contains("00:02:00", change.Message);
        await Assert.ThrowsAsync<MediaException>(() => ClipExporter.ExportAsync(ffmpeg, spans, midnight.AddHours(5), midnight.AddHours(6), output, default));
        await Assert.ThrowsAsync<MediaException>(() => ClipExporter.ExportAsync(ffmpeg, spans, midnight, midnight.AddHours(3), output, default));
    }

    [Fact]
    public async Task Clip_export_skips_a_file_without_a_video_description()
    {
        var root = TempFolder(); var ffmpeg = AppFlowTests.CopyFakeFfmpeg("live"); var output = Path.Combine(root, "corte.mp4");
        var midnight = new DateTime(2026, 12, 24);
        var valid = AddRecording(root, midnight, 60);
        var missing = AddRecording(root, midnight.AddMinutes(1), 60, withStsd: false);
        var spans = RecordingLibrary.Spans(RecordingLibrary.Scan(root), TimeSpan.FromMinutes(1));
        await ClipExporter.ExportAsync(ffmpeg, spans, midnight, midnight.AddMinutes(2), output, default);
        var list = File.ReadAllText(output);
        Assert.Contains(Path.GetFileName(valid), list);
        Assert.DoesNotContain(Path.GetFileName(missing), list);
    }

    [Fact]
    public async Task Clip_export_includes_a_regular_mp4_like_a_backfilled_gap()
    {
        var root = TempFolder(); var ffmpeg = AppFlowTests.CopyFakeFfmpeg("live"); var output = Path.Combine(root, "corte.mp4");
        var midnight = new DateTime(2026, 12, 24);
        var fragmented = AddRecording(root, midnight, 60);
        static byte[] Box(string type, params byte[] body) => [0, 0, 0, (byte)(8 + body.Length), .. System.Text.Encoding.ASCII.GetBytes(type), .. body];
        var folder = RecordingLibrary.Prepare(root, new RecordingFolderInfo(1, 0, "Loja d'Ana", "Entrada"), midnight);
        var regular = Path.Combine(folder, "2026-12-24", "00-01-00.mp4");
        var description = new byte[94]; description[0] = 1;
        var init = Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", Box("stsd", description))))));
        // MP4 comum (moov antes do mdat), como o trecho copiado do DVR para completar uma falha.
        File.WriteAllBytes(regular, [.. Box("ftyp", new byte[8]), .. init, .. Box("mdat", new byte[16])]);
        File.SetLastWriteTime(regular, midnight.AddMinutes(2));
        var spans = RecordingLibrary.Spans(RecordingLibrary.Scan(root), TimeSpan.FromMinutes(1));
        await ClipExporter.ExportAsync(ffmpeg, spans, midnight, midnight.AddMinutes(2), output, default);
        var list = File.ReadAllText(output);
        Assert.Contains(Path.GetFileName(fragmented), list);
        Assert.Contains(Path.GetFileName(regular), list);
    }

    [Fact]
    public void Video_description_ignores_bitrate_hint_but_keeps_video_parameters()
    {
        static byte[] U32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
        static byte[] Box(string type, params byte[][] parts) => [.. U32((uint)(8 + parts.Sum(p => p.Length))), .. System.Text.Encoding.ASCII.GetBytes(type), .. parts.SelectMany(p => p)];
        static byte[] Entry(byte[] avcC, byte[]? btrt)
        {
            var body = new List<byte>(); body.AddRange(System.Text.Encoding.ASCII.GetBytes("avc1")); body.AddRange(new byte[78]); body.AddRange(Box("avcC", avcC));
            if (btrt is not null) body.AddRange(Box("btrt", btrt));
            return [.. U32((uint)(4 + body.Count)), .. body];
        }
        static byte[] Init(byte[] entry) => [.. Box("ftyp", new byte[8]), .. Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", Box("stsd", [.. U32(0), .. U32(1), .. entry]))))))];
        var avcC = new byte[16]; for (var i = 0; i < avcC.Length; i++) avcC[i] = (byte)(i + 1);
        var withoutHint = Mp4Fragments.VideoDescription(Init(Entry(avcC, null)));
        var withHint = Mp4Fragments.VideoDescription(Init(Entry(avcC, new byte[12])));
        Assert.NotNull(withoutHint); Assert.Equal(withoutHint, withHint);
        var other = avcC.ToArray(); other[2] ^= 1;
        Assert.NotEqual(withoutHint, Mp4Fragments.VideoDescription(Init(Entry(other, null))));
    }

    [Fact]
    public void Find_recovers_one_file_by_start_without_scanning_the_day()
    {
        var root = TempFolder();
        var path = AddRecording(root, Now, 60);
        var found = RecordingLibrary.Find(root, 1, 0, Now);
        Assert.NotNull(found);
        Assert.Equal((path, Now, false, false), (found!.Path, found.Start, found.Protected, found.Compacted));
        RecordingLibrary.SetProtected(found, true);
        Assert.True(RecordingLibrary.Find(root, 1, 0, Now)!.Protected);
        Assert.Null(RecordingLibrary.Find(root, 1, 0, Now.AddMinutes(1)));
        Assert.Null(RecordingLibrary.Find(root, 9, 0, Now));
    }

    [Fact]
    public void Renamed_camera_folder_is_still_found_by_its_marker()
    {
        var root = TempFolder();
        var path = AddRecording(root, Now, 60);
        var dayFolder = Path.GetDirectoryName(path)!; var cameraFolder = Path.GetDirectoryName(dayFolder)!;
        var renamed = cameraFolder + " renomeada"; Directory.Move(cameraFolder, renamed);
        var found = Assert.Single(RecordingLibrary.ScanDay(root, 1, 0, DateOnly.FromDateTime(Now)));
        Assert.Equal(path.Replace(cameraFolder, renamed), found.Path);
        Assert.NotNull(RecordingLibrary.Find(root, 1, 0, Now));
    }

    [Fact]
    public void Cleanup_never_touches_files_that_may_still_be_recording()
    {
        List<RecordingFile> files = [new("velho", 1, 0, Now.AddMinutes(-30), Gb), new("atual", 1, 0, Now.AddMinutes(-3), Gb), new("futuro", 1, 0, Now.AddHours(2), Gb)];
        var plan = RecordingLibrary.PlanCleanup(files, new RecordingSettings { MinFreeGb = 500 }, Now, 0, RecordingService.ProtectRecent(new RecordingSettings()));
        Assert.Equal(["velho"], plan.Select(f => f.Path));
    }

    [Fact]
    public void Scan_sees_only_recordings_so_the_cleanup_cannot_delete_other_files()
    {
        var root = TempFolder();
        var info = new RecordingFolderInfo(1, 0, "Loja: Centro", "Entrada/Saída 100%");
        var folder = RecordingLibrary.Prepare(root, info, Now);
        var day = Path.Combine(folder, "2026-12-24");
        File.WriteAllBytes(Path.Combine(day, "08-00-00.mp4"), new byte[7]);
        string[] foreign =
        [
            Path.Combine(root, "ferias.mp4"), Path.Combine(folder, "08-00-00.mp4"), Path.Combine(day, "ferias.mp4"),
            Path.Combine(day, "08-00-00.txt"), Path.Combine(day, "25-00-00.mp4"),
        ];
        foreach (var path in foreign) File.WriteAllText(path, "x");
        var unmarked = Directory.CreateDirectory(Path.Combine(root, "Minhas fotos", "2020-01-01")).FullName;
        File.WriteAllText(Path.Combine(unmarked, "08-00-00.mp4"), "x");

        var files = RecordingLibrary.Scan(root);
        var only = Assert.Single(files);
        Assert.Equal((1L, (ushort)0, new DateTime(2026, 12, 24, 8, 0, 0), 7L), (only.Device, only.Channel, only.Start, only.Bytes));
        RecordingLibrary.Delete(RecordingLibrary.PlanCleanup(files, new RecordingSettings { RetentionDays = 1 }, Now.AddYears(1), 0, TimeSpan.FromMinutes(10)));
        RecordingLibrary.RemoveEmptyDays(root, Now.AddYears(1));
        Assert.Empty(RecordingLibrary.Scan(root));
        Assert.All(foreign, path => Assert.True(File.Exists(path)));
        Assert.True(File.Exists(Path.Combine(unmarked, "08-00-00.mp4")));
        Assert.False(Directory.Exists(Path.Combine(folder, "2026-12-25")));
    }

    [Fact]
    public void Record_arguments_copy_video_and_flush_every_fragment()
    {
        var args = FfmpegCommands.RecordSegments("rtsp://x/y", RecordingLibrary.SegmentPattern, 300);
        Assert.DoesNotContain("-nostdin", args);
        Assert.Equal("copy", args[args.IndexOf("-c:v") + 1]);
        Assert.Equal("300", args[args.IndexOf("-segment_time") + 1]);
        Assert.Contains("flush_packets=1", args[args.IndexOf("-segment_format_options") + 1]);
        Assert.Equal(RecordingLibrary.SegmentPattern, args[^1]);
    }

    [Fact]
    public void Delete_returns_the_files_that_left_for_the_in_memory_index()
    {
        var root = TempFolder(); var old = Now.AddDays(-3);
        var kept = AddRecording(root, old, 60); var removed = AddRecording(root, old.AddMinutes(1), 60);
        var removedBytes = new FileInfo(removed).Length;
        var files = RecordingLibrary.Scan(root);
        RecordingLibrary.SetProtected(files.Single(f => f.Path == kept), true);
        var (count, bytes) = RecordingLibrary.Delete(files, out var deleted);
        Assert.Equal((1, removedBytes), (count, bytes));
        Assert.Equal(removed, Assert.Single(deleted).Path);
        Assert.True(File.Exists(kept)); Assert.False(File.Exists(removed));
    }

    [Fact]
    public async Task Low_disk_does_not_rescan_the_library_on_every_space_check()
    {
        var root = TempFolder(); var clock = Now;
        var day = Path.Combine(RecordingLibrary.Prepare(root, new RecordingFolderInfo(1, 0, "DVR", "Entrada"), Now), "2026-12-23");
        Directory.CreateDirectory(day);
        var first = Path.Combine(day, "10-00-00.mp4"); File.WriteAllBytes(first, new byte[10]);
        File.WriteAllBytes(Path.ChangeExtension(first, ".keep"), []);
        var policy = new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(25), SpaceCheckInterval = TimeSpan.FromMilliseconds(80), CleanupInterval = TimeSpan.FromMinutes(10) };
        await using var service = new RecordingService(_ => null, () => "ffmpeg", policy: policy, now: () => clock, freeBytes: _ => 1024L, memoryPath: root + ".json");
        service.Apply(new RecordingSettings { Folder = root, RetentionDays = 30, MinFreeGb = 2 }, []);
        await Until(() => service.Snapshot.UsedBytes == 10, "A pasta deveria ter sido lida.");
        var second = Path.Combine(day, "10-01-00.mp4"); File.WriteAllBytes(second, new byte[8]);
        File.WriteAllBytes(Path.ChangeExtension(second, ".keep"), []);
        clock = clock.AddSeconds(1);
        await Task.Delay(400);
        Assert.Equal(10, service.Snapshot.UsedBytes);
        clock = clock.AddMinutes(11);
        await Until(() => service.Snapshot.UsedBytes == 18, "Passado o intervalo de limpeza, a pasta volta a ser lida.");

        static async Task Until(Func<bool> condition, string message)
        {
            for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(25);
            Assert.True(condition(), message);
        }
    }

    [Theory]
    [InlineData("method DESCRIBE failed: 401 Unauthorized", VideoFailureKind.Authentication)]
    [InlineData("Error during demuxing: Connection timed out", VideoFailureKind.Timeout)]
    [InlineData("", VideoFailureKind.Other)]
    public void Failures_use_the_same_classification_as_the_player(string text, VideoFailureKind expected) =>
        Assert.Equal(expected, RtspVideoPlayer.ClassifyFailure(text, 0, playback: false).Kind);
}

public partial class AppFlowTests
{
    private static readonly RecordingPolicy FastRecording = new()
    {
        FirstFrameTimeout = TimeSpan.FromSeconds(8), StallTimeout = TimeSpan.FromMilliseconds(700), StopGrace = TimeSpan.FromSeconds(3),
        RetryDelays = [TimeSpan.FromMilliseconds(1100)], Tick = TimeSpan.FromMilliseconds(50), SpaceCheckInterval = TimeSpan.FromMilliseconds(100), AlertAfter = TimeSpan.FromSeconds(30),
    };

    private static Device RecordingDevice(params string[] channels) =>
        new(1, new DeviceDraft { Name = "DVR Local", Address = "127.0.0.1", Channels = [.. channels.Select((n, i) => new Channel((ushort)i, n))] });

    private static RecordingSettings ContinuousSettings(string folder, params ushort[] channels) => new()
    {
        Folder = folder, MinFreeGb = 2, Cameras = [.. channels.Select(c => new RecordingCamera { Device = 1, Channel = c, Mode = RecordingMode.Continuous, Hd = c == 0 })],
    };

    private static RecordingService NewRecorder(FakeFfmpegEnvironment ffmpeg, Func<string, long?>? free = null, RecordingPolicy? policy = null)
    {
        var path = Environment.GetEnvironmentVariable("DVRNEXT_FFMPEG")!;
        Assert.StartsWith(ffmpeg.Directory, path);
        return new RecordingService(_ => "test-only", () => path, 554, policy ?? FastRecording, freeBytes: free ?? (_ => 500L * 1024 * 1024 * 1024));
    }

    private static int QuitCount(FakeFfmpegEnvironment ffmpeg) => Directory.GetFiles(ffmpeg.Directory, "quit-*.log").Length;

    [Fact]
    public async Task Recording_service_records_chosen_cameras_and_closes_files_cleanly()
    {
        using var ffmpeg = new FakeFfmpegEnvironment();
        var folder = Path.GetDirectoryName(TempDb())!;
        await using var service = NewRecorder(ffmpeg);
        service.Apply(ContinuousSettings(folder, 0, 1), [RecordingDevice("Entrada", "Caixa", "Pátio")]);
        await WaitUntilAsync(() => service.Snapshot is { Wanted: 2, Recording: 2 });
        var attempts = ReadLiveAttempts(ffmpeg.Directory);
        Assert.Equal(["1:main", "2:sub"], attempts.Select(a => $"{a.Channel}:{a.Quality}").Order());
        Assert.Equal(2, RecordingLibrary.Scan(folder).Count);

        // Tirar uma câmera não interrompe a outra.
        service.ApplySettings(ContinuousSettings(folder, 0));
        await WaitUntilAsync(() => service.Snapshot is { Wanted: 1, Recording: 1 } && QuitCount(ffmpeg) == 1);
        Assert.Equal(2, ReadLiveAttempts(ffmpeg.Directory).Count);
        service.RestartDevice(1);
        await WaitUntilAsync(() => ReadLiveAttempts(ffmpeg.Directory).Count == 3 && service.Snapshot.Recording == 1);
        await service.DisposeAsync();
        Assert.Equal(3, QuitCount(ffmpeg));
        await WaitForFakeProcessesToExitAsync(ffmpeg.Directory);
    }

    [Fact]
    public async Task Recording_restarts_when_video_stalls()
    {
        using var ffmpeg = new FakeFfmpegEnvironment("freeze");
        await using var service = NewRecorder(ffmpeg);
        service.Apply(ContinuousSettings(Path.GetDirectoryName(TempDb())!, 0), [RecordingDevice("Entrada")]);
        await WaitUntilAsync(() => ReadLiveAttempts(ffmpeg.Directory).Count >= 2, 15000);
        await service.DisposeAsync();
        await WaitForFakeProcessesToExitAsync(ffmpeg.Directory);
    }

    [Fact]
    public async Task Recording_with_refused_password_warns_at_once_and_does_not_insist()
    {
        using var ffmpeg = new FakeFfmpegEnvironment();
        File.WriteAllText(Path.Combine(ffmpeg.Directory, "deny-auth"), "");
        await using var service = NewRecorder(ffmpeg);
        service.Apply(ContinuousSettings(Path.GetDirectoryName(TempDb())!, 0), [RecordingDevice("Entrada")]);
        await WaitUntilAsync(() => service.Snapshot.Cameras is [{ Status.State: RecorderState.AuthenticationRefused, HasProblem: true }]);
        await Task.Delay(1500);
        Assert.Single(ReadLiveAttempts(ffmpeg.Directory));
        // Corrigir o cadastro tenta na hora, sem aguardar a espera longa.
        File.Delete(Path.Combine(ffmpeg.Directory, "deny-auth"));
        service.RestartDevice(1);
        await WaitUntilAsync(() => service.Snapshot is { Recording: 1, HasProblem: false });
    }

    [Fact]
    public async Task Recording_stops_on_a_full_disk_and_returns_when_space_is_freed()
    {
        using var ffmpeg = new FakeFfmpegEnvironment();
        long free = 500L * 1024 * 1024 * 1024;
        await using var service = NewRecorder(ffmpeg, _ => Interlocked.Read(ref free));
        service.Apply(ContinuousSettings(Path.GetDirectoryName(TempDb())!, 0), [RecordingDevice("Entrada")]);
        await WaitUntilAsync(() => service.Snapshot.Recording == 1);
        Interlocked.Exchange(ref free, 1024);
        await WaitUntilAsync(() => service.Snapshot is { Recording: 0, HasProblem: true, StorageProblem: not null });
        Assert.Equal(1, QuitCount(ffmpeg));
        Interlocked.Exchange(ref free, 500L * 1024 * 1024 * 1024);
        await WaitUntilAsync(() => service.Snapshot is { Recording: 1, HasProblem: false });
    }

    [Fact]
    public async Task Unusable_folder_is_reported_and_never_starts_ffmpeg()
    {
        using var ffmpeg = new FakeFfmpegEnvironment();
        var file = TempDb();
        File.WriteAllText(file, "não é pasta");
        await using var service = NewRecorder(ffmpeg);
        service.Apply(ContinuousSettings(file, 0), [RecordingDevice("Entrada")]);
        await WaitUntilAsync(() => service.Snapshot.StorageProblem is not null);
        Assert.Empty(ReadLiveAttempts(ffmpeg.Directory));
        Assert.Equal("não é pasta", File.ReadAllText(file));
    }

    [Fact]
    public async Task Recording_page_saves_restores_and_keeps_the_pc_awake()
    {
        using var ui = new InlineUi();
        using var ffmpeg = new FakeFfmpegEnvironment();
        var db = TempDb();
        SeedLocal(db, 1, "test-only", "Entrada", "Caixa");
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "vídeos");
        var sleep = new RecordingSleepBackend();
        await using (var vm = NewVm(db, sleepBackend: sleep))
        {
            await vm.InitializeAsync();
            Assert.False(vm.LocalRecording.ShouldKeepInTray);
            Assert.False(Directory.Exists(folder));
            vm.LocalRecording.Folder = folder;
            vm.LocalRecording.MinFreeGb = "2";
            vm.LocalRecording.Rows[1].ModeIndex = (int)RecordingMode.Schedule;
            vm.LocalRecording.Rows[1].Start = "25:00";
            await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
            Assert.Contains("18:00", vm.LocalRecording.Message);
            vm.LocalRecording.Rows[1].Start = "7:30";
            vm.LocalRecording.Rows[1].ModeIndex = (int)RecordingMode.Continuous;
            await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.LocalRecording.Summary == "Gravando 1 de 1" && vm.LocalRecording.Rows[1].IsRecording);
            Assert.Equal(OperatingSystem.IsWindows(), vm.LocalRecording.ShouldKeepInTray);
            await WaitLastSleepAsync(sleep, system: true, display: false);
            vm.Shutdown();
        }
        await WaitForFakeProcessesToExitAsync(ffmpeg.Directory);
        await using var reopened = NewVm(db);
        await reopened.InitializeAsync();
        Assert.Equal([0, 1], reopened.LocalRecording.Rows.Select(r => r.ModeIndex));
        Assert.Equal("07:30", reopened.LocalRecording.Rows[1].Start);
        await WaitUntilAsync(() => reopened.LocalRecording.Rows[1].IsRecording);

        // O menu do tile grava uma câmera avulsa sem mexer na configuração.
        reopened.LocalRecording.ToggleManual(1, 0);
        await WaitUntilAsync(() => reopened.LocalRecording.Rows[0].StatusText == "Gravando (manual)");
        reopened.LocalRecording.ToggleManual(1, 0);
        await WaitUntilAsync(() => !reopened.LocalRecording.Rows[0].IsRecording);

        reopened.SelectedIndex = 0;
        await reopened.ConfirmDeleteCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !reopened.LocalRecording.IsActive);
        using var store = DvrNextStore.Open(db);
        Assert.Empty(RecordingSettings.Parse(store.GetSetting(RecordingSettings.StoreKey)).Cameras);
    }

    [Fact]
    public async Task Smaller_limits_that_would_delete_videos_need_a_second_click()
    {
        using var ui = new InlineUi();
        var db = TempDb();
        SeedLocal(db, 1, "test-only", "Entrada");
        var folder = Path.Combine(Path.GetDirectoryName(db)!, "gravacoes");
        await using var vm = NewVm(db);
        await vm.InitializeAsync();
        vm.LocalRecording.Folder = folder;
        vm.LocalRecording.MinFreeGb = "2";
        await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
        var old = DateTime.Now.AddDays(-5);
        var video = Path.Combine(RecordingLibrary.Prepare(folder, new RecordingFolderInfo(1, 0, "DVR Local", "Entrada"), old), old.ToString("yyyy-MM-dd"), "10-00-00.mp4");
        File.WriteAllText(video, "x");
        vm.LocalRecording.RetentionDays = "3";
        await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
        Assert.Contains("apagados para sempre", vm.LocalRecording.Message);
        await Task.Delay(300);
        Assert.True(File.Exists(video));
        await vm.LocalRecording.SaveCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => !File.Exists(video));
    }
}
