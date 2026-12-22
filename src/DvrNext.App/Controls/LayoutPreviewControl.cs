using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using DvrNext.Core;

namespace DvrNext.App.Controls;

public sealed class LayoutPreviewControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<TileRect>?> CellsProperty =
        AvaloniaProperty.Register<LayoutPreviewControl, IReadOnlyList<TileRect>?>(nameof(Cells));
    public IReadOnlyList<TileRect>? Cells { get => GetValue(CellsProperty); set => SetValue(CellsProperty, value); }
    static LayoutPreviewControl() { AffectsRender<LayoutPreviewControl>(CellsProperty); }
    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#E5E7EB"));
    private static readonly IBrush CellBrush = new SolidColorBrush(Color.Parse("#64748B"));
    private static readonly IPen CellPen = new Pen(new SolidColorBrush(Color.Parse("#F8FAFC")), 0.8);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        context.FillRectangle(BackgroundBrush, bounds);
        if (Cells is null) return;
        foreach (var cell in Cells)
        {
            var rect = new Rect(cell.X * bounds.Width, cell.Y * bounds.Height, cell.Width * bounds.Width, cell.Height * bounds.Height);
            context.DrawRectangle(CellBrush, CellPen, rect);
        }
    }
}
