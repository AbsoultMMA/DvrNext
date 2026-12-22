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
    public LayoutPreviewControl()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        this.TryFindResource(key, out var value) && value is IBrush brush ? brush : new SolidColorBrush(fallback);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        context.FillRectangle(ResolveBrush("DvrPreviewBackgroundBrush", Color.Parse("#E5E7EB")), bounds);
        if (Cells is null) return;
        var cellBrush = ResolveBrush("DvrPreviewCellBrush", Color.Parse("#64748B"));
        var pen = new Pen(ResolveBrush("DvrPreviewCellBorderBrush", Color.Parse("#F8FAFC")), 0.8);
        foreach (var cell in Cells)
        {
            var rect = new Rect(cell.X * bounds.Width, cell.Y * bounds.Height, cell.Width * bounds.Width, cell.Height * bounds.Height);
            context.DrawRectangle(cellBrush, pen, rect);
        }
    }
}
