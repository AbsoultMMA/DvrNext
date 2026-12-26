using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace DvrNext.App.Controls;

/// <summary>Ícone de dois tons no estilo Fluent: contorno arredondado sobre uma área clara da mesma cor. Desenhado em uma grade de 24×24.</summary>
public sealed class FluentIcon : Control
{
    public static readonly StyledProperty<Geometry?> LineProperty = AvaloniaProperty.Register<FluentIcon, Geometry?>(nameof(Line));
    public static readonly StyledProperty<Geometry?> ShapeProperty = AvaloniaProperty.Register<FluentIcon, Geometry?>(nameof(Shape));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<FluentIcon, double>(nameof(Size), 18);
    public static readonly StyledProperty<double> ShapeOpacityProperty = AvaloniaProperty.Register<FluentIcon, double>(nameof(ShapeOpacity), 0.18);
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<FluentIcon>();

    static FluentIcon()
    {
        AffectsRender<FluentIcon>(LineProperty, ShapeProperty, ShapeOpacityProperty, ForegroundProperty, SizeProperty);
        AffectsMeasure<FluentIcon>(SizeProperty);
    }

    public Geometry? Line { get => GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public Geometry? Shape { get => GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public double ShapeOpacity { get => GetValue(ShapeOpacityProperty); set => SetValue(ShapeOpacityProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);
    protected override Size ArrangeOverride(Size finalSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        if (Foreground is not { } brush) return;
        var scale = Size / 24;
        using var _ = context.PushTransform(Matrix.CreateScale(scale, scale));
        if (Shape is { } shape) using (context.PushOpacity(ShapeOpacity)) context.DrawGeometry(brush, null, shape);
        // Traço de pelo menos 1,2 px, para o ícone pequeno não ficar apagado.
        if (Line is { } line) context.DrawGeometry(null, new Pen(brush, Math.Max(1.5, 1.2 / scale), lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
    }
}
