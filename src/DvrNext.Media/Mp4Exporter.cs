using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DvrNext.Media;

public sealed class ExportException(string message) : Exception(message);

/// <summary>
/// Exporta o trecho RTSP para MP4 sem recodificar. Por padrão normaliza a proporção exibida para 16:9;
/// com <c>normalizeAspect: false</c> copia o fluxo como está, para o arquivo ficar igual às gravações locais
/// (mesmo cabeçalho de vídeo, então dá para juntar os dois no mesmo corte).
/// </summary>
public static class Mp4Exporter
{
    private static long _sequence;
    private static readonly Regex CredentialsInUrl = new(@"rtsp://[^\s@/]+@", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static async Task ExportAsync(string ffmpegPath, string ffprobePath, string url, string destination, int durationSeconds, IProgress<int>? progress = null, CancellationToken ct = default, bool rtspInput = true, bool normalizeAspect = true)
    {
        if (durationSeconds is <= 0 or > 86400) throw new ExportException("Intervalo inválido para exportação.");
        string fullDestination;
        try { fullDestination = Path.GetFullPath(destination); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { throw new ExportException("Escolha o arquivo MP4 de destino."); }
        if (File.Exists(fullDestination)) throw new ExportException("O arquivo já existe. Escolha outro nome.");
        var directory = Path.GetDirectoryName(fullDestination);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) throw new ExportException("Não foi possível criar o arquivo de destino.");
        var partial = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(fullDestination)}.mp4.partial-{Environment.ProcessId}-{Interlocked.Increment(ref _sequence)}");
        try { using var create = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { throw new ExportException("Não foi possível criar o arquivo de destino."); }
        var published = false;
        try
        {
            string? filter = null, aspect = null;
            if (normalizeAspect)
            {
                var (codec, width, height) = await ProbeAsync(ffprobePath, url, rtspInput, ct).ConfigureAwait(false);
                if (codec is not ("h264" or "hevc")) throw new ExportException("O stream não contém vídeo H.264/H.265 compatível.");
                (filter, aspect, _) = FfmpegCommands.AspectMetadata(codec, width, height);
            }
            var state = new ProgressState();
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                CreateNoWindow = true,
            };
            foreach (var argument in FfmpegCommands.ExportRemux(url, partial, durationSeconds, filter, aspect, rtspInput)) startInfo.ArgumentList.Add(argument);
            using var process = StartProcess(startInfo);
            using var registration = ct.Register(() => TryKill(process));
            var outputTask = ReadProgressAsync(process.StandardOutput, durationSeconds, progress, state);
            var errorTask = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { TryKill(process); }
            string stderr = "";
            try { await outputTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            try { stderr = await errorTask.ConfigureAwait(false); } catch (IOException) { }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            int exitCode;
            try { exitCode = process.ExitCode; } catch { exitCode = -1; }
            if (exitCode != 0) throw new ExportException(Classify(stderr, exitCode));
            if (!state.HasFrame || state.LastMs + 2000 < (long)durationSeconds * 1000)
                throw new ExportException("Exportação não concluída: o stream de vídeo foi encerrado antes do período solicitado.");
            ct.ThrowIfCancellationRequested();
            try { File.Move(partial, fullDestination, overwrite: false); published = true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ExportException("Não foi possível concluir o arquivo. Confira a pasta e se o nome já existe.");
            }
            progress?.Report(100);
        }
        finally
        {
            if (!published) { try { if (File.Exists(partial)) File.Delete(partial); } catch { } }
        }
    }

    private static async Task<(string Codec, int Width, int Height)> ProbeAsync(string ffprobePath, string url, bool rtspInput, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-v"); startInfo.ArgumentList.Add("error");
        if (rtspInput) { startInfo.ArgumentList.Add("-rtsp_transport"); startInfo.ArgumentList.Add("tcp"); }
        foreach (var argument in new[] { "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height", "-of", "json", url }) startInfo.ArgumentList.Add(argument);
        using var process = StartProcess(startInfo);
        using var registration = ct.Register(() => TryKill(process));
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            TryKill(process);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            try { await Task.WhenAll(outputTask, errorTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            if (ct.IsCancellationRequested) throw;
            throw new ExportException("Tempo limite ao consultar o vídeo para exportação.");
        }
        string json;
        try { json = await outputTask.ConfigureAwait(false); await errorTask.ConfigureAwait(false); }
        catch (IOException) { throw new ExportException("Não foi possível consultar o formato do vídeo no DVR."); }
        int exitCode;
        try { exitCode = process.ExitCode; } catch { exitCode = -1; }
        if (exitCode != 0) throw new ExportException("Não foi possível consultar o formato do vídeo no DVR.");
        try
        {
            using var document = JsonDocument.Parse(json);
            var streams = document.RootElement.GetProperty("streams");
            if (streams.GetArrayLength() == 0) throw new ExportException("O stream não contém vídeo H.264/H.265 compatível.");
            var stream = streams[0];
            var codec = stream.GetProperty("codec_name").GetString()?.ToLowerInvariant() ?? "";
            var width = stream.GetProperty("width").GetInt32();
            var height = stream.GetProperty("height").GetInt32();
            return (codec, width, height);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new ExportException("Não foi possível consultar o formato do vídeo no DVR.");
        }
    }

    private sealed class ProgressState
    {
        public long LastMs;
        public long Frames;
        public bool HasFrame;
        public int Percent = -1;
    }

    private static async Task ReadProgressAsync(StreamReader reader, int durationSeconds, IProgress<int>? progress, ProgressState state)
    {
        // Lê tudo de uma vez: output do FFmpeg -progress é curto (poucas KB), evita alocações de string por linha
        var output = await reader.ReadToEndAsync().ConfigureAwait(false);
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
            {
                if (long.TryParse(line[12..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds) && microseconds >= 0)
                {
                    var ms = microseconds / 1000;
                    if (ms > state.LastMs) state.LastMs = ms;
                    var percent = (int)Math.Min(99, state.LastMs * 100 / ((long)durationSeconds * 1000));
                    if (percent != state.Percent)
                    {
                        state.Percent = percent;
                        try { progress?.Report(percent); } catch { }
                    }
                }
            }
            else if (line.StartsWith("frame=", StringComparison.Ordinal))
            {
                if (long.TryParse(line[6..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames))
                {
                    state.Frames = frames;
                    if (frames > 0) state.HasFrame = true;
                }
            }
        }
    }

    private static string Classify(string stderr, int exitCode)
    {
        var text = CredentialsInUrl.Replace(stderr, "rtsp://***@");
        if (Regex.IsMatch(text, @"\b401\b|Unauthorized", RegexOptions.IgnoreCase))
            return "Exportação não concluída: autenticação recusada pelo servidor RTSP.";
        if (Regex.IsMatch(text, @"\b404\b|Not Found", RegexOptions.IgnoreCase))
            return "Exportação não concluída: stream de gravação não encontrado no DVR.";
        if (Regex.IsMatch(text, @"timed out|Connection timeout|Operation timeout", RegexOptions.IgnoreCase))
            return "Exportação não concluída: tempo limite na conexão com o DVR.";
        if (Regex.IsMatch(text, @"Connection refused|No route to host|Connection reset|Broken pipe", RegexOptions.IgnoreCase))
            return "Exportação não concluída: não foi possível conectar ao DVR.";
        return $"Exportação não concluída: falha no pipeline de vídeo (código {exitCode}).";
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private static Process StartProcess(ProcessStartInfo startInfo)
    {
        try { return FfmpegProcess.Start(startInfo); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { throw new ExportException("Não foi possível iniciar o exportador."); }
    }
}
