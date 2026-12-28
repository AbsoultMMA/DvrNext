using System.Globalization;
using System.Net;
using DvrNext.Core;

namespace DvrNext.Media.Recording;

/// <summary>Resultado desde que o programa abriu.</summary>
public sealed record BackfillStatus(int Files, long Bytes, string Message)
{
    public static BackfillStatus Empty { get; } = new(0, 0, "");
    public bool Busy { get; init; }
}

/// <summary>
/// Completa a gravação local com os trechos que existem no DVR, um por vez e sem pressa. Só copia o que a câmera
/// deveria estar gravando neste computador, respeitando agenda, retenção, limite de tamanho e espaço livre mínimo.
/// </summary>
internal sealed class RecordingBackfiller : IAsyncDisposable
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long Headroom = 256L << 20;
    private static readonly TimeSpan RetryAfter = RecordingGapFiller.RetryAfter;
    private static readonly TimeSpan FailureRetry = TimeSpan.FromHours(1);
    private static readonly TimeSpan AuthRetry = TimeSpan.FromHours(24);

    private readonly Func<long, string?> _password;
    private readonly Func<string> _ffmpegPath;
    private readonly Func<string, long?> _freeBytes;
    private readonly int _rtspPort;
    private readonly Func<DateTime> _now;
    private readonly TimeSpan _idle;
    private readonly Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>> _readArchive;
    private readonly Func<GapPiece, Device, string, string, CancellationToken, Task> _download;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _postponed = [];
    private readonly Dictionary<long, DateTime> _refused = [];
    private RecordingSettings _settings = new();
    private List<Device> _devices = [];
    private Task? _loop;
    private bool _retryNow;
    private volatile bool _hold;
    private BackfillStatus _status = BackfillStatus.Empty;

    public event Action? Changed;
    public event Action? Completed;
    public BackfillStatus Status => Volatile.Read(ref _status);

    internal RecordingBackfiller(
        Func<long, string?> password, Func<string> ffmpegPath, Func<string, long?> freeBytes, int rtspPort, Func<DateTime> now, TimeSpan? idle = null,
        Func<Device, string, ushort, DateTime, DateTime, byte, CancellationToken, Task<DvrDay>>? readArchive = null,
        Func<GapPiece, Device, string, string, CancellationToken, Task>? download = null)
    {
        _password = password; _ffmpegPath = ffmpegPath; _freeBytes = freeBytes; _rtspPort = rtspPort; _now = now; _idle = idle ?? TimeSpan.FromMinutes(30);
        _readArchive = readArchive ?? DvrArchive.ReadAsync;
        _download = download ?? DownloadAsync;
    }

    /// <summary>Parada enquanto a data do computador ou o disco de gravações não são confiáveis.</summary>
    public bool Hold
    {
        get => _hold;
        set
        {
            if (_hold == value) return;
            _hold = value;
            // Acorda também ao entrar em espera, para o estado deixar de dizer "Copiando" enquanto não pode rodar.
            Wake();
        }
    }

    public void Update(RecordingSettings settings, IReadOnlyList<Device> devices, long? resetDevice = null)
    {
        var started = false;
        lock (_gate)
        {
            _settings = settings.Clone(); _devices = [.. devices];
            if (resetDevice is { } id) { _refused.Remove(id); _retryNow = true; }
            if (_cts.IsCancellationRequested || (_settings.BackfillDays <= 0 && _loop is null)) return;
            if (_loop is null) { _loop = Task.Run(() => LoopAsync(_cts.Token)); started = true; }
        }
        // O laço novo já começa pela verificação; um Wake sobrando faria uma segunda passada imediata.
        if (!started) Wake();
    }

    /// <summary>Pedido da pessoa para procurar e copiar agora, sem esperar o intervalo.</summary>
    public void BackfillNow()
    {
        var started = false;
        lock (_gate)
        {
            _retryNow = true;
            if (_cts.IsCancellationRequested) return;
            if (_loop is null) { _loop = Task.Run(() => LoopAsync(_cts.Token)); started = true; }
        }
        if (!started) Wake();
    }

    private void Wake() { try { _wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { } }

    private RecordingSettings Settings { get { lock (_gate) return _settings; } }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await PassAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { AppLog.Error("Falha ao completar falhas da gravação.", ex); Report("Não foi possível completar as falhas da gravação.", false); }
            try { await _wake.WaitAsync(_idle, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task PassAsync(CancellationToken ct)
    {
        var settings = Settings; var root = settings.EffectiveFolder();
        if (settings.BackfillDays <= 0) { Report("Desligado.", false); return; }
        if (_hold) { Report("Esperando a data do computador ou o disco de gravações.", false); return; }
        if (!Directory.Exists(root)) { Report("A pasta de gravação ainda não existe.", false); return; }
        var now = _now();
        var windowEnd = now - RecordingService.ProtectRecent(settings);
        var windowStart = now - TimeSpan.FromDays(RecordingGapFiller.Days(settings));
        if (windowEnd - windowStart < RecordingGapFiller.MinimumGap) { Report("Em dia.", false); return; }
        if (_freeBytes(root) is { } free && free < settings.MinFreeGb * Gb + Headroom) { Report("Sem espaço livre suficiente para completar falhas.", false); return; }
        List<RecordingFile> files;
        try { files = RecordingLibrary.Scan(root, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Report("Não foi possível ler a pasta das gravações.", false);
            AppLog.Warn("Completar falhas: não foi possível ler a pasta das gravações.", ex);
            return;
        }
        List<(Device Device, RecordingCamera Camera)> cameras;
        lock (_gate)
        {
            if (_retryNow) { _postponed.Clear(); _refused.Clear(); _retryNow = false; }
            cameras = [.. _settings.Cameras.Where(c => c.Mode != RecordingMode.Off)
                .Select(c => (Device: _devices.FirstOrDefault(d => d.Id == c.Device), Camera: c))
                .Where(x => x.Device is not null).Select(x => (x.Device!, x.Camera))];
        }
        if (cameras.Count == 0) { Report("Nenhuma câmera configurada para gravar.", false); return; }
        var filesUsed = files.Sum(f => f.Bytes);
        var added = 0; long addedBytes = 0; var failed = 0; var pending = 0; var unavailable = 0;
        Report("Procurando falhas nas gravações do DVR…", true);
        foreach (var (device, camera) in cameras)
        {
            ct.ThrowIfCancellationRequested();
            var current = Settings;
            if (current.BackfillDays <= 0 || current.EffectiveFolder() != root || _hold)
            {
                if (_hold) Report("Esperando a data do computador ou o disco de gravações.", false);
                else if (current.BackfillDays <= 0) Report("Desligado.", false);
                return;
            }
            var currentCamera = current.Cameras.FirstOrDefault(c => c.Device == camera.Device && c.Channel == camera.Channel);
            if (currentCamera is null || currentCamera.Mode == RecordingMode.Off) continue;
            // Se a pasta local já cobre tudo o que a agenda pede, nem abre conexão com o DVR.
            if (!RecordingGapFiller.HasMissing(current, device, currentCamera, files, now)) continue;
            if (_refused.TryGetValue(device.Id, out var until) && until > now) { unavailable++; continue; }
            var password = _password(device.Id);
            if (password is null) continue;
            DvrDay day;
            try { day = await _readArchive(device, password, currentCamera.Channel, windowStart, windowEnd, currentCamera.Hd ? (byte)0 : (byte)1, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var wait = ex is ProtocolException { Kind: ProtocolErrorKind.Authentication } ? AuthRetry : FailureRetry;
                lock (_gate) _refused[device.Id] = now + wait;
                unavailable++;
                AppLog.Warn($"Completar falhas: o DVR {device.Config.Name} não informou as gravações. {ex.Message}");
                continue;
            }
            var pieces = RecordingGapFiller.Plan(current, device, currentCamera, files, day.Records, day.ClockOffset, now);
            var stopCamera = false;
            foreach (var piece in pieces)
            {
                ct.ThrowIfCancellationRequested();
                current = Settings;
                if (current.BackfillDays <= 0 || current.EffectiveFolder() != root || _hold)
                {
                    if (_hold) Report("Esperando a data do computador ou o disco de gravações.", false);
                    else if (current.BackfillDays <= 0) Report("Desligado.", false);
                    return;
                }
                var stillWanted = current.Cameras.FirstOrDefault(c => c.Device == piece.Device && c.Channel == piece.Channel);
                if (stillWanted is null || stillWanted.Mode == RecordingMode.Off) { stopCamera = true; break; }
                var destination = piece.PathIn(root);
                if (File.Exists(destination)) continue;
                if (_postponed.TryGetValue(destination, out var retryAt) && retryAt > now) { pending++; continue; }
                if (current.MaxGb > 0 && filesUsed >= (long)current.MaxGb * Gb) { Report("Limite de tamanho das gravações atingido; não há espaço no limite para completar falhas.", false); return; }
                if (_freeBytes(root) is { } space && space < current.MinFreeGb * Gb + Headroom) { Report("Sem espaço livre suficiente para continuar completando falhas.", false); return; }
                Report($"Copiando do DVR: {piece.From:dd/MM HH:mm}…", true);
                try
                {
                    var folder = RecordingLibrary.Prepare(root, piece.Folder, piece.From);
                    Directory.CreateDirectory(Path.Combine(folder, piece.DayFolder));
                    await _download(piece, device, password, destination, ct).ConfigureAwait(false);
                    if (!File.Exists(destination)) throw new IOException("O arquivo copiado do DVR não foi encontrado.");
                    try { File.SetLastWriteTime(destination, piece.To); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    { throw new MediaException($"Não foi possível marcar o fim do trecho copiado: {ex.Message}"); }
                    var size = new FileInfo(destination).Length;
                    if (_freeBytes(root) is { } after && after < current.MinFreeGb * Gb)
                    {
                        TryDelete(destination);
                        Report("Sem espaço livre suficiente para continuar completando falhas.", false);
                        return;
                    }
                    if (current.MaxGb > 0 && filesUsed + size > (long)current.MaxGb * Gb)
                    {
                        TryDelete(destination);
                        Report("Limite de tamanho das gravações atingido; não há espaço no limite para completar falhas.", false);
                        return;
                    }
                    added++; addedBytes += size; filesUsed += size;
                    Report($"Completando falhas do DVR… {added} trecho(s) copiados.", true, 1, size);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { TryDelete(destination); throw; }
                catch (Exception ex)
                {
                    TryDelete(destination);
                    failed++;
                    _postponed[destination] = now + RetryAfter;
                    AppLog.Warn($"Completar falhas: {piece.From:dd/MM HH:mm} não foi copiado do DVR. {ex.Message}");
                    stopCamera = true;
                    break;
                }
            }
            if (stopCamera) continue;
        }
        var lines = new List<string>();
        if (added > 0) lines.Add($"{added} trecho(s) copiados do DVR.");
        if (failed > 0) lines.Add($"{failed} não puderam ser copiados; nova tentativa em até 24 horas.");
        if (pending > 0) lines.Add($"{pending} trecho(s) aguardando nova tentativa.");
        if (unavailable > 0) lines.Add($"{unavailable} câmera(s) sem consultar o DVR; nova tentativa em até 1 hora.");
        if (lines.Count == 0) lines.Add("Em dia.");
        Report(string.Join(" ", lines), false);
        if (added > 0 || failed > 0) Completed?.Invoke();
    }

    private void Report(string message, bool busy, int files = 0, long bytes = 0)
    {
        var old = _status;
        Volatile.Write(ref _status, new BackfillStatus(old.Files + files, old.Bytes + bytes, message) { Busy = busy });
        Changed?.Invoke();
    }

    private async Task DownloadAsync(GapPiece piece, Device device, string password, string destination, CancellationToken ct)
    {
        var ffmpeg = _ffmpegPath();
        var ip = await DeviceEndpoints.ResolveAsync(device.Config, ct).ConfigureAwait(false);
        await using var proxy = RtspSpeedProxy.Start(new IPEndPoint(ip, _rtspPort), 1, device.Config.Username, password);
        static Stamp At(DateTime value) => Stamp.Parse(value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        var url = RtspUrls.Export(proxy.LocalEndpoint, piece.Channel, At(piece.DvrFrom), At(piece.DvrTo), piece.Hd);
        var duration = (int)Math.Max(1, Math.Round((piece.DvrTo - piece.DvrFrom).TotalSeconds));
        // Sem normalizar a proporção: o arquivo copiado tem o mesmo cabeçalho de vídeo da gravação local,
        // então a linha do tempo e os cortes que misturam os dois funcionam.
        await Mp4Exporter.ExportAsync(ffmpeg, "", url, destination, duration, null, ct, rtspInput: true, normalizeAspect: false).ConfigureAwait(false);
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    public async ValueTask DisposeAsync()
    {
        Task? loop; lock (_gate) { _cts.Cancel(); loop = _loop; }
        if (loop is not null) await loop.ConfigureAwait(false);
    }
}
