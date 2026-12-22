using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    private const double MinPanelWidth = 160;
    private const double MaxPanelWidth = 460;
    private const double SplitterWidth = 4;
    private DispatcherTimer? _timer;
    private MainWindowViewModel? _vm;
    private bool _syncingNav;
    private ColumnDefinition PaneColumn => ContentRoot.ColumnDefinitions[0];
    private ColumnDefinition PaneSplitterColumn => ContentRoot.ColumnDefinitions[1];

    public MainWindow()
    {
        InitializeComponent();
        for (var i = 0; i < Layouts.Capacity; i++) Mosaic.Children.Add(new LiveTileView());
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        Closed += (_, _) => StopTimer();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        Navigation.DisplayModeChanged += (_, args) => UpdatePaneHeader(args.DisplayMode);
        PaneSplitter.DragCompleted += OnPaneSplitterDragCompleted;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = DataContext as MainWindowViewModel;
        if (_vm is null) return;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        for (var i = 0; i < Mosaic.Children.Count && i < _vm.Slots.Count; i++) Mosaic.Children[i].DataContext = _vm.Slots[i];
        ApplyPanelVisibility();
        ApplyPanelWidth();
        SyncNavigationSelection();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsViewPage) or nameof(MainWindowViewModel.IsPlaybackPage)
            or nameof(MainWindowViewModel.IsDevicesPage) or nameof(MainWindowViewModel.IsOptionsPage))
            SyncNavigationSelection();
        if (e.PropertyName == nameof(MainWindowViewModel.PanelWidth)) ApplyPanelWidth();
        if (e.PropertyName == nameof(MainWindowViewModel.IsPanelVisible)) ApplyPanelVisibility();
        if (e.PropertyName == nameof(MainWindowViewModel.IsLayoutChooserOpen)) UpdateLayoutChooserPosition();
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
        UpdatePaneHeader(Navigation.DisplayMode);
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
        vm.UpdateLiveSummary();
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

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key == Key.Escape && _vm.HandleEscape()) { e.Handled = true; return; }
        if ((e.KeyModifiers & KeyModifiers.Control) == 0) return;
        switch (e.Key)
        {
            case Key.D1: _vm.ShowViewCommand.Execute(null); e.Handled = true; break;
            case Key.D2: _vm.ShowPlaybackCommand.Execute(null); e.Handled = true; break;
            case Key.D3: _vm.ShowDevicesCommand.Execute(null); e.Handled = true; break;
            case Key.D4: _vm.ShowOptionsCommand.Execute(null); e.Handled = true; break;
        }
    }

    private void UpdatePaneHeader(FANavigationViewDisplayMode mode)
    {
        var compact = mode == FANavigationViewDisplayMode.Compact;
        PaneHeaderText.IsVisible = !compact;
        PaneHeader.Padding = compact ? new Thickness(0, 20, 0, 14) : new Thickness(18, 20, 12, 14);
        PaneHeaderLogo.HorizontalAlignment = compact ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Left;
        PaneHeaderLogo.Width = compact ? 26 : 32;
        PaneHeaderLogo.Height = compact ? 26 : 32;
        UpdateLayoutChooserPosition();
    }

    private void OnPaneSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (_vm is null) return;
        _vm.PanelWidth = Math.Clamp(PaneColumn.ActualWidth, MinPanelWidth, MaxPanelWidth);
    }

    private void ApplyPanelVisibility()
    {
        if (_vm is null) return;
        var visible = _vm.IsPanelVisible;
        SidePanel.IsVisible = visible;
        PaneSplitter.IsVisible = visible;
        PaneColumn.MinWidth = visible ? MinPanelWidth : 0;
        PaneColumn.MaxWidth = visible ? MaxPanelWidth : 0;
        PaneColumn.Width = visible ? new GridLength(Math.Clamp(_vm.PanelWidth, MinPanelWidth, MaxPanelWidth)) : new GridLength(0);
        PaneSplitterColumn.Width = visible ? new GridLength(SplitterWidth) : new GridLength(0);
        UpdateLayoutChooserPosition();
    }

    private void ApplyPanelWidth()
    {
        if (_vm is null || !_vm.IsPanelVisible) return;
        var width = Math.Clamp(_vm.PanelWidth, MinPanelWidth, MaxPanelWidth);
        if (Math.Abs(PaneColumn.Width.Value - width) < 0.5) return;
        PaneColumn.Width = new GridLength(width);
    }

    /// <summary>Mantém o seletor de layouts ancorado ao canto inferior esquerdo da área de conteúdo.</summary>
    private void UpdateLayoutChooserPosition()
    {
        if (_vm is null || !_vm.IsLayoutChooserOpen) return;
        var contentX = ContentRoot.TranslatePoint(new Point(0, 0), this)?.X ?? 0;
        LayoutChooserDialog.Margin = new Thickness(Math.Max(12, contentX + 16), 0, 0, 92);
    }
}
