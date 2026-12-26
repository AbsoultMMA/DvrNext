using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DvrNext.Core;
using DvrNext.App.Controls;
using DvrNext.App.ViewModels;

namespace DvrNext.App.Views;

public partial class LiveTileView : UserControl
{
    private const double DragThreshold = 8;
    private int _dragIndex = -1;
    private Point _dragStart;
    private bool _dragging;
    private Point? _panFrom;

    public LiveTileView() : this(false) { }

    /// <param name="mirror">Cópia do segundo monitor: só mostra a imagem, sem seleção, menu ou zoom.</param>
    public LiveTileView(bool mirror)
    {
        InitializeComponent();
        if (mirror)
        {
            Tile.Classes.Add("mirror");
            Tile.ContextMenu = null;
            ZoomBadge.Opacity = 0;
            return;
        }
        Video.PropertyChanged += (_, e) =>
        {
            if (e.Property == VideoSurface.ZoomProperty && DataContext is LiveSlotViewModel slot) slot.Zoom = Video.Zoom;
        };
    }

    /// <summary>Volta a imagem ao tamanho normal; falso se não estava aproximada.</summary>
    public bool ResetZoom()
    {
        if (!Video.IsZoomed) return false;
        Video.ResetZoom();
        return true;
    }

    private void OnTileWheel(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel { IsPlaying: true }) return;
        Video.ZoomByWheel(e.GetPosition(Video), e.Delta.Y);
        e.Handled = true;
    }

    /// <summary>Redesenha só o vídeo deste tile: o bitmap é reutilizado, então a troca de conteúdo não avisa sozinha.</summary>
    public void InvalidateVideo() => Video.InvalidateVisual();

    private MainWindowViewModel? Owner => TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel;

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot) return;
        var owner = Owner;
        if (owner is null) return;
        var control = sender as Control;
        control?.Focus();
        owner.SelectSlot(slot.Index);
        if (control is not null && e.GetCurrentPoint(control).Properties.IsRightButtonPressed) return;
        if (control is not null && !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            if (ResetZoom()) { e.Handled = true; return; }
            owner.ToggleExpandCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (control is not null && Video.IsZoomed && slot.IsPlaying)
        {
            _panFrom = e.GetPosition(this);
            e.Pointer.Capture(control);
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
        if (_panFrom is { } from)
        {
            var now = e.GetPosition(this);
            Video.PanBy(now - from);
            _panFrom = now;
            e.Handled = true;
            return;
        }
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
        if (_panFrom is not null) { _panFrom = null; e.Pointer.Capture(null); e.Handled = true; return; }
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

    private void OnTileCaptureLost(object? sender, PointerCaptureLostEventArgs e) { _panFrom = null; EndDrag(null); }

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

    private void OnTileContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is LiveSlotViewModel slot) Owner?.SelectSlot(slot.Index);
    }

    private void OnTileMenuOpening(object? sender, CancelEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot || Owner is not { } owner) { e.Cancel = true; return; }
        var assigned = slot.IsAssigned;
        TileExpandItem.Header = owner.TileExpanded ? "Ver todas" : "Ampliar";
        TileExpandItem.IsEnabled = owner.TileExpanded || (assigned && owner.LayoutSize > 1);
        TilePhotoItem.IsEnabled = slot.CanSavePhoto;
        TileQualityItem.IsEnabled = assigned;
        var selected = owner.SlotQualityOverride(slot.Index);
        TileQualityGlobalItem.IsChecked = selected is null;
        TileQualitySdItem.IsChecked = selected == QualityMode.Sd;
        TileQualityHdItem.IsChecked = selected == QualityMode.Hd;
        TileQualityHdFullItem.IsChecked = selected == QualityMode.HdFull;
        TileReconnectItem.IsEnabled = assigned;
        TileRecordingItem.IsEnabled = assigned;
        TileCloseItem.IsEnabled = assigned;
        var camera = owner.SlotCamera(slot.Index);
        var manual = camera is { } m && owner.LocalRecording.IsManual(m.Device, m.Channel);
        var automatic = !manual && camera is { } a && owner.LocalRecording.IsAutomatic(a.Device, a.Channel);
        TileLocalRecordItem.Header = manual ? "Parar gravação manual" : automatic ? "Já grava no PC" : "Gravar no PC agora";
        TileLocalRecordItem.IsEnabled = assigned && camera is not null && !automatic;
    }

    private void OnTileMenuExpandClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot || Owner is not { } owner) return;
        owner.SelectSlot(slot.Index);
        owner.ToggleExpandCommand.Execute(null);
        e.Handled = true;
    }

    private async void OnTileMenuPhotoClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot || Owner is not { } owner) return;
        owner.SelectSlot(slot.Index);
        e.Handled = true;
        await owner.SaveLivePhotoAsync(slot.Index);
    }

    private void OnTileMenuQualityClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot || Owner is not { } owner) return;
        var quality = ReferenceEquals(sender, TileQualitySdItem) ? QualityMode.Sd
            : ReferenceEquals(sender, TileQualityHdItem) ? QualityMode.Hd
            : ReferenceEquals(sender, TileQualityHdFullItem) ? QualityMode.HdFull
            : (QualityMode?)null;
        owner.SetSlotQuality(slot.Index, quality);
        e.Handled = true;
    }

    private void OnTileMenuReconnectClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LiveSlotViewModel slot && Owner is { } owner) owner.ReconnectSlot(slot.Index);
        e.Handled = true;
    }

    private void OnTileMenuLocalRecordClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LiveSlotViewModel slot && Owner is { } owner && owner.SlotCamera(slot.Index) is { } camera)
            owner.LocalRecording.ToggleManual(camera.Device, camera.Channel);
        e.Handled = true;
    }

    private void OnTileMenuRecordingClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LiveSlotViewModel slot && Owner is { } owner) owner.OpenRecordingForSlot(slot.Index);
        e.Handled = true;
    }

    private void OnTileMenuCloseClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LiveSlotViewModel slot && Owner is { } owner) owner.CloseSlot(slot.Index);
        e.Handled = true;
    }

    private async void OnPhotoPressed(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot) return;
        var owner = Owner;
        if (owner is null) return;
        owner.SelectSlot(slot.Index);
        e.Handled = true;
        await owner.SaveLivePhotoAsync(slot.Index);
    }

    private void OnTileKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not LiveSlotViewModel slot) return;
        var owner = Owner;
        if (owner is null) return;
        if (e.Key == Key.Apps || (e.Key == Key.F10 && (e.KeyModifiers & KeyModifiers.Shift) != 0))
        {
            owner.SelectSlot(slot.Index);
            TileMenu.Open(sender as Control ?? this);
            e.Handled = true;
            return;
        }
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
