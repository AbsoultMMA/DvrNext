using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace DvrNext.Core;

/// <summary>Limites e pontos de injeção do registro em arquivo. Os valores padrão são os da versão 0.34.</summary>
public sealed class LogOptions
{
    public int MaxFileBytes { get; init; } = 10 * 1024 * 1024;
    public int RetentionDays { get; init; } = 14;
    public long MaxTotalBytes { get; init; } = 200L * 1024 * 1024;
    public int QueueCapacity { get; init; } = 2048;
    public Func<DateTimeOffset>? Clock { get; init; }
    public TimeSpan WriteRetryDelay { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>Ponto único de limpeza de texto: credenciais nunca chegam ao arquivo de registro.</summary>
public static class LogSanitizer
{
    private static readonly Regex UrlCredentials = new(@"(?i)\b([a-z][a-z0-9+.\-]*://)([^\s/@]+)@", RegexOptions.Compiled);
    private static readonly Regex Assignment = new(@"(?i)(?<key>[""']?(?:password|passwd|pwd|senha|username|user|usuario|usuário|login)[""']?\s*[:=]\s*)(?<value>""[^""]*""|'[^']*'|[^\s;,}&\]]+)", RegexOptions.Compiled);
    private static readonly Regex AuthHeader = new(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=\-]+", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"(?<![\w.*-])[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+\b", RegexOptions.Compiled);
    private static readonly Regex Control = new(@"[\x00-\x1F\x7F]+", RegexOptions.Compiled);

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try
        {
            var clean = UrlCredentials.Replace(text, "$1***@");
            clean = Assignment.Replace(clean, match => match.Groups["key"].Value + "***");
            clean = AuthHeader.Replace(clean, "$1 ***");
            clean = Email.Replace(clean, "***@***");
            return Control.Replace(clean, " ");
        }
        catch { return "[texto não registrável]"; }
    }
}

/// <summary>Fila limitada e não bloqueante: TryEnqueue nunca espera pelo consumidor.</summary>
public sealed class BoundedLogQueue<T>
{
    private readonly Channel<T> _channel;
    private int _dropped;

    public BoundedLogQueue(int capacity)
    {
        Capacity = Math.Max(1, capacity);
        _channel = System.Threading.Channels.Channel.CreateBounded<T>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    public int Capacity { get; }
    public int DroppedCount => Volatile.Read(ref _dropped);
    public ChannelReader<T> Reader => _channel.Reader;

    public bool TryEnqueue(T item)
    {
        if (_channel.Writer.TryWrite(item)) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    public void Complete() => _channel.Writer.TryComplete();
}

/// <summary>Registro em arquivo diário com fila limitada, escrita assíncrona e falhas silenciosas para o app.</summary>
public sealed class FileLog : IAsyncDisposable
{
    private readonly record struct LogEntry(string Text, DateTimeOffset At);
    private readonly record struct LogFileInfo(string Path, DateOnly Date, int Segment, long Size);
    private static readonly Regex FileNamePattern = new(@"^dvrnext-(\d{4}-\d{2}-\d{2})(?:\.(\d+))?\.log$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly byte[] NewLine = [(byte)'\n'];

    private readonly BoundedLogQueue<LogEntry> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writer;
    private readonly LogOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly long _maxFileBytes;
    private readonly long _maxTotalBytes;
    private long _enqueued;
    private long _processed;
    private long _retryAfter;
    private long _failed;
    private int _disposed;

    public FileLog(string directory, LogOptions? options = null)
    {
        Directory = Path.GetFullPath(directory);
        _options = options ?? new LogOptions();
        _clock = _options.Clock ?? (() => DateTimeOffset.Now);
        _maxTotalBytes = Math.Max(128, _options.MaxTotalBytes);
        _maxFileBytes = Math.Max(128, Math.Min(_options.MaxFileBytes, _maxTotalBytes));
        _queue = new BoundedLogQueue<LogEntry>(_options.QueueCapacity);
        _writer = Task.Run(WriteLoopAsync);
    }

    public string Directory { get; }
    public int DroppedCount => _queue.DroppedCount + (int)Math.Min(int.MaxValue, Volatile.Read(ref _failed));

    public void Info(string message) => Enqueue("INFO", message, null);
    public void Warn(string message, Exception? exception = null) => Enqueue("WARN", message, exception);
    public void Error(string message, Exception? exception = null) => Enqueue("ERROR", message, exception);

    private void Enqueue(string level, string message, Exception? exception)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var now = _clock();
            var text = message ?? "";
            if (exception is not null) text += " | " + exception;
            text = LogSanitizer.Sanitize(text);
            var entry = new LogEntry($"{now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} [{level}] {text}", now);
            if (_queue.TryEnqueue(entry)) Interlocked.Increment(ref _enqueued);
        }
        catch { }
    }

    /// <summary>Espera as entradas já aceitas terminarem de passar pelo escritor. Retorna false no prazo.</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        var target = Volatile.Read(ref _enqueued);
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        while (Volatile.Read(ref _processed) < target)
        {
            if (Stopwatch.GetTimestamp() >= deadline) return false;
            await Task.Delay(5).ConfigureAwait(false);
        }
        return true;
    }

    public bool Flush(TimeSpan timeout)
    {
        var target = Volatile.Read(ref _enqueued);
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        while (Volatile.Read(ref _processed) < target)
        {
            if (Stopwatch.GetTimestamp() >= deadline) return false;
            Thread.Sleep(2);
        }
        return true;
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var entry))
                {
                    var written = false;
                    try { written = await WriteEntryAsync(entry).ConfigureAwait(false); }
                    catch { }
                    finally
                    {
                        // Uma escrita que falha ou é pulada pelo intervalo de espera conta como descartada, não como gravada.
                        if (!written) Interlocked.Increment(ref _failed);
                        Interlocked.Increment(ref _processed);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<bool> WriteEntryAsync(LogEntry entry)
    {
        if (Stopwatch.GetTimestamp() < Volatile.Read(ref _retryAfter)) return false;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var payload = Encoding.UTF8.GetBytes(entry.Text + "\n");
            if (payload.Length > _maxFileBytes)
            {
                var truncated = TruncateUtf8(entry.Text, (int)_maxFileBytes - 1);
                payload = [.. Encoding.UTF8.GetBytes(truncated), .. NewLine];
            }
            var files = ReadFiles();
            var retentionCutoff = DateOnly.FromDateTime(entry.At.DateTime).AddDays(-(_options.RetentionDays <= 0 ? 0 : _options.RetentionDays - 1));
            foreach (var old in files.Where(f => f.Date < retentionCutoff).ToList())
            {
                TryDelete(old.Path);
                files.Remove(old);
            }
            var today = DateOnly.FromDateTime(entry.At.DateTime);
            var todays = files.Where(f => f.Date == today).OrderBy(f => f.Segment).ToList();
            LogFileInfo? candidate = todays.Count > 0 ? todays[^1] : null;
            var segment = 0;
            long targetSize = 0;
            if (candidate is { } existing)
            {
                if (existing.Size + payload.Length <= _maxFileBytes) { segment = existing.Segment; targetSize = existing.Size; }
                else segment = existing.Segment + 1;
            }
            var targetPath = PathFor(today, segment);
            var targetInList = files.FirstOrDefault(f => f.Path == targetPath);
            if (targetInList.Path is not null) targetSize = targetInList.Size;
            var total = files.Where(f => f.Path != targetPath).Sum(f => f.Size) + targetSize + payload.Length;
            foreach (var old in files.Where(f => f.Path != targetPath).OrderBy(f => f.Date).ThenBy(f => f.Segment).ToList())
            {
                if (total <= _maxTotalBytes) break;
                if (TryDelete(old.Path)) total -= old.Size;
            }
            await using var stream = new FileStream(targetPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1024, FileOptions.Asynchronous);
            await stream.WriteAsync(payload, _cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            Interlocked.Exchange(ref _retryAfter, 0);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch
        {
            var retryDelay = _options.WriteRetryDelay > TimeSpan.Zero ? _options.WriteRetryDelay : TimeSpan.FromSeconds(1);
            Interlocked.Exchange(ref _retryAfter, Stopwatch.GetTimestamp() + (long)(retryDelay.TotalSeconds * Stopwatch.Frequency));
            return false;
        }
    }

    private List<LogFileInfo> ReadFiles()
    {
        var result = new List<LogFileInfo>();
        try
        {
            foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "dvrnext-*.log"))
            {
                var match = FileNamePattern.Match(Path.GetFileName(path));
                if (!match.Success || !DateOnly.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
                var segment = match.Groups[2].Success && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                try { result.Add(new LogFileInfo(path, date, segment, new FileInfo(path).Length)); } catch { }
            }
        }
        catch { }
        return result;
    }

    private string PathFor(DateOnly date, int segment) => Path.Combine(Directory, segment == 0 ? $"dvrnext-{date:yyyy-MM-dd}.log" : $"dvrnext-{date:yyyy-MM-dd}.{segment}.log");

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return !File.Exists(path); }
        catch { return false; }
    }

    private static string TruncateUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        var used = 0; var chars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > maxBytes) break;
            used += rune.Utf8SequenceLength; chars += rune.Utf16SequenceLength;
        }
        return text[..chars];
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _queue.Complete();
            try { await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { _cts.Cancel(); }
        }
        catch { }
    }
}

/// <summary>Fachada estática usada pelo restante do app; sem Initialize, todas as chamadas são ignoradas.</summary>
public static class AppLog
{
    private static FileLog? _current;

    public static FileLog? Current => Volatile.Read(ref _current);

    public static string DirectoryForDatabase(string databasePath)
    {
        var full = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(full);
        return Path.Combine(directory ?? System.IO.Directory.GetCurrentDirectory(), "logs");
    }

    public static FileLog Initialize(string directory, LogOptions? options = null)
    {
        var next = new FileLog(directory, options);
        var old = Interlocked.Exchange(ref _current, next);
        if (old is not null) _ = old.DisposeAsync().AsTask();
        return next;
    }

    public static void Attach(FileLog? log) => Volatile.Write(ref _current, log);
    public static void Info(string message) { try { Current?.Info(message); } catch { } }
    public static void Warn(string message, Exception? exception = null) { try { Current?.Warn(message, exception); } catch { } }
    public static void Error(string message, Exception? exception = null) { try { Current?.Error(message, exception); } catch { } }

    /// <summary>Em erro fatal, grava e espera o escoamento da fila antes de deixar o processo terminar.</summary>
    public static void Fatal(string message, Exception? exception = null)
    {
        var log = Current;
        if (log is null) return;
        try { log.Error(message, exception); log.Flush(TimeSpan.FromSeconds(2)); } catch { }
    }

    public static void Shutdown(TimeSpan? timeout = null)
    {
        var log = Interlocked.Exchange(ref _current, null);
        if (log is null) return;
        try { log.DisposeAsync().AsTask().Wait(timeout ?? TimeSpan.FromSeconds(3)); } catch { }
    }
}
