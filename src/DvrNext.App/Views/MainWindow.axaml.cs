using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.ComponentModel;
using FluentAvalonia.UI.Controls;
using DvrNext.App.Controls;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.App.Views;

public partial class MainWindow : Window
{
    private DispatcherTimer? _timer;
    private MainWindowViewModel? _vm;
    private bool _syncingNav;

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
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = DataContext as MainWindowViewModel;
        if (_vm is null) return;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        for (var i = 0; i < Mosaic.Children.Count && i < _vm.Slots.Count; i++) Mosaic.Children[i].DataContext = _vm.Slots[i];
        SyncNavigationSelection();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsViewPage) or nameof(MainWindowViewModel.IsPlaybackPage)
            or nameof(MainWindowViewModel.IsDevicesPage) or nameof(MainWindowViewModel.IsOptionsPage))
            SyncNavigationSelection();
    }

    private void SyncNavigationSelection()
    {
        if (_vm is null) return;
        var target = _vm.IsPlaybackPage ? NavPlayback : _vm.IsDevicesPage ? NavDevices : _vm.IsOptionsPage ? NavOptions : NavView;
        if (ReferenceEquals(Navigation.SelectedItem, target)) return;
        _syncingNav = true;
        try { Navigation.SelectedItem = target; }
        finally { _syncingNav = false; }
    }

    private void OnNavigationSelectionChanged(object? sender, FANavigationViewSelectionChangedEventArgs args)
    {
        if (_vm is null || _syncingNav) return;
        var item = args.SelectedItemContainer as FANavigationViewItem ?? args.SelectedItem as FANavigationViewItem;
        switch (item?.Tag as string)
        {
            case "view": if (!_vm.IsViewPage) _vm.ShowViewCommand.Execute(null); break;
            case "playback": if (!_vm.IsPlaybackPage) _vm.ShowPlaybackCommand.Execute(null); break;
            case "devices": if (!_vm.IsDevicesPage) _vm.ShowDevicesCommand.Execute(null); break;
            case "options": if (!_vm.IsOptionsPage) _vm.ShowOptionsCommand.Execute(null); break;
        }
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
