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
    private readonly DispatcherTimer _tvHintTimer;
    private readonly DispatcherTimer _tvCursorTimer;
    private readonly Cursor _arrowCursor = new(StandardCursorType.Arrow);
    private readonly Cursor _hiddenCursor = new(StandardCursorType.None);
    private WindowState _stateBeforeTv = WindowState.Normal;
    private bool _opened;
    private bool _inTvLayout;
    private FANavigationViewPaneDisplayMode _paneDisplayBeforeTv = FANavigationViewPaneDisplayMode.Auto;
    private bool _paneOpenBeforeTv = true;
    private MainWindowViewModel? _vm;
    private bool _syncingNav;
    private DeviceRowViewModel? _sidebarDragRow;
    private SidebarChannelViewModel? _sidebarDragChannel;
    private Control? _sidebarDragControl;
    private IPointer? _sidebarDragPointer;
    private Point _sidebarDragStart;
    private bool _sidebarDragging;
    private ColumnDefinition PaneColumn => ContentRoot.ColumnDefinitions[0];
    private ColumnDefinition PaneSplitterColumn => ContentRoot.ColumnDefinitions[1];

    public MainWindow()
    {
        InitializeComponent();
        for (var i = 0; i < Layouts.Capacity; i++) Mosaic.Children.Add(new LiveTileView());
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnWindowPointerMoved, RoutingStrategies.Tunnel);
        Navigation.DisplayModeChanged += (_, args) => UpdatePaneHeader(args.DisplayMode);
        PaneSplitter.DragCompleted += OnPaneSplitterDragCompleted;
        _tvHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _tvHintTimer.Tick += (_, _) => { _tvHintTimer.Stop(); if (_vm?.IsTvMode == true) TvHint.IsVisible = false; };
        _tvCursorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _tvCursorTimer.Tick += (_, _) => { _tvCursorTimer.Stop(); if (_vm?.IsTvMode == true) Cursor = _hiddenCursor; };
        Closed += (_, _) => { StopTimer(); _tvHintTimer.Stop(); _tvCursorTimer.Stop(); };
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
        ApplyTvMode();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsViewPage) or nameof(MainWindowViewModel.IsPlaybackPage)
            or nameof(MainWindowViewModel.IsDevicesPage) or nameof(MainWindowViewModel.IsOptionsPage))
            SyncNavigationSelection();
        if (e.PropertyName == nameof(MainWindowViewModel.PanelWidth)) ApplyPanelWidth();
        if (e.PropertyName == nameof(MainWindowViewModel.IsPanelVisible)) ApplyPanelVisibility();
        if (e.PropertyName == nameof(MainWindowViewModel.IsTvMode)) ApplyTvMode();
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
        _opened = true;
        StopTimer();
        UpdatePaneHeader(Navigation.DisplayMode);
        ApplyTvMode(forceFullScreen: true);
        _vm?.SetWindowMinimized(WindowState == WindowState.Minimized);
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
        // Só as superfícies com quadro novo são redesenhadas; fora da Visualização ou minimizado, nada é copiado.
        if (vm.ShouldDrawLive)
        {
            for (var i = 0; i < vm.Slots.Count && i < Mosaic.Children.Count; i++)
                if (vm.Slots[i].IsVisible && vm.Slots[i].PullFrame()) ((LiveTileView)Mosaic.Children[i]).InvalidateVideo();
            vm.UpdateLiveSummary();
        }
        if (vm.IsPlaybackPage && vm.Playback.PullFrame()) PlaybackSurface.InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty) _vm?.SetWindowMinimized(WindowState == WindowState.Minimized);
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
        if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        var row = FindDeviceRow(control);
        if (row is null) return;
        EndSidebarDrag();
        _sidebarDragRow = row;
        _sidebarDragChannel = channel;
        _sidebarDragControl = control;
        _sidebarDragPointer = e.Pointer;
        _sidebarDragStart = e.GetPosition(this);
        _sidebarDragging = false;
        control.Focus();
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    internal static bool ChannelDragExceeded(Point start, Point current)
    {
        var dx = current.X - start.X;
        var dy = current.Y - start.Y;
        return dx * dx + dy * dy >= 8 * 8;
    }

    private static DeviceRowViewModel? FindDeviceRow(Control control)
    {
        foreach (var ancestor in control.GetVisualAncestors())
            if (ancestor is Control ancestorControl && ancestorControl.DataContext is DeviceRowViewModel candidate) return candidate;
        return null;
    }

    private void OnSidebarChannelPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_vm is null || _sidebarDragControl is null || !ReferenceEquals(sender, _sidebarDragControl)) return;
        if (!e.GetCurrentPoint(_sidebarDragControl).Properties.IsLeftButtonPressed) { EndSidebarDrag(); return; }
        if (!_sidebarDragging && !ChannelDragExceeded(_sidebarDragStart, e.GetPosition(this))) return;
        _sidebarDragging = true;
        var target = _vm.IsViewPage ? FindDropTarget(e.GetPosition(Mosaic)) : -1;
        SetDropTarget(target);
        e.Handled = true;
    }

    private void OnSidebarChannelPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_sidebarDragControl is null || !ReferenceEquals(sender, _sidebarDragControl)) return;
        var row = _sidebarDragRow;
        var channel = _sidebarDragChannel;
        var wasDragging = _sidebarDragging;
        var target = wasDragging && _vm?.IsViewPage == true ? FindDropTarget(e.GetPosition(Mosaic)) : -1;
        EndSidebarDrag();
        if (_vm is null || row is null || channel is null) return;
        if (wasDragging)
        {
            if (target >= 0) _vm.DropSidebarChannel(row, channel, target);
        }
        else _vm.OnSidebarChannelClicked(row, channel);
        e.Handled = true;
    }

    private void OnSidebarChannelCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_sidebarDragControl is not null && ReferenceEquals(sender, _sidebarDragControl)) EndSidebarDrag();
    }

    private int FindDropTarget(Point position)
    {
        if (_vm is null) return -1;
        for (var i = 0; i < Mosaic.Children.Count && i < _vm.Slots.Count; i++)
        {
            if (Mosaic.Children[i] is Control control && _vm.Slots[i].IsVisible && control.Bounds.Contains(position)) return i;
        }
        return -1;
    }

    private void SetDropTarget(int index)
    {
        if (_vm is null) return;
        for (var i = 0; i < _vm.Slots.Count; i++) _vm.Slots[i].IsDropTarget = i == index;
    }

    private void EndSidebarDrag()
    {
        var pointer = _sidebarDragPointer;
        _sidebarDragRow = null;
        _sidebarDragChannel = null;
        _sidebarDragControl = null;
        _sidebarDragPointer = null;
        _sidebarDragging = false;
        SetDropTarget(-1);
        pointer?.Capture(null);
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
        if (e.Key == Key.Escape && _sidebarDragControl is not null) { EndSidebarDrag(); e.Handled = true; return; }
        if (e.Key == Key.F11) { _vm.ToggleTvModeCommand.Execute(null); e.Handled = true; return; }
        if (e.Key == Key.Escape && _vm.HandleEscape()) { e.Handled = true; return; }
        if (e.Key == Key.S && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == 0
            && !_vm.HasOpenDialog && !IsTextEntry(e.Source as IInputElement) && !IsTextEntry(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement())
            && _vm.HandlePhotoShortcut())
        { e.Handled = true; return; }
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
        var visible = _vm.IsPanelVisible && !_vm.IsTvMode;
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
        if (_vm is null || !_vm.IsPanelVisible || _vm.IsTvMode) return;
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

    private void ApplyTvMode(bool forceFullScreen = false)
    {
        if (_vm is null) return;
        if (_vm.IsTvMode)
        {
            if (_opened && (forceFullScreen || WindowState != WindowState.FullScreen))
            {
                _stateBeforeTv = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
                WindowState = WindowState.FullScreen;
            }
            if (!_inTvLayout)
            {
                _paneDisplayBeforeTv = Navigation.PaneDisplayMode;
                _paneOpenBeforeTv = Navigation.IsPaneOpen;
                Navigation.PaneDisplayMode = FANavigationViewPaneDisplayMode.LeftMinimal;
                Navigation.IsPaneOpen = false;
                _inTvLayout = true;
            }
            ApplyPanelVisibility();
            ShowTvHint();
            ResetTvCursor();
        }
        else
        {
            if (WindowState == WindowState.FullScreen)
                WindowState = _stateBeforeTv;
            if (_inTvLayout)
            {
                Navigation.PaneDisplayMode = _paneDisplayBeforeTv;
                Navigation.IsPaneOpen = _paneOpenBeforeTv;
                _inTvLayout = false;
            }
            _tvHintTimer.Stop();
            _tvCursorTimer.Stop();
            TvHint.IsVisible = false;
            Cursor = _arrowCursor;
            ApplyPanelVisibility();
        }
        UpdateLayoutChooserPosition();
    }

    private void ShowTvHint()
    {
        if (_vm?.IsTvMode != true) return;
        TvHint.IsVisible = true;
        _tvHintTimer.Stop();
        _tvHintTimer.Start();
    }

    private void ResetTvCursor()
    {
        if (_vm?.IsTvMode != true) return;
        Cursor = _arrowCursor;
        _tvCursorTimer.Stop();
        _tvCursorTimer.Start();
    }

    private void OnWindowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_vm?.IsTvMode != true) return;
        ShowTvHint();
        ResetTvCursor();
    }

    private static bool IsTextEntry(IInputElement? element)
    {
        if (element is not Visual visual) return false;
        if (visual is TextBox or ComboBox) return true;
        return visual.GetVisualAncestors().Any(ancestor => ancestor is TextBox or ComboBox);
    }
}
