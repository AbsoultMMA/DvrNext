using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DvrNext.App.Controls;

/// <summary>Superfície que desenha o último quadro BGRA mantendo a proporção (equivalente ao image-fit: contain), com zoom digital.</summary>
public sealed class VideoSurface : Control
{
    public const double MaxZoom = 8;
    private const double WheelStep = 1.25;

    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<VideoSurface, IImage?>(nameof(Source));
    /// <summary>Identifica o que está sendo exibido; ao mudar de câmera, o zoom volta ao normal.</summary>
    public static readonly StyledProperty<string?> ZoomKeyProperty =
        AvaloniaProperty.Register<VideoSurface, string?>(nameof(ZoomKey));
    public static readonly DirectProperty<VideoSurface, double> ZoomProperty =
        AvaloniaProperty.RegisterDirect<VideoSurface, double>(nameof(Zoom), o => o.Zoom);

    private double _zoom = 1;
    // Ponto da imagem (0 a 1) que fica no meio da superfície.
    private Point _center = new(0.5, 0.5);

    public IImage? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public string? ZoomKey { get => GetValue(ZoomKeyProperty); set => SetValue(ZoomKeyProperty, value); }
    public double Zoom { get => _zoom; private set => SetAndRaise(ZoomProperty, ref _zoom, value); }
    public bool IsZoomed => Zoom > 1;

    static VideoSurface()
    {
        AffectsRender<VideoSurface>(SourceProperty, ZoomProperty);
        ClipToBoundsProperty.OverrideDefaultValue<VideoSurface>(true);
        ZoomKeyProperty.Changed.AddClassHandler<VideoSurface>((surface, _) => surface.ResetZoom());
    }

    public void ResetZoom() { _center = new Point(0.5, 0.5); Zoom = 1; InvalidateVisual(); }

    /// <summary>Gira a roda: aproxima ou afasta mantendo parado o ponto sob o mouse. Devolve falso se não há o que fazer.</summary>
    public bool ZoomByWheel(Point at, double delta)
    {
        if (delta == 0 || !TryImageSize(out var image)) return false;
        var target = Math.Clamp(Zoom * Math.Pow(WheelStep, Math.Clamp(delta, -3, 3)), 1, MaxZoom);
        if (target < 1.05) target = 1;
        if (target == Zoom) return false;
        var before = Destination(Bounds.Size, image, Zoom, _center);
        var point = new Point((at.X - before.X) / before.Width, (at.Y - before.Y) / before.Height);
        var after = Destination(Bounds.Size, image, target, _center);
        _center = Clamp(Bounds.Size, after.Size, new Point(
            point.X - (at.X - Bounds.Width / 2) / after.Width,
            point.Y - (at.Y - Bounds.Height / 2) / after.Height));
        Zoom = target;
        InvalidateVisual();
        return true;
    }

    /// <summary>Arrasta a imagem aproximada.</summary>
    public void PanBy(Vector delta)
    {
        if (!IsZoomed || !TryImageSize(out var image)) return;
        var size = Destination(Bounds.Size, image, Zoom, _center).Size;
        _center = Clamp(Bounds.Size, size, new Point(_center.X - delta.X / size.Width, _center.Y - delta.Y / size.Height));
        InvalidateVisual();
    }

    private bool TryImageSize(out Size size)
    {
        size = Source?.Size ?? default;
        return size.Width > 0 && size.Height > 0 && Bounds.Width > 0 && Bounds.Height > 0;
    }

    /// <summary>Não deixa a imagem descolar da borda; no lado em que ela cabe inteira, fica no meio.</summary>
    internal static Point Clamp(Size view, Size image, Point center)
    {
        static double One(double view, double image, double value) =>
            image <= view ? 0.5 : Math.Clamp(value, view / 2 / image, 1 - view / 2 / image);
        return new Point(One(view.Width, image.Width, center.X), One(view.Height, image.Height, center.Y));
    }

    internal static Rect Destination(Size view, Size image, double zoom, Point center)
    {
        var scale = Math.Min(view.Width / image.Width, view.Height / image.Height) * zoom;
        var size = new Size(image.Width * scale, image.Height * scale);
        center = Clamp(view, size, center);
        return new Rect(view.Width / 2 - center.X * size.Width, view.Height / 2 - center.Y * size.Height, size.Width, size.Height);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Source is not { } source || !TryImageSize(out var image)) return;
        context.DrawImage(source, new Rect(image), Destination(Bounds.Size, image, Zoom, _center));
    }
}
