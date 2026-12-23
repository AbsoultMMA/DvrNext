namespace DvrNext.Media;

/// <summary>Resultado de uma verificação curta de stream RTSP (primeiro quadro decodificado).</summary>
public sealed record StreamProbeResult(bool Ok, string Codec, int Width, int Height, string Summary, string? Error, bool TimedOut = false)
{
    public static StreamProbeResult Success(PlayerStartedInfo info) =>
        new(true, info.Codec, info.SourceWidth, info.SourceHeight, $"{info.Codec} · {info.SourceWidth}×{info.SourceHeight} · {info.Backend}", null);

    public static StreamProbeResult Failure(string error, bool timedOut = false) =>
        new(false, "", 0, 0, "", error, timedOut);
}

/// <summary>Testa se uma URL RTSP entrega vídeo H.264/H.265 válido, usando um FFmpeg curto em CPU.</summary>
public static class StreamProbe
{
    public static async Task<StreamProbeResult> ProbeAsync(string ffmpegPath, string url, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath)) return StreamProbeResult.Failure("FFmpeg não encontrado para verificar o canal.");
        var limit = timeout ?? TimeSpan.FromSeconds(6);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(limit);
        var started = new TaskCompletionSource<PlayerStartedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var player = new RtspVideoPlayer(ffmpegPath, url, hardwareDecode: false, playback: false, generation: 0, maxWidth: 960, maxHeight: 540);
        player.Started += info => started.TrySetResult(info);
        Task run;
        try { run = player.RunAsync(linked.Token); }
        catch (Exception ex) { return StreamProbeResult.Failure(ex.Message); }
        try
        {
            var finished = await Task.WhenAny(started.Task, run).ConfigureAwait(false);
            if (finished == started.Task)
            {
                var info = await started.Task.ConfigureAwait(false);
                linked.Cancel();
                try { await run.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                return StreamProbeResult.Success(info);
            }
            try
            {
                await run.ConfigureAwait(false);
            }
            catch (VideoPipelineException ex)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                return StreamProbeResult.Failure(ex.Message);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                return StreamProbeResult.Failure("Tempo limite ao verificar o canal.", timedOut: true);
            }
            if (started.Task.IsCompletedSuccessfully) return StreamProbeResult.Success(started.Task.Result);
            return StreamProbeResult.Failure("O stream foi encerrado sem enviar vídeo.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return StreamProbeResult.Failure(ex.Message); }
    }
}
