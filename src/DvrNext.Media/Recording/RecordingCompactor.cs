using System.Diagnostics;
using DvrNext.Core;

namespace DvrNext.Media.Recording;

/// <summary>Resultado desde que o programa abriu.</summary>
public sealed record CompactionStatus(int Files, long SavedBytes, string Message)
{
    public static CompactionStatus Empty { get; } = new(0, 0, "");
}

/// <summary>
/// Passa as gravações antigas para o método misto, uma por vez e sem pressa. Prefere o movimento que o DVR marcou; se ele
/// não informar, analisa o próprio arquivo. Sem nenhuma das duas, a gravação fica inteira. O original só é trocado depois
/// que a versão nova foi conferida.
/// </summary>
public sealed class RecordingCompactor : IAsyncDisposable
{
    /// <summary>Folga antes e depois do movimento.</summary>
    private const double Before = 5, After = 10;
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(After);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(24);

    private readonly Func<long, string?> _password;
    private readonly Func<string> _ffmpegPath;
    private readonly Func<DateTime> _now;
    private readonly TimeSpan _idle;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _postponed = [];
    private readonly Dictionary<long, DateTime> _refused = [];
    private readonly Dictionary<(long, ushort, DateOnly), DvrDay?> _days = [];
    private RecordingSettings _settings = new();
    private List<Device> _devices = [];
    private readonly ProcessPriorityClass _priority;
    private Task? _loop;
    private bool _retryNow;
    private volatile bool _hold;
    private CompactionStatus _status = CompactionStatus.Empty;

    public RecordingCompactor(Func<long, string?> password, Func<string> ffmpegPath, Func<DateTime> now, TimeSpan? idle = null, ProcessPriorityClass priority = ProcessPriorityClass.BelowNormal)
    {
        _password = password; _ffmpegPath = ffmpegPath; _now = now; _idle = idle ?? TimeSpan.FromMinutes(10); _priority = priority;
    }

    public CompactionStatus Status => Volatile.Read(ref _status);

    /// <summary>Parada enquanto a data do computador não é confiável: a idade dos arquivos sairia errada, e reduzir não tem volta.</summary>
    public bool Hold
    {
        get => _hold;
        set
        {
            if (_hold == value) return;
            _hold = value;
            if (!value) Wake();
        }
    }

    public void Update(RecordingSettings settings, IReadOnlyList<Device> devices, long? resetDevice = null)
    {
        lock (_gate)
        {
            if (settings.CompactAnalyze && !_settings.CompactAnalyze) _retryNow = true;
            _settings = settings.Clone(); _devices = [.. devices];
            if (resetDevice is { } id) { _refused.Remove(id); _retryNow = true; }
            if (_cts.IsCancellationRequested || (_settings.CompactAfterDays == 0 && _loop is null)) return;
            _loop ??= Task.Run(() => LoopAsync(_cts.Token));
        }
        Wake();
    }

    private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } }

    private RecordingSettings Settings { get { lock (_gate) return _settings; } }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await PassAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { AppLog.Error("Falha ao compactar gravações.", ex); }
            try { await _wake.WaitAsync(_idle, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private static bool Wants(RecordingFile file, RecordingSettings settings, DateTime now) =>
        settings.CompactAfterDays > 0 && !file.Protected && !file.Compacted && file.Start < now.AddDays(-settings.CompactAfterDays);

    /// <summary>Quantas gravações a configuração já alcançaria, para a tela pedir confirmação.</summary>
    public static int Count(IEnumerable<RecordingFile> files, RecordingSettings settings, DateTime now) => files.Count(f => Wants(f, settings, now));

    private async Task PassAsync(CancellationToken ct)
    {
        var settings = Settings; var root = settings.EffectiveFolder();
        if (settings.CompactAfterDays == 0) { Report("Desligada."); return; }
        if (_hold) { Report("Esperando a data do computador ser conferida."); return; }
        if (!Directory.Exists(root)) return;
        _days.Clear();
        lock (_gate) if (_retryNow) { _postponed.Clear(); _retryNow = false; }
        var now = _now(); var missing = 0;
        // Das mais novas para as mais velhas: as velhas serão apagadas antes, e renderiam menos.
        foreach (var file in RecordingLibrary.Scan(root, ct).Where(f => Wants(f, settings, now)).OrderByDescending(f => f.Start))
        {
            ct.ThrowIfCancellationRequested();
            var current = Settings;
            if (_hold || current.EffectiveFolder() != root || !Wants(file, current, _now())) return;
            if (_postponed.TryGetValue(file.Path, out var until) && until > now) { missing++; continue; }
            var watch = Stopwatch.StartNew();
            try
            {
                if (!await CompactAsync(file, root, current, ct).ConfigureAwait(false)) { missing++; _postponed[file.Path] = now + RetryAfter; }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                missing++; _postponed[file.Path] = now + RetryAfter;
                AppLog.Warn($"Compactação: {Path.GetFileName(file.Path)} ficou como estava. {ex.Message}");
            }
            // Descansa o mesmo tempo que trabalhou, para sobrar computador para gravar e assistir.
            await Task.Delay(watch.Elapsed + TimeSpan.FromMilliseconds(20), ct).ConfigureAwait(false);
        }
        foreach (var path in _postponed.Where(p => p.Value <= now).Select(p => p.Key).ToList()) _postponed.Remove(path);
        Report(missing == 0 ? "Em dia." : $"{missing} gravação(ões) ficaram inteiras, sem informação de movimento. Nova tentativa em até 24 horas.");
    }

    private void Report(string message, int files = 0, long saved = 0)
    {
        var old = _status;
        Volatile.Write(ref _status, new CompactionStatus(old.Files + files, old.SavedBytes + saved, message));
    }

    private async Task<bool> CompactAsync(RecordingFile file, string root, RecordingSettings settings, CancellationToken ct)
    {
        var keep = await FromDvrAsync(file, settings, ct).ConfigureAwait(false);
        if (keep is null && settings.CompactAnalyze) keep = await MotionDetector.AnalyzeAsync(_ffmpegPath(), file.Path, Before, After, _priority, ct).ConfigureAwait(false);
        if (keep is null) return false;

        var folder = Directory.CreateDirectory(Path.Combine(root, ".misto")).FullName;
        var temporary = Path.Combine(folder, "atual.tmp");
        try
        {
            if (RecordingLibrary.FreeBytes(root) is { } free && free < file.Bytes + (256L << 20)) throw new IOException("Falta espaço para a cópia temporária.");
            var written = File.GetLastWriteTimeUtc(file.Path);
            var before = new FileInfo(file.Path).Length;
            var reduced = MixedFile.Reduce(file.Path, temporary, keep, ct);
            var after = new FileInfo(temporary).Length;
            if (reduced > 0 && after < before)
            {
                if (!MixedFile.Matches(file.Path, temporary, ct)) throw new MediaException("A versão reduzida não passou na conferência.");
                // A hora da última escrita marca o fim da gravação na linha do tempo.
                File.SetLastWriteTimeUtc(temporary, written);
                if (!RecordingLibrary.ReplaceWithCompacted(file, temporary)) return true;
                Report("Trabalhando.", 1, before - after);
            }
            // Movimento o tempo todo também é um resultado: não precisa olhar de novo.
            else RecordingLibrary.MarkCompacted(file);
            return true;
        }
        finally { ClipExporter.TryDelete(temporary); }
    }

    private async Task<List<KeepRange>?> FromDvrAsync(RecordingFile file, RecordingSettings settings, CancellationToken ct)
    {
        Device? device; lock (_gate) device = _devices.FirstOrDefault(d => d.Id == file.Device);
        if (device is null) return null;
        var end = file.Written > file.Start ? file.Written : file.Start.AddMinutes(settings.SegmentMinutes);
        // Arquivo que virou a noite precisa dos dois dias; é raro e a análise resolve.
        if (end.Date != file.Start.Date) return null;
        var key = (file.Device, file.Channel, DateOnly.FromDateTime(file.Start));
        if (!_days.TryGetValue(key, out var day))
        {
            day = await ReadDayAsync(device, file.Channel, file.Start.Date, ct).ConfigureAwait(false);
            _days[key] = day;
        }
        // O nome do arquivo tem precisão de segundos, e o vídeo pode começar um pouco depois dele.
        return day is null || DvrMotion.Busy(day, file.Start, end.AddSeconds(2), Margin) is not { } busy ? null
            : [.. busy.Select(b => new KeepRange((b.From - file.Start).TotalSeconds, (b.To - file.Start).TotalSeconds))];
    }

    private async Task<DvrDay?> ReadDayAsync(Device device, ushort channel, DateTime date, CancellationToken ct)
    {
        lock (_gate) if (_refused.TryGetValue(device.Id, out var until) && until > _now()) return null;
        if (_password(device.Id) is not { } password) return null;
        try { return await DvrMotion.ReadAsync(device, password, channel, date, date.AddDays(1).AddSeconds(-1), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ProtocolException or IOException or System.Net.Sockets.SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Senha recusada: insistir poderia bloquear o usuário no DVR. As outras falhas esperam menos.
            var wait = ex is ProtocolException { Kind: ProtocolErrorKind.Authentication } ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1);
            lock (_gate) _refused[device.Id] = _now() + wait;
            AppLog.Warn($"Compactação: o DVR {device.Config.Name} não informou os trechos com movimento. {ex.Message}");
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop; lock (_gate) { _cts.Cancel(); loop = _loop; }
        if (loop is not null) await loop.ConfigureAwait(false);
    }
}
