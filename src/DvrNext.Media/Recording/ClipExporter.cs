using System.Diagnostics;
using System.Globalization;
using System.Text;
using DvrNext.Core;
using DvrNext.Media.Live;

namespace DvrNext.Media.Recording;

/// <summary>Um arquivo de gravação com o horário em que ele termina.</summary>
public sealed record RecordingSpan(RecordingFile File, DateTime End);

/// <summary>
/// Junta um trecho de uma ou mais gravações num MP4 comum, sem recodificar. Por isso o corte começa no quadro completo
/// anterior ao pedido, em geral um ou dois segundos antes. Falhas entre arquivos somem: o vídeo pula por cima delas.
/// </summary>
public static class ClipExporter
{
    public static readonly TimeSpan MaxLength = TimeSpan.FromHours(2);

    public static async Task ExportAsync(string ffmpeg, IReadOnlyList<RecordingSpan> spans, DateTime from, DateTime to, string output, CancellationToken ct)
    {
        if (to <= from) throw new MediaException("O fim do trecho precisa ser depois do início.");
        if (to - from > MaxLength) throw new MediaException($"O trecho pode ter até {MaxLength.TotalHours:0} horas.");
        var list = new StringBuilder("ffconcat version 1.0\n");
        byte[]? description = null; var used = 0;
        foreach (var span in spans.Where(s => s.End > from && s.File.Start < to).OrderBy(s => s.File.Start))
        {
            if (await ReadDescriptionAsync(span.File.Path, ct).ConfigureAwait(false) is not { } current) continue;
            // Juntar vídeos de resoluções ou formatos diferentes sem recodificar daria um arquivo quebrado.
            if (description is not null && !description.AsSpan().SequenceEqual(current))
                throw new MediaException($"A câmera mudou de resolução ou formato às {span.File.Start:HH:mm:ss}. Corte um trecho antes e outro depois desse horário.");
            description = current; used++;
            list.Append(CultureInfo.InvariantCulture, $"file '{span.File.Path.Replace("'", "'\\''")}'\n");
            if (from > span.File.Start) list.Append(CultureInfo.InvariantCulture, $"inpoint {(from - span.File.Start).TotalSeconds:0.###}\n");
            if (to < span.End) list.Append(CultureInfo.InvariantCulture, $"outpoint {(to - span.File.Start).TotalSeconds:0.###}\n");
        }
        if (used == 0) throw new MediaException("Não há gravação nesse trecho.");

        var listPath = output + ".txt";
        await File.WriteAllTextAsync(listPath, list.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
        try
        {
            var info = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var argument in FfmpegCommands.JoinClip(listPath, output)) info.ArgumentList.Add(argument);
            using var process = FfmpegProcess.Start(info);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                throw;
            }
            var text = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
            {
                AppLog.Warn("Corte de gravação falhou: " + (text.Length > 600 ? text[^600..] : text));
                throw new MediaException("Não foi possível montar o trecho.");
            }
        }
        catch { TryDelete(output); throw; }
        finally { TryDelete(listPath); }
    }

    public static void TryDelete(string path) { try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    /// <summary>Descrição do vídeo no cabeçalho; null se o arquivo não tem nada aproveitável.</summary>
    private static async Task<byte[]?> ReadDescriptionAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var sawInit = (byte[]?)null;
            await foreach (var chunk in Mp4Fragments.ReadAsync(stream, ct).ConfigureAwait(false))
            {
                if (!chunk.IsInit) return sawInit;
                sawInit = Mp4Fragments.VideoDescription(chunk.Data);
            }
            // MP4 comum (como um trecho copiado do DVR): o moov vem antes do mdat e o leitor de fragmentos termina sem
            // devolver mdat; o cabeçalho lido já basta para conferir o formato.
            return sawInit;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MediaException) { }
        return null;
    }
}
