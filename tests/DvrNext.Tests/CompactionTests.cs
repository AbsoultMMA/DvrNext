using System.Buffers.Binary;
using System.Text;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Recording;

namespace DvrNext.Tests;

public partial class AppFlowTests
{
    private static byte[] U32(params uint[] values) => [.. values.SelectMany(v => { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; })];
    private static byte[] Box(string type, params byte[][] parts) => [.. U32((uint)(8 + parts.Sum(p => p.Length))), .. Encoding.ASCII.GetBytes(type), .. parts.SelectMany(p => p)];
    private static readonly byte[] SampleInit = [.. Box("ftyp", new byte[8]), .. Box("moov", Box("trak", Box("mdia", Box("mdhd", U32(0, 0, 0, 1000, 0, 0)))))];

    /// <summary>Fragmento de 2 s com dez quadros; o primeiro tem 50 bytes e os outros, 20.</summary>
    private static byte[] Gop(int index, bool key = true)
    {
        var samples = Enumerable.Range(0, 10).SelectMany(i => U32(200, i == 0 ? 50u : 20u, i == 0 && key ? 0x02000000u : 0x01010000u)).ToArray();
        byte[] Moof(uint offset) => Box("moof", Box("mfhd", U32(0, (uint)index + 1)), Box("traf", Box("tfhd", U32(0x20000, 1)), Box("tfdt", U32(0x01000000, 0, (uint)index * 2000)), Box("trun", U32(0x701, 10, offset), samples)));
        return [.. Moof((uint)Moof(0).Length + 8), .. Box("mdat", [.. Enumerable.Range(0, 230).Select(i => (byte)(index * 7 + i))])];
    }

    private static string SampleFile(string path, int gops = 10) { File.WriteAllBytes(path, [.. SampleInit, .. Enumerable.Range(0, gops).SelectMany(i => Gop(i)), .. Box("mfra", new byte[16])]); return path; }
    private static string CompactionFolder() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dvrnext-misto-" + Guid.NewGuid().ToString("N"))).FullName;
    private static readonly int StillSize = Gop(0).Length - 9 * 12 - 180;

    [Fact]
    public void Mixed_file_keeps_movement_whole_and_one_picture_of_each_idle_fragment()
    {
        var folder = CompactionFolder(); var input = SampleFile(Path.Combine(folder, "a.mp4")); var output = Path.Combine(folder, "b.mp4");
        Assert.Equal(8, MixedFile.Reduce(input, output, [new KeepRange(5, 7)]));
        var result = File.ReadAllBytes(output);
        Assert.Equal(SampleInit.Length + 2 * Gop(0).Length + 8 * StillSize, result.Length);
        var movement = SampleInit.Length + 2 * StillSize;
        Assert.Equal([.. Gop(2), .. Gop(3)], result[movement..(movement + 2 * Gop(0).Length)]);
        // A foto do primeiro fragmento dura os 2 s inteiros.
        var trun = result.AsSpan().IndexOf("trun"u8);
        Assert.Equal([1u, 2000u, 50u], new[] { 8, 16, 20 }.Select(at => BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(trun + at))));
        Assert.True(MixedFile.Matches(input, output));

        result[^1] ^= 1; File.WriteAllBytes(output, result);
        Assert.False(MixedFile.Matches(input, output));
        Assert.Equal(0, MixedFile.Reduce(input, output, [new KeepRange(-5, double.MaxValue)]));
    }

    [Fact]
    public void Mixed_file_never_breaks_a_dependent_or_interrupted_fragment()
    {
        var folder = CompactionFolder(); var input = Path.Combine(folder, "a.mp4"); var output = Path.Combine(folder, "b.mp4");
        // O fragmento 2 continua o 1, então o 1 fica inteiro; o arquivo termina no meio do 4, então o 3 fica inteiro.
        File.WriteAllBytes(input, [.. SampleInit, .. Gop(0), .. Gop(1), .. Gop(2, key: false), .. Gop(3), .. Gop(4).AsSpan(0, 300)]);
        Assert.Equal(1, MixedFile.Reduce(input, output, []));
        Assert.Equal([.. Gop(1), .. Gop(2, key: false), .. Gop(3), .. Gop(4).AsSpan(0, 300)], File.ReadAllBytes(output)[(SampleInit.Length + StillSize)..]);
        Assert.True(MixedFile.Matches(input, output));
        File.WriteAllBytes(input, [.. SampleInit, .. Box("sidx", new byte[8]), .. Gop(0)]);
        Assert.Throws<MediaException>(() => MixedFile.Reduce(input, output, []));
    }

    [Fact]
    public void Mixed_file_reports_truncated_boxes_as_format_errors()
    {
        var folder = CompactionFolder(); var input = Path.Combine(folder, "a.mp4"); var output = Path.Combine(folder, "b.mp4");
        File.WriteAllBytes(input, [.. Box("ftyp", new byte[8]), .. Box("moov", Box("trak", Box("mdia", Box("mdhd", new byte[0]))))]);
        Assert.Throws<MediaException>(() => MixedFile.Reduce(input, output, []));
        File.WriteAllBytes(input, [.. SampleInit, .. Box("moof", Box("traf", Box("tfhd", U32(0x20000, 1)), Box("tfdt", new byte[0]), Box("trun", U32(0x701, 1, 0)))), .. Box("mdat", new byte[1])]);
        Assert.Throws<MediaException>(() => MixedFile.Reduce(input, output, []));
    }

    [Fact]
    public void Dvr_movement_is_trusted_only_with_proof_and_a_correct_clock()
    {
        static Recording R(string from, string to, string kind) => new(0, Stamp.Parse("2026-12-20 " + from), Stamp.Parse("2026-12-20 " + to), kind);
        var day = new DateTime(2026, 12, 20); var margin = TimeSpan.FromSeconds(10);
        List<Recording> records = [R("08:00:00", "08:10:00", "Timing"), R("08:10:01", "08:11:00", "Motion"), R("08:11:00", "09:00:00", "Timing")];
        var busy = Assert.Single(DvrMotion.Busy(new DvrDay(records, TimeSpan.Zero), day.AddHours(8), day.AddHours(9), margin)!);
        Assert.Equal((day.AddHours(8).AddSeconds(591), day.AddHours(8).AddSeconds(670)), busy);
        Assert.Empty(DvrMotion.Busy(new DvrDay(records, TimeSpan.Zero), day.AddHours(8.5), day.AddHours(9), margin)!);
        // Relógio 5 s adiantado: corrige e aumenta a folga.
        Assert.Equal(day.AddHours(8).AddSeconds(601 - 5 - 15), DvrMotion.Busy(new DvrDay(records, TimeSpan.FromSeconds(5)), day.AddHours(8), day.AddHours(8.5), margin)![0].From);
        // Sem gravação no DVR, o trecho fica inteiro.
        Assert.Equal((day.AddHours(9), day.AddHours(10)), Assert.Single(DvrMotion.Busy(new DvrDay(records, TimeSpan.Zero), day.AddHours(8.5), day.AddHours(10), margin)!));
        Assert.Null(DvrMotion.Busy(new DvrDay(records, TimeSpan.FromMinutes(-3)), day.AddHours(8), day.AddHours(9), margin));
        Assert.Null(DvrMotion.Busy(new DvrDay([records[0]], TimeSpan.Zero), day.AddHours(8), day.AddHours(8.1), margin));
    }

    [Fact]
    public void Motion_detector_sees_small_and_slow_movement_but_not_the_clock_on_the_image()
    {
        static List<KeepRange> Run(Action<byte[], int> draw)
        {
            var detector = new MotionDetector();
            for (var i = 0; i < 300; i++)
            {
                var frame = new byte[MotionDetector.Width * MotionDetector.Height]; Array.Fill(frame, (byte)80);
                draw(frame, i); detector.Add(frame);
            }
            return detector.Ranges(0, 0);
        }
        static void Dot(byte[] frame, int x, int y, byte color = 160) { for (var dy = 0; dy < 4; dy++) for (var dx = 0; dx < 3; dx++) frame[(y + dy) * MotionDetector.Width + x + dx] = color; }
        static void Clock(byte[] frame, int i) => Dot(frame, 150, 2, (byte)(i / 5 % 2 == 0 ? 220 : 20));

        Assert.Equal(60, Assert.Single(Run(Clock)).From);
        // Uma pessoa distante andando devagar dos 20 s aos 30 s.
        var ranges = Run((f, i) => { Clock(f, i); if (i is >= 100 and < 150) Dot(f, 60 + (i - 100) / 2, 50); });
        Assert.Equal(2, ranges.Count);
        Assert.InRange(ranges[0].From, 19.8, 20.2); Assert.InRange(ranges[0].To, 30, 31.4);
        // Movimento o tempo todo no meio da imagem não é confundido com relógio.
        Assert.InRange(Assert.Single(Run((f, i) => Dot(f, 60, 50, (byte)(i / 5 % 2 == 0 ? 220 : 20)))).From, 0, 1.2);
    }

    private static string OldRecording(string root, DateTime start, long device)
    {
        var folder = RecordingLibrary.Prepare(root, new RecordingFolderInfo(device, 0, "Loja", "Entrada"), start);
        var path = SampleFile(Path.Combine(folder, start.ToString("yyyy-MM-dd"), start.ToString("HH-mm-ss") + ".mp4"));
        File.SetLastWriteTime(path, start.AddSeconds(20));
        return path;
    }

    private static RecordingService Compactor(string ffmpeg) => new(_ => "test-only", () => ffmpeg, 554, new RecordingPolicy { Tick = TimeSpan.FromMilliseconds(50), CompactInterval = TimeSpan.FromMilliseconds(100), AnalysisPriority = System.Diagnostics.ProcessPriorityClass.Normal }, freeBytes: _ => 500L << 30);
    private static Device LocalDvr(int port) => new(1, new DeviceDraft { Name = "Loja", Address = "127.0.0.1", Port = (ushort)port, Username = "admin", Channels = [new Channel(0, "Entrada")] });

    [Fact]
    public async Task Compaction_uses_the_dvr_movement_and_leaves_protected_and_recent_files_alone()
    {
        await using var dvr = new FakeLegacyDvr { Clock = () => DateTime.Now };
        var root = CompactionFolder(); var day = DateTime.Today.AddDays(-5).AddHours(8);
        var old = OldRecording(root, day, 1); var kept = OldRecording(root, day.AddMinutes(1), 1); var recent = OldRecording(root, DateTime.Today.AddDays(-1).AddHours(8), 1);
        RecordingLibrary.SetProtected(RecordingLibrary.Scan(root).Single(f => f.Path == kept), true);
        static Stamp At(DateTime t) => Stamp.Parse(t.ToString("yyyy-MM-dd HH:mm:ss"));
        dvr.Recordings = [new Recording(0, At(day.AddHours(-1)), At(day.AddHours(2)), "Timing"), new Recording(0, At(day.AddHours(2)), At(day.AddHours(3)), "Motion")];
        var whole = new FileInfo(old).Length;
        await using (var service = Compactor("nao-deve-ser-usado"))
        {
            service.Apply(new RecordingSettings { Folder = root, RetentionDays = 0, MinFreeGb = 2, CompactAfterDays = 3 }, [LocalDvr(dvr.Port)]);
            await WaitUntilAsync(() => service.Snapshot.Compaction is { Files: 1, Message: "Em dia." });
            Assert.True(service.Snapshot.Compaction.SavedBytes > 0);
        }
        Assert.Equal(SampleInit.Length + 10 * StillSize, new FileInfo(old).Length);
        Assert.All([kept, recent], path => Assert.Equal(whole, new FileInfo(path).Length));
        var file = RecordingLibrary.Scan(root).Single(f => f.Path == old);
        Assert.True(file.Compacted); Assert.Equal(day.AddSeconds(20), file.Written);
        Assert.Equal(1, dvr.LoginAttempts);
        RecordingLibrary.Delete([file]);
        Assert.False(File.Exists(Path.ChangeExtension(old, ".misto")));
    }

    [Fact]
    public async Task Compaction_without_dvr_information_analyses_the_file_or_leaves_it_whole()
    {
        await using var dvr = new FakeLegacyDvr { RejectLogin = true };
        var ffmpeg = CopyFakeFfmpeg("live"); var root = CompactionFolder(); var day = DateTime.Today.AddDays(-5).AddHours(8);
        var first = OldRecording(root, day, 1); var second = OldRecording(root, day.AddMinutes(1), 1);
        // Uma gravação de hoje mostra que a data do computador está certa.
        OldRecording(root, DateTime.Now.AddMinutes(-30), 1);
        var whole = File.ReadAllBytes(first);
        await using var service = Compactor(ffmpeg);
        var settings = new RecordingSettings { Folder = root, RetentionDays = 0, MinFreeGb = 2, CompactAfterDays = 3, CompactAnalyze = false };
        service.Apply(settings, [LocalDvr(dvr.Port)]);
        await WaitUntilAsync(() => service.Snapshot.Compaction.Message.StartsWith("2 gravação", StringComparison.Ordinal));
        Assert.Equal(whole, File.ReadAllBytes(first)); Assert.Equal(whole, File.ReadAllBytes(second));
        // Senha recusada: uma tentativa só, mesmo com dois arquivos e várias passagens.
        await Task.Delay(400);
        Assert.Equal(1, dvr.LoginAttempts);

        // Ligar a análise deve valer já, sem esperar a nova tentativa de 24 horas. O FFmpeg falso mostra movimento só no começo.
        // Aqui a análise roda em prioridade normal: na baixa, que é a do programa, outros trabalhos deste PC a deixariam parada por minutos.
        Assert.Equal(System.Diagnostics.ProcessPriorityClass.BelowNormal, RecordingPolicy.Default.AnalysisPriority);
        settings.CompactAnalyze = true; service.ApplySettings(settings);
        await WaitUntilAsync(() => service.Snapshot.Compaction is { Files: 2, Message: "Em dia." }, 40000);
        Assert.InRange(new FileInfo(first).Length, SampleInit.Length + 10 * StillSize + 1, whole.Length - 1);
        Assert.Equal(1, dvr.LoginAttempts);
    }
}
