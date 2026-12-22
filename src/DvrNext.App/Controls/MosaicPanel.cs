using Avalonia;
using Avalonia.Controls;
using DvrNext.Core;

namespace DvrNext.App.Controls;

/// <summary>Organiza os 64 tiles conforme os 18 padrões do SIMNeo ou uma grade personalizada, preservando posições ocultas.</summary>
public sealed class MosaicPanel : Panel
{
    public static readonly StyledProperty<int> PresetIndexProperty =
        AvaloniaProperty.Register<MosaicPanel, int>(nameof(PresetIndex), 1);

    public static readonly StyledProperty<bool> IsExpandedProperty =
        AvaloniaProperty.Register<MosaicPanel, bool>(nameof(IsExpanded));
    public static readonly StyledProperty<int> CustomColumnsProperty =
        AvaloniaProperty.Register<MosaicPanel, int>(nameof(CustomColumns), 3);
    public static readonly StyledProperty<int> CustomRowsProperty =
        AvaloniaProperty.Register<MosaicPanel, int>(nameof(CustomRows), 3);

    public int PresetIndex
    {
        get => GetValue(PresetIndexProperty);
        set => SetValue(PresetIndexProperty, value);
    }

    public bool IsExpanded
    {
        get => GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public int CustomColumns
    {
        get => GetValue(CustomColumnsProperty);
        set => SetValue(CustomColumnsProperty, value);
    }

    public int CustomRows
    {
        get => GetValue(CustomRowsProperty);
        set => SetValue(CustomRowsProperty, value);
    }

    static MosaicPanel()
    {
        AffectsMeasure<MosaicPanel>(PresetIndexProperty, IsExpandedProperty, CustomColumnsProperty, CustomRowsProperty);
        AffectsArrange<MosaicPanel>(PresetIndexProperty, IsExpandedProperty, CustomColumnsProperty, CustomRowsProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 1000 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? 600 : availableSize.Height;
        var constraint = new Size(Math.Max(0, width), Math.Max(0, height));
        var cells = Layouts.Rectangles(PresetIndex, CustomColumns, CustomRows);
        var index = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) { child.Measure(default); continue; }
            Size slot;
            if (IsExpanded) slot = constraint;
            else if (index < cells.Count)
            {
                var cell = cells[index];
                slot = new Size(cell.Width * constraint.Width, cell.Height * constraint.Height);
            }
            else slot = default;
            child.Measure(slot);
            index++;
        }
        return constraint;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cells = Layouts.Rectangles(PresetIndex, CustomColumns, CustomRows);
        var index = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible)
            {
                child.Arrange(new Rect());
                continue;
            }
            Rect rect;
            if (IsExpanded)
            {
                rect = new Rect(0, 0, finalSize.Width, finalSize.Height);
            }
            else if (index < cells.Count)
            {
                var cell = cells[index];
                rect = new Rect(cell.X * finalSize.Width, cell.Y * finalSize.Height, cell.Width * finalSize.Width, cell.Height * finalSize.Height);
            }
            else rect = new Rect();
            child.Arrange(rect);
            index++;
        }
        return finalSize;
    }
}
