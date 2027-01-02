using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.ComponentModel;
using DvrNext.App.Controls;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.App.Views;

public partial class MainWindow : Window
{
    private const double MinPanelWidth = 160;
    private const double MaxPanelWidth = 460;
    private const double SplitterWidth = 4;
    private FrameScheduler? _frameScheduler;
    private readonly DispatcherTimer _tvHintTimer;
    private readonly DispatcherTimer _tvCursorTimer;
    private readonly Cursor _arrowCursor = new(StandardCursorType.Arrow);
    private readonly Cursor _hiddenCursor = new(StandardCursorType.None);
    private WindowState _stateBeforeTv = WindowState.Normal;
    private bool _opened;
    private long _loadCheckedAt;
    private SecondScreenWindow? _second;
    private MainWindowViewModel? _vm;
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
        SetupFadeTransitions();
        SetupKeyboard();
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        Mosaic.SizeChanged += (_, e) => ReportLiveArea(e.NewSize);
        ScalingChanged += (_, _) => ReportLiveArea(Mosaic.Bounds.Size);
        Renderer.Detected += (name, convertsColors) => _vm?.SetRenderer(name, convertsColors);
        LiveToolbar.SizeChanged += (_, _) => FitToolbar();
        Activated += (_, _) => ApplyBackdrop();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnWindowPointerMoved, RoutingStrategies.Tunnel);
        PaneSplitter.DragCompleted += OnPaneSplitterDragCompleted;
        NavView.ItemInvoked += OnNavItemInvoked;
        NavView.PropertyChanged += OnNavPanePropertyChanged;
        SizeChanged += (_, _) => UpdatePaneInset();
        _tvHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _tvHintTimer.Tick += (_, _) => { _tvHintTimer.Stop(); if (_vm?.IsTvMode == true) TvHint.IsVisible = false; };
        _tvCursorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _tvCursorTimer.Tick += (_, _) => { _tvCursorTimer.Stop(); if (_vm?.IsTvMode == true) Cursor = _hiddenCursor; };
        Closed += (_, _) => { Screens.Changed -= OnScreensChanged; CloseSecondScreen(); StopFrameScheduler(); _tvHintTimer.Stop(); _tvCursorTimer.Stop(); };
    }

    /// <summary>
    /// Transições de opacidade aplicadas por código: páginas e diálogos surgem com um fade curto em vez de piscar.
    /// (As transições declaradas em Style.Setter não são aceitas pelo compilador XAML do Avalonia.)
    /// </summary>
    private void SetupFadeTransitions()
    {
        var duration = TimeSpan.FromMilliseconds(180);
        foreach (var control in new Animatable[] { ContentRoot, LayoutChooserDialog, ViewsDialog, DeleteDialogBox, PhotoToast })
        {
            control.Transitions = new Transitions
            {
                new DoubleTransition { Property = Visual.OpacityProperty, Duration = duration },
            };
        }
    }

    private static void PlayFadeIn(Visual control)
    {
        control.Opacity = 0;
        Dispatcher.UIThread.Post(() => control.Opacity = 1, DispatcherPriority.Background);
    }

    private void OnNavItemInvoked(object? sender, FluentAvalonia.UI.Controls.FANavigationViewItemInvokedEventArgs e)
    {
        // Selection is handled by SelectedItem binding; this is a no-op placeholder.
    }

    private void OnNavPanePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property.Name is "IsPaneOpen" or "PaneDisplayMode" or "OpenPaneLength" or "CompactPaneLength")
            UpdatePaneInset();
    }

    /// <summary>
    /// O FANavigationView em modo compacto desenha a gaveta aberta POR CIMA do conteúdo, cobrindo o painel lateral,
    /// a barra de status e o botão Gravar. Empurramos o conteúdo pela largura excedente (OpenPaneLength - CompactPaneLength)
    /// enquanto a gaveta está aberta; em janela estreita ou no modo TV ela volta a sobrepor.
    /// </summary>
    private void UpdatePaneInset()
    {
        var overflow = NavView.IsPaneOpen ? Math.Max(0, NavView.OpenPaneLength - NavView.CompactPaneLength) : 0;
        if (_vm?.IsTvMode == true || Bounds.Width < 1000) overflow = 0;
        var want = new Thickness(overflow, 0, 0, 0);
        if (ContentRoot.Margin != want) ContentRoot.Margin = want;
    }

    /// <summary>
    /// Com o Mica do Windows 11 ativo, a janela fica transparente e o sistema pinta o fundo. Sem ele (Windows 10, Linux ou
    /// "Efeitos de transparência" desligado), o app desenha um tom parecido.
    /// </summary>
    private void ApplyBackdrop()
    {
        if (_vm?.IsTvMode == true) Background = Brushes.Black;
        else if (ActualTransparencyLevel == WindowTransparencyLevel.Mica && WindowsTransparency.IsEnabled()) Background = Brushes.Transparent;
        else this[!BackgroundProperty] = new DynamicResourceExtension("DvrMicaBrush");
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) { _vm.PropertyChanged -= OnViewModelPropertyChanged; _vm.Devices.CollectionChanged -= OnDevicesChanged; }
        _vm = DataContext as MainWindowViewModel;
        if (_vm is null) return;
        EnsureTiles(_vm.LayoutSize);
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Devices.CollectionChanged += OnDevicesChanged;
        for (var i = 0; i < Mosaic.Children.Count && i < _vm.Slots.Count; i++) Mosaic.Children[i].DataContext = _vm.Slots[i];
        ApplyPanelVisibility();
        ApplyPanelWidth();
        ApplyTvMode();
        ReportLiveArea(Mosaic.Bounds.Size);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.PanelWidth)) ApplyPanelWidth();
        if (e.PropertyName is nameof(MainWindowViewModel.IsPanelVisible) or nameof(MainWindowViewModel.Page)) ApplyPanelVisibility();
        if (e.PropertyName == nameof(MainWindowViewModel.IsTvMode)) ApplyTvMode();
        if (e.PropertyName == nameof(MainWindowViewModel.IsSecondScreenOpen)) ApplySecondScreen();
        if (e.PropertyName == nameof(MainWindowViewModel.LayoutSize)) { EnsureTiles(_vm?.LayoutSize ?? 0); _second?.SyncTiles(); }
        if (e.PropertyName == nameof(MainWindowViewModel.HasSecondScreen)) FitToolbar();
        if (_vm is null) return;
        if (e.PropertyName == nameof(MainWindowViewModel.Page) && _opened) PlayFadeIn(ContentRoot);
        if (e.PropertyName == nameof(MainWindowViewModel.IsLayoutChooserOpen) && _vm.IsLayoutChooserOpen) PlayFadeIn(LayoutChooserDialog);
        if (e.PropertyName == nameof(MainWindowViewModel.IsViewsOpen) && _vm.IsViewsOpen) PlayFadeIn(ViewsDialog);
        if (e.PropertyName == nameof(MainWindowViewModel.DeleteDialogOpen) && _vm.DeleteDialogOpen) PlayFadeIn(DeleteDialogBox);
        if (e.PropertyName == nameof(MainWindowViewModel.IsPhotoMessageVisible) && _vm.IsPhotoMessageVisible) PlayFadeIn(PhotoToast);
    }

    /// <summary>Cria só as posições do formato em uso: as demais nunca aparecem com 4 câmeras e custavam até ~1,4 s ao abrir.</summary>
    private void EnsureTiles(int count)
    {
        if (_vm is null) return;
        var limit = Math.Clamp(count, 1, Math.Min(Layouts.Capacity, _vm.Slots.Count));
        while (Mosaic.Children.Count < limit)
            Mosaic.Children.Add(new LiveTileView { DataContext = _vm.Slots[Mosaic.Children.Count] });
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        _opened = true;
        StopFrameScheduler();
        ApplyTvMode(forceFullScreen: true);
        Screens.Changed -= OnScreensChanged;
        Screens.Changed += OnScreensChanged;
        _vm?.SetScreenCount(Screens.ScreenCount);
        _vm?.SetWindowMinimized(WindowState == WindowState.Minimized);
        _frameScheduler = new FrameScheduler(OnFrameTick, maxFps: 60);
        _frameScheduler.Start();
    }

    /// <summary>Com a janela estreita, tira os textos que o ícone e a dica já explicam, para nenhum botão ficar cortado.</summary>
    private void FitToolbar()
    {
        var narrow = LiveToolbar.Bounds.Width < (_vm?.HasSecondScreen == true ? 850 : 740);
        LayoutLabel.IsVisible = !narrow;
        FullScreenLabel.IsVisible = !narrow;
        SecondScreenLabel.Text = narrow ? "2ª tela" : "Segunda tela";
        // Embaixo, sobra lugar para o nome da câmera e a dica.
        PhotoLabel.IsVisible = RecordingsLabel.IsVisible = CloseLabel.IsVisible = LiveToolbar.Bounds.Width >= 740;
        // Estreita, a barra técnica ocupa duas linhas com uma câmera aberta: o lugar fica reservado para o vídeo não mudar de tamanho.
        StatusRow.MinHeight = StatusRow.Bounds.Width < 1080 ? 64 : 32;
    }

    // ---------- Segundo monitor ----------

    private void OnScreensChanged(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        // O monitor pode ter mudado de lugar ou de resolução: reabre no lugar certo.
        CloseSecondScreen();
        _vm.SetScreenCount(Screens.ScreenCount);
        ApplySecondScreen();
    }

    private void ApplySecondScreen()
    {
        if (_vm?.IsSecondScreenOpen != true || !_opened) { CloseSecondScreen(); return; }
        if (_second is not null) return;
        var mine = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        _second = new SecondScreenWindow { DataContext = _vm };
        _second.Open(Screens.All.FirstOrDefault(s => mine is null ? !s.IsPrimary : s.Bounds != mine.Bounds));
    }

    private void CloseSecondScreen()
    {
        var window = _second;
        _second = null;
        window?.CloseByApp();
    }

    private void ReportLiveArea(Size size) => _vm?.SetLiveArea(size.Width * RenderScaling, size.Height * RenderScaling);

    private void StopFrameScheduler()
    {
        _frameScheduler?.Dispose();
        _frameScheduler = null;
    }

    private void OnFrameTick()
    {
        var vm = _vm;
        if (vm is null) return;
        if (Environment.TickCount64 - _loadCheckedAt >= 5000) { _loadCheckedAt = Environment.TickCount64; vm.CheckLoad(); }
        // Só as superfícies com quadro novo são redesenhadas; fora da Visualização ou minimizado, nada é copiado.
        // O quadro é copiado uma vez só e serve às duas telas.
        var main = vm.ShouldDrawLive;
        if (main || _second is not null)
        {
            for (var i = 0; i < vm.Slots.Count && i < Mosaic.Children.Count; i++)
            {
                var here = main && vm.Slots[i].IsVisible;
                var there = _second is not null && i < vm.LayoutSize;
                if ((!here && !there) || !vm.Slots[i].PullFrame()) continue;
                if (here) ((LiveTileView)Mosaic.Children[i]).InvalidateVideo();
                if (there) _second!.InvalidateVideo(i);
            }
            if (main) vm.UpdateLiveSummary();
        }
        if (vm.IsPlaybackPage && vm.Playback.PullFrame()) PlaybackSurface.InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty) ApplyBackdrop();
        if (change.Property == WindowStateProperty && IsVisible) _vm?.SetWindowMinimized(WindowState == WindowState.Minimized);
    }

    private void OnLayoutBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is not null) _vm.IsLayoutChooserOpen = false;
        e.Handled = true;
    }

    /// <summary>O botão direito abre o menu; só o esquerdo abre a câmera.</summary>
    private static bool IsLeftPress(object? sender, PointerPressedEventArgs e) =>
        sender is Control control && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed;

    private void OnSidebarDevicePressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || _vm is null || !IsLeftPress(sender, e)) return;
        if ((sender as Control)?.DataContext is DeviceRowViewModel row)
        {
            (sender as Control)!.Focus();
            _vm.OnSidebarDeviceClicked(row);
            e.Handled = true;
        }
    }

    private void OnSidebarChevronPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || _vm is null || !IsLeftPress(sender, e)) return;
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
        if (KeepKeyInDialog(e)) return;
        if (e.Key == Key.F11 && !_vm.HasModalDialog) { _vm.ToggleTvModeCommand.Execute(null); e.Handled = true; return; }
        if (e.Key == Key.Escape && !_vm.HasOpenDialog && ResetZoom()) { e.Handled = true; return; }
        if (e.Key == Key.Escape && _vm.HandleEscape()) { e.Handled = true; return; }
        if (e.Key == Key.S && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == 0
            && !_vm.HasOpenDialog && !IsTextEntry(e.Source as IInputElement) && !IsTextEntry(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement())
            && _vm.HandlePhotoShortcut())
        { e.Handled = true; return; }
        if (e.Key == Key.F1 && !_vm.HasModalDialog) { _vm.OpenShortcutsCommand.Execute(null); e.Handled = true; return; }
        // Só Ctrl: no teclado brasileiro, AltGr chega como Ctrl+Alt e escreve ¹ ² ³.
        if (e.KeyModifiers != KeyModifiers.Control || _vm.HasOpenDialog) return;
        switch (e.Key) // na ordem do menu; a lista de F1 fica em Shortcuts.cs
        {
            case Key.D1 or Key.NumPad1: _vm.ShowViewCommand.Execute(null); e.Handled = true; break;
            case Key.D2 or Key.NumPad2: _vm.ShowPlaybackCommand.Execute(null); e.Handled = true; break;
            case Key.D3 or Key.NumPad3: _vm.ShowRecordingCommand.Execute(null); e.Handled = true; break;
            case Key.D4 or Key.NumPad4: _vm.ShowDevicesCommand.Execute(null); e.Handled = true; break;
            case Key.D5 or Key.NumPad5: _vm.ShowOptionsCommand.Execute(null); e.Handled = true; break;
        }
    }

    private void OnPaneSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (_vm is null) return;
        _vm.PanelWidth = Math.Clamp(PaneColumn.ActualWidth, MinPanelWidth, MaxPanelWidth);
    }

    private void ApplyPanelVisibility()
    {
        if (_vm is null) return;
        // Só o ao vivo e as gravações têm lista ao lado; as outras telas usam a largura toda.
        var visible = _vm.IsPanelVisible && !_vm.IsTvMode && (_vm.IsViewPage || _vm.IsPlaybackPage);
        SidePanel.IsVisible = visible;
        PaneSplitter.IsVisible = visible;
        PaneColumn.MinWidth = visible ? MinPanelWidth : 0;
        PaneColumn.MaxWidth = visible ? MaxPanelWidth : 0;
        PaneColumn.Width = visible ? new GridLength(Math.Clamp(_vm.PanelWidth, MinPanelWidth, MaxPanelWidth)) : new GridLength(0);
        PaneSplitterColumn.Width = visible ? new GridLength(SplitterWidth) : new GridLength(0);
    }

    private void ApplyPanelWidth()
    {
        if (_vm is null || !_vm.IsPanelVisible || _vm.IsTvMode) return;
        var width = Math.Clamp(_vm.PanelWidth, MinPanelWidth, MaxPanelWidth);
        if (Math.Abs(PaneColumn.Width.Value - width) < 0.5) return;
        PaneColumn.Width = new GridLength(width);
    }

    private void ApplyTvMode(bool forceFullScreen = false)
    {
        if (_vm is null) return;
        ApplyBackdrop();
        if (_vm.IsTvMode)
        {
            if (_opened && (forceFullScreen || WindowState != WindowState.FullScreen))
            {
                _stateBeforeTv = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
                WindowState = WindowState.FullScreen;
            }
            ApplyPanelVisibility();
            ShowTvHint();
            ResetTvCursor();
        }
        else
        {
            if (WindowState == WindowState.FullScreen)
                WindowState = _stateBeforeTv;
            _tvHintTimer.Stop();
            _tvCursorTimer.Stop();
            TvHint.IsVisible = false;
            Cursor = _arrowCursor;
            ApplyPanelVisibility();
        }
        UpdatePaneInset();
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

    private void OnViewsBackdropPressed(object? sender, PointerPressedEventArgs e) => _vm?.CloseViewsCommand.Execute(null);

    // ---------- Zoom digital ----------

    private Point? _playbackPanFrom;

    /// <summary>Esc desfaz primeiro o zoom do que está à vista.</summary>
    private bool ResetZoom()
    {
        if (_vm?.IsPlaybackPage == true)
        {
            if (!PlaybackSurface.IsZoomed) return false;
            PlaybackSurface.ResetZoom();
            return true;
        }
        if (_vm?.IsViewPage != true) return false;
        var any = false;
        foreach (var tile in Mosaic.Children.OfType<LiveTileView>()) if (tile.IsVisible) any |= tile.ResetZoom();
        return any;
    }

    private void OnPlaybackWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_vm?.Playback.IsPlaying != true) return;
        PlaybackSurface.ZoomByWheel(e.GetPosition(PlaybackSurface), e.Delta.Y);
        e.Handled = true;
    }

    private void OnPlaybackPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!PlaybackSurface.IsZoomed || sender is not Control area || !e.GetCurrentPoint(area).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) { PlaybackSurface.ResetZoom(); e.Handled = true; return; }
        _playbackPanFrom = e.GetPosition(area);
        e.Pointer.Capture(area);
        e.Handled = true;
    }

    private void OnPlaybackMoved(object? sender, PointerEventArgs e)
    {
        if (_playbackPanFrom is not { } from || sender is not Control area) return;
        var now = e.GetPosition(area);
        PlaybackSurface.PanBy(now - from);
        _playbackPanFrom = now;
    }

    private void OnPlaybackReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_playbackPanFrom is null) return;
        _playbackPanFrom = null;
        e.Pointer.Capture(null);
    }

    private void OnPlaybackCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _playbackPanFrom = null;

    private static bool IsTextEntry(IInputElement? element)
    {
        if (element is not Visual visual) return false;
        if (visual is TextBox or ComboBox) return true;
        return visual.GetVisualAncestors().Any(ancestor => ancestor is TextBox or ComboBox);
    }
}
