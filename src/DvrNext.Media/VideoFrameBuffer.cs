namespace DvrNext.Media;

public readonly record struct FrameInfo(int Width, int Height, long Version, long Generation, int ByteCount);

/// <summary>Último quadro BGRA compartilhado entre o decoder e a interface, com buffers reutilizados.</summary>
public sealed class VideoFrameBuffer
{
    private readonly object _gate = new();
    private byte[]? _front;
    private byte[]? _back;
    private FrameInfo _info;

    public byte[] GetBackBuffer(int byteCount)
    {
        if (_back is null || _back.Length != byteCount) _back = new byte[byteCount];
        return _back;
    }

    public void Publish(int width, int height, long generation)
    {
        lock (_gate)
        {
            var previous = _info;
            (_front, _back) = (_back, _front);
            _info = new FrameInfo(width, height, previous.Version + 1, generation, width * height * 4);
        }
    }

    public FrameInfo? Peek()
    {
        lock (_gate) return _front is null ? null : _info;
    }

    public bool CopyLatest(byte[] destination, out FrameInfo info)
    {
        lock (_gate)
        {
            if (_front is null || destination.Length < _front.Length)
            {
                info = _info;
                return false;
            }
            Buffer.BlockCopy(_front, 0, destination, 0, _front.Length);
            info = _info;
            return true;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _front = null;
            _info = new FrameInfo(0, 0, _info.Version + 1, 0, 0);
        }
    }
}
