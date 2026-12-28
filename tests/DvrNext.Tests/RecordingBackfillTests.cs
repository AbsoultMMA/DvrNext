using DvrNext.Core;
using DvrNext.Media.Recording;

namespace DvrNext.Tests;

/// <summary>Completar falhas da gravação local com as gravações do DVR.</summary>
public class RecordingBackfillTests
{
    private static Device Device(long id = 1, string name = "DVR Local", params string[] channels) =>
        new(id, new DeviceDraft { Name = name, Address = "127.0.0.1", Port = 37777, Channels = [.. channels.Select((n, i) => new Channel((ushort)i, n))] });

    private static RecordingFile Local(Device device, ushort channel, DateTime start, DateTime written) =>
        new(Path.Combine("/tmp", start.ToString("yyyy-MM-dd"), start.ToString("HH-mm-ss") + ".mp4"), device.Id, channel, start, 1024) { Written = written };

    private static Recording Dvr(ushort channel, DateTime from, DateTime to, string kind = "Timing") =>
        new(channel, Stamp.Parse(from.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)),
            Stamp.Parse(to.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)), kind);

    private static RecordingSettings Settings(int backfillDays = 1, int retentionDays = 15) => new()
    {
        BackfillDays = backfillDays, RetentionDays = retentionDays, SegmentMinutes = 5, MinFreeGb = 2,
    };

    [Fact]
    public void Planner_fills_only_the_missing_period_that_exists_in_the_dvr()
    {
        var device = Device(channels: ["Entrada"]);
        var camera = new RecordingCamera { Device = 1, Channel = 0, Mode = RecordingMode.Continuous, Hd = true };
        var now = new DateTime(2026, 12, 27, 12, 0, 0);
        // Local gravou das 12:50 às 13:00 e das 13:12 às 13:32; faltou 13:00–13:12.
        List<RecordingFile> files =
        [
            Local(device, 0, new DateTime(2026, 12, 26, 12, 50, 0), new DateTime(2026, 12, 26, 12, 55, 0)),
            Local(device, 0, new DateTime(2026, 12, 26, 12, 55, 0), new DateTime(2026, 12, 26, 13, 0, 0)),
            Local(device, 0, new DateTime(2026, 12, 26, 13, 12, 0), new DateTime(2026, 12, 26, 13, 17, 0)),
            Local(device, 0, new DateTime(2026, 12, 26, 13, 17, 0), new DateTime(2026, 12, 26, 13, 22, 0)),
            Local(device, 0, new DateTime(2026, 12, 26, 13, 22, 0), new DateTime(2026, 12, 26, 13, 27, 0)),
            Local(device, 0, new DateTime(2026, 12, 26, 13, 27, 0), new DateTime(2026, 12, 26, 13, 32, 0)),
        ];
        // O DVR está 5 s adiantado e gravou das 12:50 às 13:30 no relógio dele.
        List<Recording> records = [Dvr(0, new DateTime(2026, 12, 26, 12, 50, 5), new DateTime(2026, 12, 26, 13, 30, 5))];
        var pieces = RecordingGapFiller.Plan(Settings(), device, camera, files, records, TimeSpan.FromSeconds(5), now);
        Assert.Equal([
            (new DateTime(2026, 12, 26, 13, 0, 0), new DateTime(2026, 12, 26, 13, 5, 0)),
            (new DateTime(2026, 12, 26, 13, 5, 0), new DateTime(2026, 12, 26, 13, 10, 0)),
            (new DateTime(2026, 12, 26, 13, 10, 0), new DateTime(2026, 12, 26, 13, 12, 0)),
        ], pieces.Select(p => (p.From, p.To)));
        Assert.All(pieces, p => Assert.True(p.Hd));
        Assert.Equal(new DateTime(2026, 12, 26, 13, 0, 5), pieces[0].DvrFrom);
        Assert.Equal(new DateTime(2026, 12, 26, 13, 5, 5), pieces[0].DvrTo);
        Assert.Equal("DVR Local", pieces[0].DeviceName);
        Assert.Equal("Entrada", pieces[0].ChannelName);
        Assert.Equal(Path.Combine("/gravacoes", "DVR Local - Entrada (1-1)", "2026-12-26", "13-05-00.mp4"), pieces[1].PathIn("/gravacoes"));
    }

    [Fact]
    public void Planner_respects_the_schedule_instead_of_filling_the_whole_day()
    {
        var device = Device(channels: ["Entrada"]);
        var camera = new RecordingCamera { Device = 1, Channel = 0, Mode = RecordingMode.Schedule, Days = RecordingCamera.WorkDays, StartMinute = 8 * 60, EndMinute = 18 * 60, Hd = false };
        // 24/12/2026 é quinta-feira; o DVR gravou das 07:00 às 19:00, mas a agenda local só vale das 08:00 às 18:00.
        var now = new DateTime(2026, 12, 24, 20, 0, 0);
        List<Recording> records = [Dvr(0, new DateTime(2026, 12, 24, 7, 0, 0), new DateTime(2026, 12, 24, 19, 0, 0))];
        var pieces = RecordingGapFiller.Plan(Settings(), device, camera, [], records, TimeSpan.Zero, now);
        Assert.Equal(120, pieces.Count);
        Assert.Equal(new DateTime(2026, 12, 24, 17, 55, 0), pieces[^1].From);
        Assert.Equal(new DateTime(2026, 12, 24, 8, 0, 0), pieces[0].From);
        Assert.Equal(new DateTime(2026, 12, 24, 18, 0, 0), pieces[^1].To);
        Assert.All(pieces, p => Assert.False(p.Hd));
        // O trecho noturno não entra, mesmo o DVR tendo gravação.
        Assert.DoesNotContain(pieces, p => p.From.Hour < 8 || p.To > new DateTime(2026, 12, 24, 18, 0, 0));
    }

    [Fact]
    public void Planner_ignores_noise_small_gaps_off_cameras_and_dvr_days_outside_the_window()
    {
        var device = Device(channels: ["Entrada"]);
        var camera = new RecordingCamera { Device = 1, Channel = 0, Mode = RecordingMode.Continuous, Hd = true };
        var now = new DateTime(2026, 12, 27, 10, 0, 0);
        var start = new DateTime(2026, 12, 26, 10, 0, 0);
        List<Recording> shortRecord = [Dvr(0, start, start.AddSeconds(15))];
        // Falha de 15 s é ruído de reinício: não copia.
        List<RecordingFile> shortGap =
        [
            Local(device, 0, start.AddMinutes(-10), start),
            Local(device, 0, start.AddSeconds(15), start.AddMinutes(10)),
        ];
        Assert.Empty(RecordingGapFiller.Plan(Settings(), device, camera, shortGap, shortRecord, TimeSpan.Zero, now));
        // Falha de 45 s já vale.
        List<RecordingFile> realGap =
        [
            Local(device, 0, start.AddMinutes(-10), start),
            Local(device, 0, start.AddSeconds(45), start.AddMinutes(10)),
        ];
        List<Recording> records = [Dvr(0, start, start.AddSeconds(45))];
        var piece = Assert.Single(RecordingGapFiller.Plan(Settings(), device, camera, realGap, records, TimeSpan.Zero, now));
        Assert.Equal((start, start.AddSeconds(45)), (piece.From, piece.To));
        // Sem gravação no DVR ou câmera desligada, nada é planejado.
        Assert.Empty(RecordingGapFiller.Plan(Settings(), device, camera, realGap, [], TimeSpan.Zero, now));
        camera.Mode = RecordingMode.Off;
        Assert.Empty(RecordingGapFiller.Plan(Settings(), device, camera, [], records, TimeSpan.Zero, now));
        camera.Mode = RecordingMode.Continuous;
        // Retenção de 1 dia limita a janela mesmo pedindo 7 dias: o DVR de dois dias atrás não entra.
        var old = Dvr(0, new DateTime(2026, 12, 25, 8, 0, 0), new DateTime(2026, 12, 25, 9, 0, 0));
        Assert.Empty(RecordingGapFiller.Plan(Settings(backfillDays: 7, retentionDays: 1), device, camera, [], [old], TimeSpan.Zero, now));
        Assert.Equal(1, RecordingGapFiller.Days(Settings(backfillDays: 7, retentionDays: 1)));
        Assert.Equal(7, RecordingGapFiller.Days(Settings(backfillDays: 7, retentionDays: 0)));
    }

    [Fact]
    public void Planner_handles_fractional_file_ends_and_the_dvr_clock_difference()
    {
        var device = Device(channels: ["Entrada"]);
        var camera = new RecordingCamera { Device = 1, Channel = 0, Mode = RecordingMode.Continuous, Hd = true };
        var now = new DateTime(2026, 12, 27, 10, 0, 0);
        var baseTime = new DateTime(2026, 12, 26, 10, 0, 0);
        // A gravação local terminou 17,35 s depois do minuto; o DVR está 60 s adiantado.
        List<RecordingFile> files =
        [
            Local(device, 0, baseTime, baseTime.AddMinutes(5).AddSeconds(17.35)),
            Local(device, 0, baseTime.AddMinutes(20), baseTime.AddMinutes(25)),
        ];
        List<Recording> records = [Dvr(0, new DateTime(2026, 12, 26, 10, 6, 0), new DateTime(2026, 12, 26, 10, 21, 0))];
        var pieces = RecordingGapFiller.Plan(Settings(), device, camera, files, records, TimeSpan.FromSeconds(60), now);
        Assert.Equal(3, pieces.Count);
        Assert.Equal(new DateTime(2026, 12, 26, 10, 5, 18), pieces[0].From);
        Assert.Equal(new DateTime(2026, 12, 26, 10, 6, 18), pieces[0].DvrFrom);
        Assert.Equal(new DateTime(2026, 12, 26, 10, 20, 0), pieces[^1].To);
        Assert.Equal(new DateTime(2026, 12, 26, 10, 21, 0), pieces[^1].DvrTo);
    }

    [Fact]
    public void Backfill_days_round_trips_and_is_validated()
    {
        Assert.Equal(7, RecordingSettings.Parse("""{"backfill_days":7}""").BackfillDays);
        Assert.Equal(0, RecordingSettings.Parse("""{"backfill_days":-5}""").BackfillDays);
        Assert.Equal(365, RecordingSettings.Parse("""{"backfill_days":9999}""").BackfillDays);
        var settings = Settings(backfillDays: 3);
        var clone = RecordingSettings.Parse(settings.Serialize());
        Assert.Equal(3, clone.BackfillDays);
        Assert.Contains("backfill_days", settings.Serialize());
    }

    private static RecordingCamera Scheduled() => new()
    {
        Device = 1, Channel = 0, Mode = RecordingMode.Schedule, Days = RecordingCamera.WorkDays,
        StartMinute = 8 * 60, EndMinute = 18 * 60, Hd = true,
    };

    private static RecordingSettings ServiceSettings(string root, int backfillDays) => new()
    {
        Folder = root, RetentionDays = 15, SegmentMinutes = 5, MinFreeGb = 2, BackfillDays = backfillDays, Cameras = [Scheduled()],
    };

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), message);
    }

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "dvrnext-backfill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public async Task Service_completes_scheduled_gaps_and_refreshes_the_snapshot()
    {
        var root = TempRoot(); var device = Device(channels: ["Entrada"]);
        var now = new DateTime(2026, 12, 24, 20, 0, 0);
        List<GapPiece> copied = [];
        Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>> archive = (d, password, channel, from, to, subtype, ct) =>
        {
            Assert.Equal("test-only", password); Assert.Equal((ushort)0, channel); Assert.Equal((byte)0, subtype);
            Assert.Equal(new DateTime(2026, 12, 23, 20, 0, 0), from);
            return Task.FromResult(new DvrDay([Dvr(0, new DateTime(2026, 12, 24, 8, 0, 0), new DateTime(2026, 12, 24, 8, 10, 0))], TimeSpan.Zero));
        };
        Func<GapPiece, Device, string, string, CancellationToken, Task> download = (piece, d, password, destination, ct) =>
        {
            copied.Add(piece);
            File.WriteAllBytes(destination, new byte[100]);
            return Task.CompletedTask;
        };
        var policy = new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(25), SpaceCheckInterval = TimeSpan.FromMilliseconds(25), BackfillInterval = TimeSpan.FromHours(1), AlertAfter = TimeSpan.FromSeconds(30) };
        await using var service = new RecordingService(_ => "test-only", () => "ffmpeg", 554, policy, now: () => now, freeBytes: _ => 500L << 30,
            backfillArchive: archive, backfillDownloader: download);
        service.Apply(ServiceSettings(root, 1), [device]);
        // Às 20h de quinta a agenda não pede gravação agora, então nenhum FFmpeg de gravação é aberto;
        // mesmo assim a falha da manhã é preenchida com o que o DVR gravou.
        await UntilAsync(() => service.Snapshot.Backfill.Files == 2, "Deveria ter copiado os dois trechos do DVR.");
        Assert.Equal([new DateTime(2026, 12, 24, 8, 0, 0), new DateTime(2026, 12, 24, 8, 5, 0)], copied.Select(p => p.From));
        var folder = RecordingLibrary.CameraFolder(root, new RecordingFolderInfo(1, 0, "DVR Local", "Entrada"));
        var first = Path.Combine(folder, "2026-12-24", "08-00-00.mp4");
        var second = Path.Combine(folder, "2026-12-24", "08-05-00.mp4");
        Assert.True(File.Exists(first)); Assert.True(File.Exists(second));
        // A data de escrita é o fim do trecho: é assim que a linha do tempo sabe onde ele termina.
        Assert.Equal(new DateTime(2026, 12, 24, 8, 5, 0), File.GetLastWriteTime(first));
        Assert.Equal(new DateTime(2026, 12, 24, 8, 10, 0), File.GetLastWriteTime(second));
        Assert.Contains("2 trecho(s) copiados do DVR.", service.Snapshot.Backfill.Message);
        await UntilAsync(() => service.Snapshot.UsedBytes == 200, "A pasta deveria ser relida depois de copiar.");
    }

    [Fact]
    public async Task Service_does_not_query_the_dvr_when_local_recording_has_no_gaps()
    {
        var root = TempRoot(); var device = Device(channels: ["Entrada"]);
        var now = new DateTime(2026, 12, 24, 20, 0, 0);
        var folder = RecordingLibrary.Prepare(root, new RecordingFolderInfo(1, 0, "DVR Local", "Entrada"), now.Date);
        var day = Path.Combine(folder, "2026-12-24");
        for (var t = new DateTime(2026, 12, 24, 8, 0, 0); t < new DateTime(2026, 12, 24, 18, 0, 0); t = t.AddMinutes(5))
        {
            var path = Path.Combine(day, t.ToString("HH-mm-ss") + ".mp4");
            File.WriteAllBytes(path, new byte[10]);
            File.SetLastWriteTime(path, t.AddMinutes(5));
        }
        var reads = 0;
        Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>> archive = (d, password, channel, from, to, subtype, ct) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(new DvrDay([], TimeSpan.Zero));
        };
        var policy = new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(25), SpaceCheckInterval = TimeSpan.FromMilliseconds(25), BackfillInterval = TimeSpan.FromHours(1), AlertAfter = TimeSpan.FromSeconds(30) };
        await using var service = new RecordingService(_ => "test-only", () => "ffmpeg", 554, policy, now: () => now, freeBytes: _ => 500L << 30,
            backfillArchive: archive, backfillDownloader: (_, _, _, _, _) => Task.CompletedTask);
        service.Apply(ServiceSettings(root, 1), [device]);
        await UntilAsync(() => service.Snapshot.Backfill.Message == "Em dia.", "Sem falhas locais, a passada deveria terminar em dia.");
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Service_skips_backfill_when_disabled_or_without_free_space_and_retries_now()
    {
        var root = TempRoot(); var device = Device(channels: ["Entrada"]);
        var now = new DateTime(2026, 12, 24, 20, 0, 0);
        var reads = 0; long free = 1L << 30;
        Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>> archive = (d, password, channel, from, to, subtype, ct) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(new DvrDay([Dvr(0, new DateTime(2026, 12, 24, 8, 0, 0), new DateTime(2026, 12, 24, 8, 10, 0))], TimeSpan.Zero));
        };
        Func<GapPiece, Device, string, string, CancellationToken, Task> download = (piece, d, password, destination, ct) =>
        {
            File.WriteAllBytes(destination, new byte[100]);
            return Task.CompletedTask;
        };
        var policy = new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(25), SpaceCheckInterval = TimeSpan.FromMilliseconds(25), BackfillInterval = TimeSpan.FromHours(1), AlertAfter = TimeSpan.FromSeconds(30) };
        await using var service = new RecordingService(_ => "test-only", () => "ffmpeg", 554, policy, now: () => now, freeBytes: _ => Interlocked.Read(ref free),
            backfillArchive: archive, backfillDownloader: download);
        service.Apply(ServiceSettings(root, 0), [device]);
        await Task.Delay(200);
        Assert.Equal(0, reads);
        service.ApplySettings(ServiceSettings(root, 1));
        await UntilAsync(() => service.Snapshot.Backfill.Message.Contains("Sem espaço livre suficiente", StringComparison.Ordinal), "Com o disco abaixo do mínimo não deveria consultar o DVR.");
        Assert.Equal(0, reads);
        Interlocked.Exchange(ref free, 500L << 30);
        service.BackfillNow();
        await UntilAsync(() => service.Snapshot.Backfill.Files == 2, "Com espaço livre e o pedido manual, os trechos deveriam ser copiados.");
        Assert.True(reads > 0);
    }

    [Fact]
    public async Task Failed_copy_is_postponed_and_manual_retry_copies_it()
    {
        var root = TempRoot(); var device = Device(channels: ["Entrada"]);
        var now = new DateTime(2026, 12, 24, 20, 0, 0);
        var fail = true; var attempts = 0;
        Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>> archive = (d, password, channel, from, to, subtype, ct) =>
            Task.FromResult(new DvrDay([Dvr(0, new DateTime(2026, 12, 24, 8, 0, 0), new DateTime(2026, 12, 24, 8, 10, 0))], TimeSpan.Zero));
        Func<GapPiece, Device, string, string, CancellationToken, Task> download = (piece, d, password, destination, ct) =>
        {
            Interlocked.Increment(ref attempts);
            if (fail) throw new IOException("falha simulada");
            File.WriteAllBytes(destination, new byte[100]);
            return Task.CompletedTask;
        };
        var policy = new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(25), SpaceCheckInterval = TimeSpan.FromMilliseconds(25), BackfillInterval = TimeSpan.FromHours(1), AlertAfter = TimeSpan.FromSeconds(30) };
        await using var service = new RecordingService(_ => "test-only", () => "ffmpeg", 554, policy, now: () => now, freeBytes: _ => 500L << 30,
            backfillArchive: archive, backfillDownloader: download);
        service.Apply(ServiceSettings(root, 1), [device]);
        await UntilAsync(() => service.Snapshot.Backfill.Message.Contains("não puderam ser copiados", StringComparison.Ordinal), "A falha deveria aparecer no estado.");
        var folder = RecordingLibrary.CameraFolder(root, new RecordingFolderInfo(1, 0, "DVR Local", "Entrada"));
        var first = Path.Combine(folder, "2026-12-24", "08-00-00.mp4");
        Assert.False(File.Exists(first));
        Assert.Equal(1, attempts);
        fail = false;
        service.BackfillNow();
        await UntilAsync(() => service.Snapshot.Backfill.Files == 2, "O pedido manual deveria tentar de novo e copiar os dois trechos.");
        Assert.Equal(3, attempts);
        Assert.True(File.Exists(first));
    }

    [Fact]
    public async Task Copy_that_would_leave_the_disk_below_the_minimum_is_discarded()
    {
        var root = TempRoot(); var device = Device(channels: ["Entrada"]);
        var now = new DateTime(2026, 12, 24, 20, 0, 0); long free = 500L << 30;
        Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>> archive = (d, password, channel, from, to, subtype, ct) =>
            Task.FromResult(new DvrDay([Dvr(0, new DateTime(2026, 12, 24, 8, 0, 0), new DateTime(2026, 12, 24, 8, 5, 0))], TimeSpan.Zero));
        Func<GapPiece, Device, string, string, CancellationToken, Task> download = (piece, d, password, destination, ct) =>
        {
            File.WriteAllBytes(destination, new byte[100]);
            Interlocked.Exchange(ref free, 1500L << 20);
            return Task.CompletedTask;
        };
        var policy = new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(25), SpaceCheckInterval = TimeSpan.FromMilliseconds(25), BackfillInterval = TimeSpan.FromHours(1), AlertAfter = TimeSpan.FromSeconds(30) };
        await using var service = new RecordingService(_ => "test-only", () => "ffmpeg", 554, policy, now: () => now, freeBytes: _ => Interlocked.Read(ref free),
            backfillArchive: archive, backfillDownloader: download);
        service.Apply(ServiceSettings(root, 1), [device]);
        await UntilAsync(() => service.Snapshot.Backfill.Message.Contains("Sem espaço livre suficiente para continuar", StringComparison.Ordinal), "O trecho que deixaria o disco abaixo do mínimo deveria ser descartado.");
        var folder = RecordingLibrary.CameraFolder(root, new RecordingFolderInfo(1, 0, "DVR Local", "Entrada"));
        Assert.False(File.Exists(Path.Combine(folder, "2026-12-24", "08-00-00.mp4")));
        Assert.Equal(0, service.Snapshot.Backfill.Files);
    }
}
