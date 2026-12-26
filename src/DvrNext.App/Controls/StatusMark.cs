using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DvrNext.App.Controls;

public enum MarkKind { Off, Busy, Ok, Error }

/// <summary>Situação em cor e desenho: anel vazio, três pontos, visto ou X. Quem não distingue verde de vermelho lê pelo desenho.</summary>
public sealed class StatusMark : Control
{
    private const double Side = 14;
    private static readonly Geometry Check = Geometry.Parse("M4,7.3 L6.2,9.5 L10.2,4.9");
    private static readonly Geometry Cross = Geometry.Parse("M4.8,4.8 L9.2,9.2 M9.2,4.8 L4.8,9.2");

    public static readonly StyledProperty<MarkKind> KindProperty = AvaloniaProperty.Register<StatusMark, MarkKind>(nameof(Kind));
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<StatusMark, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<IBrush?> SymbolProperty = AvaloniaProperty.Register<StatusMark, IBrush?>(nameof(Symbol));

    static StatusMark() => AffectsRender<StatusMark>(KindProperty, FillProperty, SymbolProperty);

    public MarkKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public IBrush? Symbol { get => GetValue(SymbolProperty); set => SetValue(SymbolProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Side, Side);

    public override void Render(DrawingContext context)
    {
        if (Fill is not { } fill) return;
        var center = new Point(Side / 2, Side / 2);
        if (Kind == MarkKind.Off) { context.DrawEllipse(null, new Pen(fill, 1.5), center, 4.25, 4.25); return; }
        context.DrawEllipse(fill, null, center, Side / 2, Side / 2);
        if (Symbol is not { } symbol) return;
        if (Kind == MarkKind.Busy)
        {
            for (var i = -1; i <= 1; i++) context.DrawEllipse(symbol, null, center + new Point(i * 3.2, 0), 1.1, 1.1);
            return;
        }
        context.DrawGeometry(null, new Pen(symbol, 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Kind == MarkKind.Ok ? Check : Cross);
    }
}
