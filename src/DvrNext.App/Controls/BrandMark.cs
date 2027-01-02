using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DvrNext.App.Controls;

/// <summary>
/// Marca do DvrNext no tema Sparxie: cartolinha vinho, losangos vermelho/rosa e o trevo dourado da gargantilha.
/// Desenhada em vetor (grade 64×64) para não depender de bitmap e continuar nítida em qualquer escala de tela.
/// </summary>
public sealed class BrandMark : Control
{
    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<BrandMark, double>(nameof(Size), 32);

    private static readonly IBrush Wine = new SolidColorBrush(Color.Parse("#140A0C"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#E81E3A"));
    private static readonly IBrush Pink = new SolidColorBrush(Color.Parse("#FF6EC7"));
    private static readonly IBrush Gold = new SolidColorBrush(Color.Parse("#FFD700"));

    private static readonly Geometry OuterDiamond = StreamGeometry.Parse("M 32,10 L 56,32 L 32,54 L 8,32 Z");
    private static readonly Geometry InnerDiamond = StreamGeometry.Parse("M 32,17 L 47,32 L 32,47 L 17,32 Z");
    private static readonly Geometry CoreDiamond = StreamGeometry.Parse("M 32,22 L 42,32 L 32,42 L 22,32 Z");

    private static readonly (Point Center, double Angle, double RadiusX, double RadiusY)[] CloverLeaves =
    [
        (new Point(32, 27.4), -45, 2.4, 3.4),
        (new Point(36.6, 32), 45, 3.4, 2.4),
        (new Point(32, 36.6), 135, 2.4, 3.4),
        (new Point(27.4, 32), -135, 3.4, 2.4),
    ];

    static BrandMark()
    {
        AffectsRender<BrandMark>(SizeProperty);
        AffectsMeasure<BrandMark>(SizeProperty);
    }

    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override Size ArrangeOverride(Size finalSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        var scale = Size / 64;
        using var _ = context.PushTransform(Matrix.CreateScale(scale, scale));

        // Base: disco vinho + anel vermelho do vestido.
        context.DrawEllipse(Wine, null, new Point(32, 32), 30, 30);
        context.DrawEllipse(null, new Pen(Accent, 2.6), new Point(32, 32), 28.6, 28.6);

        // Naipes: losango maior (ouros), rosa (copas) e o menor (espadas).
        context.DrawGeometry(Accent, null, OuterDiamond);
        context.DrawGeometry(Pink, null, InnerDiamond);
        using (context.PushOpacity(0.86)) context.DrawGeometry(Accent, null, CoreDiamond);

        // Trevo de quatro folhas dourado no centro.
        foreach (var (center, angle, rx, ry) in CloverLeaves)
        {
            using (context.PushTransform(Matrix.CreateRotation(angle * Math.PI / 180, center)))
                context.DrawEllipse(Gold, null, center, rx, ry);
        }
        context.DrawEllipse(Gold, null, new Point(32, 32), 1.7, 1.7);
    }
}
