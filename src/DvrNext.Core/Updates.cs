using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DvrNext.Core;

/// <summary>O que fazer com uma versão nova: avisar, instalar sozinho de madrugada ou não procurar.</summary>
public static class UpdateModes
{
    public const string Notify = "notify", Auto = "auto", Off = "off";
    public static string Normalize(string? value) => value is Auto or Off ? value : Notify;
    /// <summary>Entre 3 h e 5 h, quando parar a gravação por alguns segundos incomoda menos.</summary>
    public static bool IsNight(DateTime now) => now.Hour is 3 or 4;
}

public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record UpdateRelease(string Version, string Tag, string Package)
{
    public string Page => $"{UpdateSource.Repository}/releases/tag/{Tag}";
    public string PackageUrl => $"{UpdateSource.Repository}/releases/download/{Tag}/{Package}";
}

/// <summary>Procura e baixa versões do repositório oficial. O endereço é fixo e nada sobre o computador é enviado.</summary>
public sealed partial class UpdateSource : IDisposable
{
    public const string Repository = "https://github.com/AbsoultMMA/DvrNext";
    private const string LatestUrl = "https://api.github.com/repos/AbsoultMMA/DvrNext/releases/latest";
    private const long MaxPackageBytes = 1L << 30;
    private const int MaxTextBytes = 4 << 20;
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(60);
    private readonly HttpClient _http;

    public UpdateSource(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
        // O GitHub exige um nome de programa; ele não identifica a pessoa nem o computador.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DvrNext-Updater");
    }

    [GeneratedRegex(@"^v?(\d{1,4}\.\d{1,4}\.\d{1,4})$")] private static partial Regex TagPattern();
    [GeneratedRegex(@"^([0-9a-fA-F]{64})(\s|$)")] private static partial Regex HashPattern();

    /// <summary>Nome do pacote do aplicativo para este computador; nulo quando não existe um que se instale sozinho.</summary>
    public static string? AppPackage(string version) => (OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture) switch
    {
        (true, _, Architecture.X64) => $"DvrNext-{version}-win-x64.zip",
        (_, true, Architecture.X64) => $"DvrNext-{version}-linux-x64.tar.gz",
        (_, true, Architecture.Arm64) => $"DvrNext-{version}-linux-arm64.tar.gz",
        _ => null,
    };

    public static string ServerPackage(string version) => $"DvrNext-Server-{version}-linux-x64.tar.gz";

    public static bool IsNewer(string candidate, string current) => Version.TryParse(candidate, out var a) && Version.TryParse(current, out var b) && a > b;

    /// <summary>Devolve a última versão publicada, ou nulo quando esta já é a mais nova.</summary>
    public async Task<UpdateRelease?> FindAsync(string current, Func<string, string?> package, CancellationToken ct = default)
    {
        string text;
        try
        {
            using var response = await _http.GetAsync(LatestUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            // Sem nenhuma versão publicada, o GitHub responde 404.
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new UpdateException($"O GitHub respondeu com o erro {(int)response.StatusCode}. Tente mais tarde.");
            text = await ReadTextAsync(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNetwork(ex, ct)) { throw new UpdateException("Não foi possível falar com o GitHub. Confira a internet.", ex); }
        try
        {
            using var json = JsonDocument.Parse(text);
            var tag = json.RootElement.GetProperty("tag_name").GetString() ?? "";
            if (TagPattern().Match(tag) is not { Success: true } match) throw new UpdateException("A última versão publicada tem um nome que o DvrNext não reconhece.");
            var version = match.Groups[1].Value;
            if (!IsNewer(version, current)) return null;
            var name = package(version) ?? throw new UpdateException($"A versão {version} saiu, mas não há pacote para este sistema.");
            var names = json.RootElement.GetProperty("assets").EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToHashSet();
            if (!names.Contains(name) || !names.Contains(name + ".sha256")) throw new UpdateException($"A versão {version} saiu, mas o pacote deste sistema ainda não foi publicado.");
            return new UpdateRelease(version, tag, name);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { throw new UpdateException("O GitHub deu uma resposta que o DvrNext não entendeu.", ex); }
    }

    /// <summary>Baixa o pacote e só o entrega depois de conferir o SHA-256 publicado junto.</summary>
    public async Task<string> DownloadAsync(UpdateRelease release, string folder, Action<int>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        var final = Path.Combine(folder, release.Package); var part = final + ".parte";
        try
        {
            string expected;
            using (var response = await _http.GetAsync(release.PackageUrl + ".sha256", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (HashPattern().Match(await ReadTextAsync(response, ct).ConfigureAwait(false)) is not { Success: true } match) throw new UpdateException("O arquivo de conferência da versão nova está errado. Nada foi instalado.");
                expected = match.Groups[1].Value;
            }
            using (var response = await _http.GetAsync(release.PackageUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var size = response.Content.Headers.ContentLength;
                if (size > MaxPackageBytes) throw new UpdateException("O pacote da versão nova é grande demais. Nada foi instalado.");
                // Pacote, conteúdo aberto, cópia nova e a anterior guardada ocupam espaço ao mesmo tempo.
                if (size is { } bytes && FreeSpace(folder) is { } free && free < bytes * 8) throw new UpdateException("Falta espaço em disco para baixar a versão nova.");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var output = File.Create(part))
                {
                    var buffer = new byte[128 * 1024]; long total = 0; var last = -1;
                    while (true)
                    {
                        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct); silence.CancelAfter(Silence);
                        var read = await input.ReadAsync(buffer, silence.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        if ((total += read) > MaxPackageBytes) throw new UpdateException("O pacote da versão nova é grande demais. Nada foi instalado.");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        if (size is > 0 && (int)(total * 100 / size.Value) is var percent && percent != last) progress?.Invoke(last = percent);
                    }
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new UpdateException("O pacote baixado não confere com o publicado. Nada foi instalado.");
            }
            File.Move(part, final, overwrite: true);
            return final;
        }
        catch (Exception ex) when (IsNetwork(ex, ct)) { throw new UpdateException("O download da versão nova parou no meio. O DvrNext tenta de novo mais tarde.", ex); }
        finally { try { File.Delete(part); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Abre o pacote e devolve a pasta onde está o programa.</summary>
    public static string Extract(string package, string folder, string program)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        if (package.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ZipFile.ExtractToDirectory(package, folder);
        else { using var file = File.OpenRead(package); using var gzip = new GZipStream(file, CompressionMode.Decompress); TarFile.ExtractToDirectory(gzip, folder, false); }
        return new[] { folder }.Concat(Directory.EnumerateDirectories(folder)).FirstOrDefault(d => File.Exists(Path.Combine(d, program)))
            ?? throw new UpdateException("O pacote da versão nova está incompleto. Nada foi instalado.");
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(Silence);
        var memory = new MemoryStream(); var buffer = new byte[16 * 1024];
        while (await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false) is var read and > 0)
        {
            if (memory.Length + read > MaxTextBytes) throw new UpdateException("O GitHub mandou uma resposta grande demais.");
            memory.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(memory.ToArray());
    }

    private static bool IsNetwork(Exception ex, CancellationToken ct) => ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested || ex is IOException { InnerException: System.Net.Sockets.SocketException } or HttpIOException;
    private static long? FreeSpace(string folder) { try { return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; } catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; } }
    public void Dispose() => _http.Dispose();
}

/// <summary>Troca os arquivos do programa guardando os anteriores. Arquivos da pessoa na mesma pasta não são tocados.</summary>
public sealed class UpdateSwap(string source, string target)
{
    public const string WorkFolder = ".atualizacao";
    private readonly string _work = Path.Combine(target, WorkFolder);
    private readonly List<string> _moved = [], _placed = [];
    private string Old => Path.Combine(_work, "anterior");
    private string New => Path.Combine(_work, "novo");

    /// <summary>Copia tudo antes e só então troca, para a pasta ficar misturada pelo menor tempo possível. Se algo falhar, desfaz.</summary>
    public void Apply()
    {
        if (Directory.Exists(_work)) Directory.Delete(_work, true);
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(source, f)).ToList();
        try
        {
            foreach (var file in files) { var copy = Folder(Path.Combine(New, file)); File.Copy(Path.Combine(source, file), copy); }
            foreach (var file in files)
            {
                var current = Path.Combine(target, file);
                // Renomear funciona até com o arquivo em uso; sobrescrever, não.
                if (File.Exists(current)) { File.Move(current, Folder(Path.Combine(Old, file))); _moved.Add(file); }
                File.Move(Path.Combine(New, file), Folder(current)); _placed.Add(file);
            }
        }
        catch
        {
            // O erro original precisa chegar a quem chamou, mesmo que o desfazer também falhe em algum arquivo.
            try { Undo(); } catch { }
            throw;
        }
    }

    public void Undo()
    {
        var rejected = Path.Combine(_work, "recusado");
        var failures = new List<Exception>();
        var remainingPlaced = new List<string>();
        var remainingMoved = new List<string>();
        foreach (var file in Enumerable.Reverse(_placed))
        {
            try { File.Move(Path.Combine(target, file), Folder(Path.Combine(rejected, file)), overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures.Add(ex); remainingPlaced.Add(file); }
        }
        foreach (var file in Enumerable.Reverse(_moved))
        {
            try { File.Move(Path.Combine(Old, file), Path.Combine(target, file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures.Add(ex); remainingMoved.Add(file); }
        }
        _placed.Clear(); _placed.AddRange(remainingPlaced);
        _moved.Clear(); _moved.AddRange(remainingMoved);
        if (failures.Count == 0) Clean(target);
        else throw new IOException("Não foi possível desfazer a troca de arquivos por completo.", failures[0]);
    }

    /// <summary>Apaga a cópia anterior. O que ainda estiver em uso fica para a próxima vez.</summary>
    public static void Clean(string target)
    {
        try { var work = Path.Combine(target, WorkFolder); if (Directory.Exists(work)) Directory.Delete(work, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Folder(string file) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); return file; }
}
