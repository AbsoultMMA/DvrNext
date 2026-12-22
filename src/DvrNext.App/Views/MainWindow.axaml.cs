using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DvrNext.App.Controls;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.App.Views;

public partial class MainWindow : Window
{
    private DispatcherTimer? _timer;
    private MainWindowViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        for (var i = 0; i < Layouts.Capacity; i++) Mosaic.Children.Add(new LiveTileView());
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        Closed += (_, _) => StopTimer();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        _vm = DataContext as MainWindowViewModel;
        if (_vm is null) return;
        for (var i = 0; i < Mosaic.Children.Count && i < _vm.Slots.Count; i++) Mosaic.Children[i].DataContext = _vm.Slots[i];
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        StopTimer();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += OnTimerTick;
        _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _timer = null;
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var vm = _vm;
        if (vm is null) return;
        foreach (var slot in vm.Slots) if (slot.IsVisible) slot.PullFrame();
        if (vm.IsPlaybackPage) vm.Playback.PullFrame();
        foreach (var surface in this.GetVisualDescendants().OfType<VideoSurface>())
            if (surface.IsEffectivelyVisible) surface.InvalidateVisual();
    }

    private void OnLayoutBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is not null) _vm.IsLayoutChooserOpen = false;
        e.Handled = true;
    }

    private void OnSidebarDevicePressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || _vm is null) return;
        if ((sender as Control)?.DataContext is DeviceRowViewModel row)
        {
            _vm.OnSidebarDeviceClicked(row);
            e.Handled = true;
        }
    }

    private void OnSidebarChevronPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || _vm is null) return;
        if ((sender as Control)?.DataContext is DeviceRowViewModel row)
        {
            _vm.OnSidebarChevronClicked(row);
            e.Handled = true;
        }
    }

    private void OnSidebarChannelPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || _vm is null) return;
        if (sender is not Control control || control.DataContext is not SidebarChannelViewModel channel) return;
        DeviceRowViewModel? row = null;
        foreach (var ancestor in control.GetVisualAncestors())
        {
            if (ancestor is Control ancestorControl && ancestorControl.DataContext is DeviceRowViewModel candidate) { row = candidate; break; }
        }
        if (row is null) return;
        _vm.OnSidebarChannelClicked(row, channel);
        e.Handled = true;
    }

    private void OnDeviceRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null) return;
        if ((sender as Control)?.DataContext is not DeviceRowViewModel row) return;
        if (e.ClickCount == 2) _vm.OnDeviceRowDoubleClicked(row);
        else _vm.OnDeviceRowClicked(row);
        e.Handled = true;
    }

    private void OnTimelineSeek(double fraction) => _vm?.Playback.Seek(fraction);

    private void OnTimelineSlotSelected(int slot) => _vm?.Playback.SelectTimelineSlot(slot);
}
