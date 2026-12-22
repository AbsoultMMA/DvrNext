using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using DvrNext.App.ViewModels;

namespace DvrNext.App.Views;

public partial class LiveTileView : UserControl
{
    public LiveTileView() => InitializeComponent();

    private MainWindowViewModel? Owner => TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot) return;
        var owner = Owner;
        if (owner is null) return;
        (sender as Control)?.Focus();
        owner.SelectSlot(slot.Index);
        if (e.ClickCount == 2) owner.ToggleExpandCommand.Execute(null);
        e.Handled = true;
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
