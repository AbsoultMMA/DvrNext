using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using DvrNext.Media;

namespace DvrNext.App.Services;

/// <summary>Bitmap reutilizado que recebe os quadros do decoder com uma única cópia. Só usar na thread da interface.</summary>
internal sealed class FrameBitmap
{
    private VideoFrameBuffer? _source;
    private long _lastVersion = -1;

    public IImage? Bitmap { get; private set; }

    /// <summary>Copia o quadro mais recente se ele ainda não foi exibido; null quando não há nada novo para desenhar.</summary>
    public FrameInfo? Pull(VideoFrameBuffer frames)
    {
        if (!ReferenceEquals(frames, _source)) { Reset(); _source = frames; }
        if (frames.Peek() is not { } meta || meta.Version == _lastVersion) return null;
        if (meta.Color != FrameColor.Bgra)
        {
            // O desenho lê direto do buffer; aqui basta saber que há quadro novo.
            if (Bitmap is not Nv12Image current || current.Size != new Size(meta.Width, meta.Height)) Bitmap = new Nv12Image(frames, meta.Width, meta.Height);
            _lastVersion = meta.Version;
            return meta;
        }
        if (Bitmap is not WriteableBitmap bitmap || bitmap.PixelSize.Width != meta.Width || bitmap.PixelSize.Height != meta.Height)
            Bitmap = bitmap = new WriteableBitmap(new PixelSize(meta.Width, meta.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var locked = bitmap.Lock();
        if (!frames.CopyLatestTo(locked.Address, locked.RowBytes, meta.Width, meta.Height, out var copied)) return null;
        _lastVersion = copied.Version;
        return copied;
    }

    public void Reset()
    {
        _source = null;
        _lastVersion = -1;
        Bitmap = null;
    }
}
