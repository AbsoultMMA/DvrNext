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
}
