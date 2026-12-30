using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO;
using DvrNext.Core;

namespace DvrNext.Media.Recording;

/// <summary>Identificação da câmera, salva na pasta dela. Só pastas com este arquivo entram no índice e na limpeza.</summary>
public sealed record RecordingFolderInfo(long Device, ushort Channel, string DeviceName, string ChannelName);

public sealed record RecordingFile(string Path, long Device, ushort Channel, DateTime Start, long Bytes)
{
    /// <summary>A limpeza automática nunca apaga.</summary>
    public bool Protected { get; init; }
    /// <summary>Já passou pelo método misto: vídeo completo só onde houve movimento.</summary>
    public bool Compacted { get; init; }
    /// <summary>Última escrita, no horário local: na prática, o fim da gravação.</summary>
    public DateTime Written { get; init; }
}

/// <summary>
/// Arquivos em &lt;pasta&gt;/&lt;câmera&gt;/AAAA-MM-DD/HH-MM-SS.mp4. O disco é o próprio índice, então nada fica
/// inconsistente após uma queda. A limpeza nunca toca em arquivo fora desse formato ou sem a identificação da câmera.
/// </summary>
public static partial class RecordingLibrary
{
    public const string MarkerName = "dvrnext-camera.json";
    /// <summary>Formato do FFmpeg, relativo à pasta da câmera (assim nenhum caractere da pasta precisa de escape).</summary>
    public const string SegmentPattern = "%Y-%m-%d/%H-%M-%S.mp4";
    private const string DayFormat = "yyyy-MM-dd";
    /// <summary>Arquivo vazio ao lado do vídeo. Fica no disco, e não no banco, para a proteção valer mesmo se o cadastro se perder.</summary>
    private const string KeepExtension = ".keep";
    private const string MixedExtension = ".misto";
    private static readonly object FileGate = new();

    [GeneratedRegex(@"^\d{2}-\d{2}-\d{2}\.mp4$")]
    private static partial Regex FileNameFormat();

    public static string CameraFolder(string root, RecordingFolderInfo info)
    {
        var device = ExportName.Component(info.DeviceName, "DVR");
        var channel = ExportName.Component(info.ChannelName, $"Canal {info.Channel + 1}");
        return Path.Combine(root, $"{device} - {channel} ({info.Device}-{info.Channel + 1})");
    }

    /// <summary>Cria a pasta da câmera, a identificação e as pastas de hoje e de amanhã (o FFmpeg não cria pastas).</summary>
    public static string Prepare(string root, RecordingFolderInfo info, DateTime localNow)
    {
        var folder = CameraFolder(root, info);
        Directory.CreateDirectory(folder);
        var marker = Path.Combine(folder, MarkerName);
        if (!File.Exists(marker))
        {
            var temporary = marker + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(info));
            File.Move(temporary, marker, overwrite: true);
        }
        PrepareDays(folder, localNow);
        return folder;
    }

    public static void PrepareDays(string cameraFolder, DateTime localNow)
    {
        Directory.CreateDirectory(Path.Combine(cameraFolder, localNow.ToString(DayFormat, CultureInfo.InvariantCulture)));
        Directory.CreateDirectory(Path.Combine(cameraFolder, localNow.AddDays(1).ToString(DayFormat, CultureInfo.InvariantCulture)));
    }

    public static List<RecordingFile> Scan(string root, CancellationToken ct = default)
    {
        var result = new List<RecordingFile>();
        foreach (var (folder, info) in CameraFolders(root))
        {
            foreach (var (day, date) in DayFolders(folder))
            {
                ct.ThrowIfCancellationRequested();
                ReadDay(day, date, info, result);
            }
        }
        result.Sort((a, b) => a.Start.CompareTo(b.Start));
        return result;
    }

    /// <summary>
    /// Scan incremental: usa FileSystemWatcher para detectar só arquivos novos/alterados desde o último scan completo.
    /// Retorna (arquivos novos ou atualizados, se fez scan completo como fallback).
    /// </summary>
    public static (List<RecordingFile> Files, bool FullScan) ScanIncremental(string root, DateTime since, CancellationToken ct = default)
    {
        var result = new List<RecordingFile>();
        bool fullScan = false;
        try
        {
            foreach (var (folder, info) in CameraFolders(root))
            {
                foreach (var (dayFolder, date) in DayFolders(folder))
                {
                    ct.ThrowIfCancellationRequested();
                    // Só lê o dia se a pasta foi modificada depois de 'since'
                    if (dayFolder.Exists && dayFolder.LastWriteTimeUtc > since)
                    {
                        ReadDay(dayFolder, date, info, result);
                    }
                }
            }
            if (result.Count == 0)
            {
                // Fallback: scan completo se nada mudou mas pode ter perdido evento
                fullScan = true;
                result = Scan(root, ct);
            }
            else
            {
                result.Sort((a, b) => a.Start.CompareTo(b.Start));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Qualquer erro: fallback para scan completo
            fullScan = true;
            result = Scan(root, ct);
        }
        return (result, fullScan);
    }

    /// <summary>
    /// Configuração salva ou, sem nenhuma, a inicial. Uma pasta que já tem gravações indica programa reinstalado ou cadastro
    /// perdido: os limites iniciais apagariam vídeo antigo antes de alguém escolher, então só a falta de espaço apaga.
    /// </summary>
    public static RecordingSettings FirstSettings(string? saved, string? folder = null)
    {
        var settings = RecordingSettings.Parse(saved);
        if (!string.IsNullOrWhiteSpace(saved)) return settings;
        try
        {
            if (!CameraFolders(folder ?? settings.EffectiveFolder()).Any(c => DayFolders(c.Folder).Any(d => d.Folder.EnumerateFiles("*.mp4").Any()))) return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { AppLog.Warn("Não foi possível conferir se a pasta já tinha gravações.", ex); }
        settings.RetentionDays = 0; settings.MinFreeGb = RecordingSettings.MinimumFreeGbFloor;
        AppLog.Info("Gravação: a pasta já tinha gravações e não há limites salvos. Nenhuma será apagada por ser antiga.");
        return settings;
    }

    /// <summary>Gravações de uma câmera num dia, sem percorrer a biblioteca inteira.</summary>
    public static List<RecordingFile> ScanDay(string root, long device, ushort channel, DateOnly day)
    {
        var result = new List<RecordingFile>();
        foreach (var (folder, info) in CameraFolders(root, device, channel))
        {
            var directory = new DirectoryInfo(Path.Combine(folder.FullName, day.ToString(DayFormat, CultureInfo.InvariantCulture)));
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            ReadDay(directory, day.ToDateTime(TimeOnly.MinValue), info, result);
        }
        result.Sort((a, b) => a.Start.CompareTo(b.Start));
        return result;
    }

    /// <summary>Um arquivo pelo início exato, sem varrer o dia inteiro (usado ao servir cada trecho ao navegador).</summary>
    public static RecordingFile? Find(string root, long device, ushort channel, DateTime start)
    {
        try
        {
            var day = DateOnly.FromDateTime(start);
            var name = start.ToString("HH-mm-ss", CultureInfo.InvariantCulture) + ".mp4";
            foreach (var (folder, info) in CameraFolders(root, device, channel))
            {
                var dayDirectory = new DirectoryInfo(Path.Combine(folder.FullName, day.ToString(DayFormat, CultureInfo.InvariantCulture)));
                if (!dayDirectory.Exists || dayDirectory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var path = Path.Combine(dayDirectory.FullName, name);
                var file = new FileInfo(path);
                if (!file.Exists) continue;
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (OperatingSystem.IsWindows() && start > DateTime.Now.AddHours(-3)) file.Refresh();
                var written = file.LastWriteTime;
                return new RecordingFile(file.FullName, info.Device, info.Channel, start, file.Length)
                {
                    Protected = File.Exists(KeepPath(path)), Compacted = File.Exists(MixedPath(path)), Written = written,
                };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    /// <summary>Gravações que têm imagem entre os dois horários, inclusive a que começou na véspera e virou a noite.</summary>
    public static List<RecordingSpan> SpansBetween(string root, long device, ushort channel, DateTime from, DateTime to, TimeSpan segment)
    {
        var files = new List<RecordingFile>();
        // Um arquivo que começa exatamente em `to` ou depois não entra; se `to` é meia-noite, o dia seguinte inteiro é dispensável.
        var last = DateOnly.FromDateTime(to);
        if (to.TimeOfDay == TimeSpan.Zero) last = last.AddDays(-1);
        for (var day = DateOnly.FromDateTime(from).AddDays(-1); day <= last; day = day.AddDays(1)) files.AddRange(ScanDay(root, device, channel, day));
        return [.. Spans(files, segment).Where(s => s.End > from && s.File.Start < to)];
    }

    private static void ReadDay(DirectoryInfo day, DateTime date, RecordingFolderInfo info, List<RecordingFile> result)
    {
        var videos = new List<(FileInfo File, TimeSpan Time)>(); var kept = new HashSet<string>(StringComparer.Ordinal); var mixed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in day.EnumerateFiles())
        {
            if (file.Extension == KeepExtension) { kept.Add(Path.GetFileNameWithoutExtension(file.Name)); continue; }
            if (file.Extension == MixedExtension) { mixed.Add(Path.GetFileNameWithoutExtension(file.Name)); continue; }
            try
            {
                if (!FileNameFormat().IsMatch(file.Name) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (TimeSpan.TryParseExact(file.Name.AsSpan(0, 8), @"hh\-mm\-ss", CultureInfo.InvariantCulture, out var time)) videos.Add((file, time));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var (file, time) in videos)
        {
            try
            {
                // No Windows, a listagem da pasta traz tamanho e hora antigos de um arquivo ainda aberto.
                if (OperatingSystem.IsWindows() && date + time > DateTime.Now.AddHours(-3)) file.Refresh();
                // Length e LastWriteTime usam o mesmo stat; um arquivo que sumiu no meio da varredura é ignorado.
                var length = file.Length; var written = file.LastWriteTime;
                result.Add(new RecordingFile(file.FullName, info.Device, info.Channel, date + time, length) { Protected = kept.Contains(Path.GetFileNameWithoutExtension(file.Name)), Compacted = mixed.Contains(Path.GetFileNameWithoutExtension(file.Name)), Written = written });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string MixedPath(string video) => Path.ChangeExtension(video, MixedExtension);

    public static void MarkCompacted(RecordingFile file)
    {
        lock (FileGate) File.WriteAllBytes(MixedPath(file.Path), []);
    }

    /// <summary>Troca o vídeo pela versão reduzida, a menos que ele tenha sido protegido ou apagado enquanto ela era feita.</summary>
    public static bool ReplaceWithCompacted(RecordingFile file, string reduced)
    {
        lock (FileGate)
        {
            if (File.Exists(KeepPath(file.Path)) || !File.Exists(file.Path)) return false;
            File.Move(reduced, file.Path, overwrite: true);
            File.WriteAllBytes(MixedPath(file.Path), []);
            return true;
        }
    }

    private static string KeepPath(string video) => Path.ChangeExtension(video, KeepExtension);

    public static void SetProtected(RecordingFile file, bool on)
    {
        lock (FileGate)
        {
            if (!on) File.Delete(KeepPath(file.Path));
            else if (File.Exists(file.Path)) File.WriteAllBytes(KeepPath(file.Path), []);
        }
    }

    /// <summary>Dias em que a câmera tem alguma gravação, em ordem.</summary>
    public static List<DateOnly> Days(string root, long device, ushort channel)
    {
        var days = new SortedSet<DateOnly>();
        foreach (var (folder, _) in CameraFolders(root, device, channel))
            foreach (var (day, date) in DayFolders(folder))
                if (day.EnumerateFiles("*.mp4").Any(f => FileNameFormat().IsMatch(f.Name))) days.Add(DateOnly.FromDateTime(date));
        return [.. days];
    }

    /// <summary>
    /// Calcula onde cada arquivo termina. Usa a hora da última escrita; se ela não fizer sentido (arquivo copiado, relógio
    /// alterado), supõe que vai até o próximo arquivo ou pela duração normal.
    /// </summary>
    public static List<RecordingSpan> Spans(IReadOnlyList<RecordingFile> files, TimeSpan segment)
    {
        var result = new List<RecordingSpan>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i]; var next = i + 1 < files.Count ? files[i + 1].Start : DateTime.MaxValue;
            var limit = segment * 2 + TimeSpan.FromMinutes(1);
            var end = file.Written > file.Start && file.Written - file.Start <= limit ? file.Written
                : next - file.Start <= limit ? next : file.Start + segment;
            if (end > next) end = next;
            if (end > file.Start) result.Add(new RecordingSpan(file, end));
        }
        return result;
    }

    /// <summary>
    /// Escolhe o que apagar, do mais antigo para o mais novo: vencidos, excesso do limite total e o que falta para o
    /// espaço livre mínimo. Arquivos iniciados há menos de <paramref name="protectRecent"/> podem estar em uso e ficam.
    /// Os protegidos ficam sempre e não contam no limite total; senão, eles expulsariam as gravações novas.
    /// </summary>
    public static List<RecordingFile> PlanCleanup(IReadOnlyList<RecordingFile> files, RecordingSettings settings, DateTime localNow, long? freeBytes, TimeSpan protectRecent)
    {
        const long gb = 1024L * 1024 * 1024;
        var total = files.Where(f => !f.Protected).Sum(f => f.Bytes);
        var free = freeBytes ?? long.MaxValue;
        var maximum = settings.MaxGb > 0 ? settings.MaxGb * gb : long.MaxValue;
        var minimumFree = settings.MinFreeGb * gb;
        var expiredBefore = settings.RetentionDays > 0 ? localNow.AddDays(-settings.RetentionDays) : DateTime.MinValue;
        var recentAfter = localNow - protectRecent;
        var plan = new List<RecordingFile>();
        foreach (var file in files.Where(f => !f.Protected).OrderBy(f => f.Start))
        {
            if (file.Start >= recentAfter) break;
            if (file.Start >= expiredBefore && total <= maximum && free >= minimumFree) break;
            plan.Add(file);
            total -= file.Bytes;
            if (free != long.MaxValue) free += file.Bytes;
        }
        return plan;
    }

    /// <summary>Apaga os arquivos planejados e devolve quantos e quantos bytes saíram; falhas são registradas e ignoradas.</summary>
    public static (int Count, long Bytes) Delete(IEnumerable<RecordingFile> files)
    {
        return Delete(files, out _);
    }

    /// <summary>Apaga os arquivos planejados e devolve também os que saíram, para quem mantém um índice não varrer tudo de novo.</summary>
    public static (int Count, long Bytes) Delete(IEnumerable<RecordingFile> files, out List<RecordingFile> removed)
    {
        var deleted = new List<RecordingFile>();
        var count = 0; long bytes = 0; string? firstError = null; var failures = 0;
        foreach (var file in files)
        {
            lock (FileGate)
            {
                // Pode ter sido protegido depois que o plano foi feito; a proteção usa a mesma trava.
                if (File.Exists(KeepPath(file.Path))) continue;
                try
                {
                    File.Delete(file.Path); count++; bytes += file.Bytes; deleted.Add(file);
                    try { File.Delete(MixedPath(file.Path)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures++; firstError ??= ex.Message; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures++; firstError ??= ex.Message; }
            }
        }
        if (failures > 0) AppLog.Warn($"Gravação: {failures} arquivo(s) não puderam ser apagados na limpeza. Primeiro erro: {firstError}");
        removed = deleted;
        return (count, bytes);
    }

    /// <summary>Remove pastas de dias passados que ficaram vazias. Directory.Delete sem recursão falha se houver qualquer arquivo.</summary>
    public static void RemoveEmptyDays(string root, DateTime localNow)
    {
        foreach (var (folder, _) in CameraFolders(root))
            foreach (var (day, date) in DayFolders(folder))
            {
                if (date >= localNow.Date.AddDays(-1)) continue;
                try { if (!day.EnumerateFileSystemInfos().Any()) day.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
    }

    private static IEnumerable<(DirectoryInfo Folder, RecordingFolderInfo Info)> CameraFolders(string root, long? device = null, ushort? channel = null)
    {
        var directory = new DirectoryInfo(root);
        if (!directory.Exists) yield break;
        var folders = directory.EnumerateDirectories().ToList();
        // O nome da pasta termina com " (dispositivo-canal)" (canal começando em 1): com um alvo, só o marcador dela é lido.
        if (device is { } wantedDevice && channel is { } wantedChannel)
        {
            var suffix = $" ({wantedDevice}-{wantedChannel + 1})";
            var found = false;
            foreach (var folder in folders)
            {
                if (!folder.Name.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (ReadMarker(folder.FullName) is { } info && info.Device == wantedDevice && info.Channel == wantedChannel)
                {
                    found = true; yield return (folder, info);
                }
            }
            // Pasta renomeada à mão: mantém a descoberta antiga, lendo os marcadores.
            if (found) yield break;
        }
        foreach (var folder in folders)
        {
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (ReadMarker(folder.FullName) is { } info && (device is null || info.Device == device) && (channel is null || info.Channel == channel)) yield return (folder, info);
        }
    }

    private static IEnumerable<(DirectoryInfo Folder, DateTime Date)> DayFolders(DirectoryInfo camera)
    {
        foreach (var day in camera.EnumerateDirectories())
        {
            if (day.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (DateTime.TryParseExact(day.Name, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) yield return (day, date);
        }
    }

    private static RecordingFolderInfo? ReadMarker(string folder)
    {
        try
        {
            var path = Path.Combine(folder, MarkerName);
            return File.Exists(path) ? JsonSerializer.Deserialize<RecordingFolderInfo>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Raiz do disco em que a pasta está: a unidade no Windows, o ponto de montagem no Linux; null se não der para saber.</summary>
    public static string? MountOf(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            return OperatingSystem.IsWindows() ? Path.GetPathRoot(full) : MountOf(full, DriveInfo.GetDrives().Select(d => d.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static string? MountOf(string full, IEnumerable<string> mounts) =>
        mounts.Where(m => full == m || full.StartsWith(m.EndsWith('/') ? m : m + "/", StringComparison.Ordinal)).MaxBy(m => m.Length);

    /// <summary>Espaço livre para o usuário na pasta, inclusive em compartilhamentos de rede; null se o sistema não informar.</summary>
    public static long? FreeBytes(string folder)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return GetDiskFreeSpaceEx(folder, out var available, out _, out _) ? (long)Math.Min(available, long.MaxValue) : null;
            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}
