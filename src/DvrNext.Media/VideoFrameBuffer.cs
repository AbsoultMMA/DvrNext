using System.Runtime.InteropServices;

namespace DvrNext.Media;

public readonly record struct FrameInfo(int Width, int Height, long Version, long Generation, int ByteCount, FrameColor Color = FrameColor.Bgra, long PositionMs = 0);

/// <summary>Último quadro, BGRA ou NV12, compartilhado entre o decoder e a interface, com buffers reutilizados.</summary>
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

    public void Publish(int width, int height, long generation, FrameColor color = FrameColor.Bgra, long positionMs = 0)
    {
        lock (_gate)
        {
            var previous = _info;
            (_front, _back) = (_back, _front);
            _info = new FrameInfo(width, height, previous.Version + 1, generation, color == FrameColor.Bgra ? width * height * 4 : width * height * 3 / 2, color, positionMs);
        }
    }

    /// <summary>Usa o quadro mais recente sem copiar; o decoder espera, então a ação deve ser curta.</summary>
    public void Read(Action<byte[], FrameInfo> action)
    {
        lock (_gate) { if (_front is not null) action(_front, _info); }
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

    /// <summary>
    /// Copia o quadro mais recente direto para a memória de um bitmap, linha a linha se o passo for diferente.
    /// Retorna false sem escrever nada quando não há quadro ou quando o tamanho mudou desde o Peek.
    /// </summary>
    public bool CopyLatestTo(IntPtr destination, int destinationRowBytes, int width, int height, out FrameInfo info)
    {
        lock (_gate)
        {
            info = _info;
            var rowBytes = width * 4;
            if (_front is null || _info.Color != FrameColor.Bgra || destination == IntPtr.Zero || _info.Width != width || _info.Height != height || destinationRowBytes < rowBytes) return false;
            if (destinationRowBytes == rowBytes) Marshal.Copy(_front, 0, destination, rowBytes * height);
            else for (var y = 0; y < height; y++) Marshal.Copy(_front, y * rowBytes, destination + y * destinationRowBytes, rowBytes);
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
