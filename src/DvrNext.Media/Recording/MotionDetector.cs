using System.Diagnostics;
using DvrNext.Core;

namespace DvrNext.Media.Recording;

/// <summary>
/// Acha movimento em quadros cinza de 160×90, 5 por segundo. Na dúvida, considera que houve movimento: o erro barato é
/// guardar vídeo demais. A comparação é com 1 s antes, para também notar quem anda devagar.
/// </summary>
public sealed class MotionDetector
{
    public const int Width = 160, Height = 90, Rate = 5;
    internal const int Block = 10, Columns = Width / Block, Rows = Height / Block, Blocks = Columns * Rows;
    private const int PixelChange = 16, PixelsPerBlock = 3, MaxIgnored = 6;
    private readonly byte[][] _history = [.. Enumerable.Range(0, Rate).Select(_ => new byte[Width * Height])];
    private readonly List<bool[]> _active = [];

    public int Frames => _active.Count;

    public void Add(ReadOnlySpan<byte> frame)
    {
        var active = new bool[Blocks]; var index = _active.Count;
        if (index > 0)
        {
            Compare(frame, _history[index < Rate ? 0 : index % Rate], active);
        }
        frame.CopyTo(_history[index % Rate]);
        _active.Add(active);
    }

    /// <summary>Marca os blocos em que alguns pontos mudaram bastante.</summary>
    internal static void Compare(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> before, bool[] active)
    {
        for (var block = 0; block < Blocks; block++)
        {
            var changed = 0; var origin = block / Columns * Block * Width + block % Columns * Block;
            active[block] = false;
            for (var y = 0; y < Block && !active[block]; y++)
                for (var x = 0; x < Block; x++)
                {
                    var at = origin + y * Width + x;
                    if (Math.Abs(frame[at] - before[at]) > PixelChange && ++changed >= PixelsPerBlock) { active[block] = true; break; }
                }
        }
    }

    /// <summary>Trechos com movimento, já com a folga pedida. Depois do último quadro analisado, tudo conta como movimento.</summary>
    public List<KeepRange> Ranges(double before, double after)
    {
        // O relógio que o DVR escreve na imagem muda a cada segundo. Só é ignorado se for pequeno, constante e na borda.
        var clock = Enumerable.Range(0, Blocks).Where(b => (b / Columns is 0 or Rows - 1) && _active.Count >= 10 * Rate && _active.Count(a => a[b]) > _active.Count * 0.6).ToHashSet();
        if (clock.Count > MaxIgnored) clock.Clear();
        var result = new List<KeepRange>();
        for (var i = 0; i < _active.Count; i++)
        {
            var moving = false;
            for (var b = 0; b < Blocks && !moving; b++) moving = _active[i][b] && !clock.Contains(b);
            if (moving) Add(result, new KeepRange(i / (double)Rate - before, (i + 1) / (double)Rate + after));
        }
        Add(result, new KeepRange(_active.Count / (double)Rate, double.MaxValue));
        return result;
    }

    /// <summary>Acrescenta em ordem, unindo trechos que se tocam.</summary>
    internal static void Add(List<KeepRange> ranges, KeepRange next)
    {
        if (ranges.Count > 0 && next.From <= ranges[^1].To) ranges[^1] = new KeepRange(ranges[^1].From, Math.Max(ranges[^1].To, next.To));
        else ranges.Add(next);
    }

    /// <summary>Analisa um arquivo inteiro, com um núcleo e prioridade baixa. Devolve null se não der para confiar no resultado.</summary>
    public static async Task<List<KeepRange>?> AnalyzeAsync(string ffmpeg, string file, double before, double after, ProcessPriorityClass priority, CancellationToken ct)
    {
        var info = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in FfmpegCommands.MotionFrames(file, Width, Height, Rate)) info.ArgumentList.Add(argument);
        using var process = FfmpegProcess.Start(info);
        try { process.PriorityClass = priority; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            var detector = new MotionDetector(); var frame = new byte[Width * Height]; var output = process.StandardOutput.BaseStream;
            while (await output.ReadAtLeastAsync(frame, frame.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false) == frame.Length) detector.Add(frame);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var text = await errors.ConfigureAwait(false);
            if (process.ExitCode == 0 && detector.Frames >= Rate) return detector.Ranges(before, after);
            AppLog.Warn("Análise de movimento falhou: " + (text.Length > 300 ? text[^300..] : text));
            return null;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
    }
}
