namespace DvrNext.Media;

public sealed class MediaException(string message) : Exception(message);

public enum VideoFailureKind { Authentication, NotFound, Timeout, Connection, Unsupported, Other }

/// <summary>Falha do pipeline de vídeo, já sem URL/credenciais na mensagem.</summary>
public sealed class VideoPipelineException(VideoFailureKind kind, string message, int exitCode = 0, Exception? inner = null) : Exception(message, inner)
{
    public VideoFailureKind Kind { get; } = kind;
    public int ExitCode { get; } = exitCode;
    public bool Retryable => Kind is not VideoFailureKind.Authentication;
    /// <summary>Falha que tenta o substream e, nele, usa a espera lenta em vez de encerrar o tile.</summary>
    public bool SlowRetry => Kind is VideoFailureKind.NotFound or VideoFailureKind.Unsupported;
    public bool SubstreamFallback => SlowRetry;
}
