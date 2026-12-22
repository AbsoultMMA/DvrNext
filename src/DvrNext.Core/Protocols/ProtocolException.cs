namespace DvrNext.Core;

public enum ProtocolErrorKind
{
    Communication, Timeout, Protocol, Rejected, Authentication, Closed, RecordingProtocol,
}

public sealed class ProtocolException : Exception
{
    public ProtocolErrorKind Kind { get; }
    public long Code { get; }

    public ProtocolException(ProtocolErrorKind kind, string message, long code = -1, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        Code = code;
    }

    public bool Retryable => Kind is ProtocolErrorKind.Communication or ProtocolErrorKind.Timeout or ProtocolErrorKind.Closed or ProtocolErrorKind.Rejected;
}
