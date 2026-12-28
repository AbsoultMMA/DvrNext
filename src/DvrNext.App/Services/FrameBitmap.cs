using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using DvrNext.Media;

namespace DvrNext.App.Services;

/// <summary>Bitmap reutilizado que recebe os quadros do decoder com uma única cópia. Só usar na thread da interface.</summary>
internal sealed class FrameBitmap : IDisposable
{
    private VideoFrameBuffer? _source;
    private long _lastVersion = -1;
    private bool _disposed;

    public IImage? Bitmap { get; private set; }

    /// <summary>Copia o quadro mais recente se ele ainda não foi exibido; null quando não há nada novo para desenhar.</summary>
    public FrameInfo? Pull(VideoFrameBuffer frames)
    {
        if (_disposed) return null;
        // A imagem anterior continua na tela até o quadro novo chegar; só é descartada quando houver substituição.
        if (!ReferenceEquals(frames, _source)) { _source = frames; _lastVersion = -1; }
        if (frames.Peek() is not { } meta || meta.Version == _lastVersion) return null;
        if (meta.Color != FrameColor.Bgra)
        {
            // O desenho lê direto do buffer; aqui basta saber que há quadro novo.
            if (Bitmap is not Nv12Image current || !ReferenceEquals(current.Frames, frames) || current.Size != new Size(meta.Width, meta.Height))
                Replace(new Nv12Image(frames, meta.Width, meta.Height));
            _lastVersion = meta.Version;
            return meta;
        }
        if (Bitmap is WriteableBitmap bitmap && bitmap.PixelSize.Width == meta.Width && bitmap.PixelSize.Height == meta.Height)
        {
            using var locked = bitmap.Lock();
            if (!frames.CopyLatestTo(locked.Address, locked.RowBytes, meta.Width, meta.Height, out var copied)) return null;
            _lastVersion = copied.Version;
            return copied;
        }
        // Só troca depois de copiar: se o quadro mudar no meio, o bitmap anterior continua válido na tela.
        var next = new WriteableBitmap(new PixelSize(meta.Width, meta.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        FrameInfo info;
        using (var locked = next.Lock())
        {
            if (!frames.CopyLatestTo(locked.Address, locked.RowBytes, meta.Width, meta.Height, out info))
            {
                next.Dispose();
                return null;
            }
        }
        Replace(next);
        _lastVersion = info.Version;
        return info;
    }

    public void Reset()
    {
        _source = null;
        _lastVersion = -1;
        Replace(null);
    }

    /// <summary>Descarta o bitmap atual. O dono precisa soltar a referência exibida antes (na thread da interface).</summary>
    public void Dispose()
    {
        _disposed = true;
        Reset();
    }

    private void Replace(IImage? next)
    {
        var previous = Bitmap;
        Bitmap = next;
        switch (previous)
        {
            case Nv12Image nv12:
                nv12.Dispose();
                break;
            // Avalonia 12: WriteableBitmap herda de Bitmap, que implementa IDisposable com contagem de referências
            // (um desenho já enfileirado segura a própria referência e libera o recurso nativo quando terminar).
            case WriteableBitmap bitmap:
                bitmap.Dispose();
                break;
        }
    }
}
