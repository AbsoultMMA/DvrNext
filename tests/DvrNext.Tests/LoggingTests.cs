using System.Diagnostics;
using System.Text;
using DvrNext.Core;

namespace DvrNext.Tests;

public class LoggingTests
{
    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dvrnext-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class ManualClock(DateTimeOffset initial)
    {
        public DateTimeOffset Now { get; set; } = initial;
        public DateTimeOffset Read() => Now;
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs && !condition()) await Task.Delay(10);
        Assert.True(condition(), "Condição não satisfeita no prazo.");
    }

    [Fact]
    public void Log_sanitizer_removes_url_credentials_users_and_passwords_in_one_place()
    {
        const string url = "rtsp://operador:SuperSenha%401@192.0.2.10:554/cam/realmonitor?channel=1&password=Outra123&user=fulano";
        var clean = LogSanitizer.Sanitize(url);
        Assert.DoesNotContain("operador", clean); Assert.DoesNotContain("SuperSenha", clean);
        Assert.DoesNotContain("Outra123", clean); Assert.DoesNotContain("fulano", clean);
        Assert.Contains("rtsp://***@192.0.2.10", clean);
        Assert.Contains("password=***", clean);
        var text = LogSanitizer.Sanitize("usuario: beltrano; senha: café-com-leite; username=joao; senha=xyz; password=abc123; Authorization: Basic dXNlcjpwYXNz\r\npróxima linha");
        foreach (var secret in new[] { "beltrano", "café-com-leite", "joao", "xyz", "abc123", "dXNlcjpwYXNz" }) Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain('\n', text); Assert.DoesNotContain('\r', text);
        Assert.Contains("usuario: ***", text); Assert.Contains("senha: ***", text);
        var json = LogSanitizer.Sanitize("{\"username\":\"gerente\",\"password\":\"Segredo!\"}");
        Assert.DoesNotContain("gerente", json); Assert.DoesNotContain("Segredo!", json);
        Assert.Equal("", LogSanitizer.Sanitize(null));
    }

    [Fact]
    public void Bounded_log_queue_rejects_excess_without_blocking_and_counts_drops()
    {
        var queue = new BoundedLogQueue<int>(2);
        Assert.True(queue.TryEnqueue(1)); Assert.True(queue.TryEnqueue(2));
        var watch = Stopwatch.StartNew();
        Assert.False(queue.TryEnqueue(3));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(1, queue.DroppedCount);
        Assert.Equal(1, queue.Reader.TryRead(out var first) ? first : -1);
        Assert.True(queue.TryEnqueue(4));
        queue.Complete();
        var rest = new List<int>();
        while (queue.Reader.TryRead(out var item)) rest.Add(item);
        Assert.Equal([2, 4], rest);
    }

    [Fact]
    public async Task File_log_writes_one_file_per_day_and_removes_files_older_than_retention()
    {
        var directory = Path.Combine(TempDirectory(), "logs");
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 24, 23, 59, 0, TimeSpan.FromHours(-4)));
        var options = new LogOptions { Clock = clock.Read };
        await using (var log = new FileLog(directory, options))
        {
            log.Info("marca-dia-24");
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
            clock.Now = new DateTimeOffset(2026, 12, 25, 0, 1, 0, TimeSpan.FromHours(-4));
            log.Info("marca-dia-25");
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
        }
        var day24 = Path.Combine(directory, "dvrnext-2026-12-24.log");
        var day25 = Path.Combine(directory, "dvrnext-2026-12-25.log");
        Assert.True(File.Exists(day24)); Assert.True(File.Exists(day25));
        Assert.Contains("marca-dia-24", File.ReadAllText(day24));
        Assert.Contains("marca-dia-25", File.ReadAllText(day25));
        Assert.DoesNotContain("marca-dia-25", File.ReadAllText(day24));

        // 14 dias de retenção: em 08/01/2027 os arquivos de 24 e 25/12/2026 já saíram.
        clock.Now = new DateTimeOffset(2027, 1, 8, 8, 0, 0, TimeSpan.FromHours(-4));
        await using (var log = new FileLog(directory, options))
        {
            log.Info("marca-dia-08");
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
        }
        Assert.False(File.Exists(day24)); Assert.False(File.Exists(day25));
        Assert.True(File.Exists(Path.Combine(directory, "dvrnext-2027-01-08.log")));
    }

    [Fact]
    public async Task File_log_rotates_at_max_file_size_and_keeps_total_size_within_limit()
    {
        var directory = Path.Combine(TempDirectory(), "logs");
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(-4));
        var options = new LogOptions { MaxFileBytes = 360, MaxTotalBytes = 1_000_000, RetentionDays = 14, Clock = () => now };
        await using (var log = new FileLog(directory, options))
        {
            for (var i = 0; i < 20; i++) log.Info($"marcador-{i:00}-" + new string('x', 90));
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
        }
        var files = Directory.GetFiles(directory, "dvrnext-*.log").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Assert.True(files.Length >= 3, "Deveria haver vários segmentos diários.");
        Assert.All(files, f => Assert.InRange(new FileInfo(f).Length, 1, 360));
        var all = string.Concat(files.Select(File.ReadAllText));
        for (var i = 0; i < 20; i++) Assert.Contains($"marcador-{i:00}-", all);

        var capped = Path.Combine(TempDirectory(), "logs");
        var capOptions = new LogOptions { MaxFileBytes = 360, MaxTotalBytes = 700, RetentionDays = 14, Clock = () => now };
        await using (var log = new FileLog(capped, capOptions))
        {
            for (var i = 0; i < 40; i++) log.Info($"limite-{i:00}-" + new string('y', 90));
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
        }
        var cappedFiles = Directory.GetFiles(capped, "dvrnext-*.log");
        Assert.NotEmpty(cappedFiles);
        Assert.True(cappedFiles.Sum(f => new FileInfo(f).Length) <= 700, "O total de registros deve respeitar o limite.");
        Assert.All(cappedFiles, f => Assert.InRange(new FileInfo(f).Length, 1, 360));
        Assert.Contains("limite-39-", string.Concat(cappedFiles.Select(File.ReadAllText)));
    }

    [Fact]
    public async Task File_log_sanitizes_every_entry_and_survives_an_unwritable_destination()
    {
        var directory = Path.Combine(TempDirectory(), "logs");
        await using (var log = new FileLog(directory, new LogOptions()))
        {
            log.Error("Falha ao abrir rtsp://operador:segredo-rtsp@192.0.2.10/cam?password=segredo-url&user=adminx",
                new InvalidOperationException("username=gerente senha=segredo-excecao"));
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
        }
        var file = Assert.Single(Directory.GetFiles(directory, "dvrnext-*.log"));
        var text = File.ReadAllText(file);
        foreach (var secret in new[] { "operador", "segredo-rtsp", "segredo-url", "adminx", "gerente", "segredo-excecao" })
            Assert.DoesNotContain(secret, text);
        Assert.Contains("rtsp://***@192.0.2.10", text);
        Assert.Contains("[ERROR]", text);
        Assert.Contains("InvalidOperationException", text);

        var blocker = Path.Combine(TempDirectory(), "nao-e-pasta");
        File.WriteAllText(blocker, "bloqueia a pasta de logs");
        var broken = new FileLog(blocker, new LogOptions { QueueCapacity = 32, WriteRetryDelay = TimeSpan.FromMilliseconds(5) });
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 3000; i++) broken.Info("tentativa " + i);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), "O registro não pode bloquear a aplicação.");
        Assert.True(await broken.FlushAsync(TimeSpan.FromSeconds(4)));
        Assert.True(broken.DroppedCount > 0, "A fila limitada deveria rejeitar o excesso.");
        await broken.DisposeAsync();
        Assert.Equal("bloqueia a pasta de logs", File.ReadAllText(blocker));
    }

    [Fact]
    public async Task Static_facade_writes_to_the_attached_file_and_shutdown_detaches_it()
    {
        var db = Path.Combine(TempDirectory(), "dvrnext.db");
        var directory = AppLog.DirectoryForDatabase(db);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(db)!, "logs"), directory);
        var previous = AppLog.Current;
        try
        {
            var log = AppLog.Initialize(directory, new LogOptions());
            AppLog.Info("fachada-marca");
            Assert.True(await log.FlushAsync(TimeSpan.FromSeconds(3)));
            AppLog.Shutdown(TimeSpan.FromSeconds(3));
            Assert.Null(AppLog.Current);
            AppLog.Info("depois-de-fechar");
            var file = Assert.Single(Directory.GetFiles(directory, "dvrnext-*.log"));
            var text = File.ReadAllText(file);
            Assert.Contains("fachada-marca", text);
            Assert.DoesNotContain("depois-de-fechar", text);
        }
        finally { AppLog.Attach(previous); }
    }
}
