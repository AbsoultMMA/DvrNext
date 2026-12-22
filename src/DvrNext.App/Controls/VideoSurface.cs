using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DvrNext.App.Controls;

/// <summary>Superfície que desenha o último quadro BGRA mantendo a proporção (equivalente ao image-fit: contain).</summary>
public sealed class VideoSurface : Control
{
    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<VideoSurface, IImage?>(nameof(Source));

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    static VideoSurface() { AffectsRender<VideoSurface>(SourceProperty); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var source = Source;
        if (source is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var pixelWidth = source.Size.Width;
        var pixelHeight = source.Size.Height;
        if (pixelWidth <= 0 || pixelHeight <= 0) return;
        var scale = Math.Min(Bounds.Width / pixelWidth, Bounds.Height / pixelHeight);
        var width = pixelWidth * scale;
        var height = pixelHeight * scale;
        var destination = new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
        context.DrawImage(source, new Rect(0, 0, pixelWidth, pixelHeight), destination);
    }
}
