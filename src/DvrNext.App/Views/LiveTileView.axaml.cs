using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using DvrNext.App.ViewModels;

namespace DvrNext.App.Views;

public partial class LiveTileView : UserControl
{
    private const double DragThreshold = 8;
    private int _dragIndex = -1;
    private Point _dragStart;
    private bool _dragging;

    public LiveTileView() => InitializeComponent();

    private MainWindowViewModel? Owner => TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot) return;
        var owner = Owner;
        if (owner is null) return;
        var control = sender as Control;
        control?.Focus();
        owner.SelectSlot(slot.Index);
        if (e.ClickCount == 2)
        {
            owner.ToggleExpandCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (control is not null && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed
            && owner.LayoutSize > 1 && !owner.TileExpanded)
        {
            _dragIndex = slot.Index;
            _dragging = false;
            _dragStart = e.GetPosition(this.GetVisualParent() as Visual ?? this);
            e.Pointer.Capture(control);
        }
        e.Handled = true;
    }

    private void OnTilePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragIndex < 0 || sender is not Control tile) return;
        if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed)
        {
            EndDrag(e.Pointer);
            return;
        }
        var position = e.GetPosition(this.GetVisualParent() as Visual ?? this);
        var delta = position - _dragStart;
        if (!_dragging)
        {
            if (delta.X * delta.X + delta.Y * delta.Y < DragThreshold * DragThreshold) return;
            _dragging = true;
            Opacity = 0.65;
        }
        e.Handled = true;
    }

    private void OnTilePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragIndex < 0) return;
        var from = _dragIndex;
        var wasDragging = _dragging;
        EndDrag(e.Pointer);
        if (!wasDragging) return;
        var target = FindSlotAt(e.GetPosition(this.GetVisualParent() as Visual ?? this));
        var owner = Owner;
        if (owner is null || target < 0 || target == from) return;
        owner.SwapSlots(from, target);
        e.Handled = true;
    }

    private void OnTileCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndDrag(null);

    private void EndDrag(IPointer? pointer)
    {
        if (_dragIndex < 0) return;
        _dragIndex = -1;
        _dragging = false;
        Opacity = 1;
        pointer?.Capture(null);
    }

    private int FindSlotAt(Point position)
    {
        if (this.GetVisualParent() is not Panel panel) return -1;
        foreach (var child in panel.Children)
        {
            if (child is not Control { DataContext: LiveSlotViewModel slot } control || !slot.IsVisible) continue;
            if (control.Bounds.Contains(position)) return slot.Index;
        }
        return -1;
    }

    private void OnClosePressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot) return;
        var owner = Owner;
        if (owner is null) return;
        owner.CloseSlot(slot.Index);
        e.Handled = true;
    }

    private void OnTileKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot) return;
        var owner = Owner;
        if (owner is null) return;
        if (e.Key is Key.Enter or Key.Space)
        {
            owner.SelectSlot(slot.Index);
            if (e.Key == Key.Enter) owner.ToggleExpandCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
        var visible = owner.Slots.Where(s => s.IsVisible).Select(s => s.Index).ToList();
        var position = visible.IndexOf(slot.Index);
        if (position < 0) return;
        var targetPosition = e.Key is Key.Left or Key.Up ? position - 1 : position + 1;
        if (targetPosition < 0 || targetPosition >= visible.Count) return;
        var target = visible[targetPosition];
        owner.SelectSlot(target);
        if (this.GetVisualParent() is Panel panel && target < panel.Children.Count && panel.Children[target] is Control targetControl)
            targetControl.Focus();
        e.Handled = true;
    }
}
