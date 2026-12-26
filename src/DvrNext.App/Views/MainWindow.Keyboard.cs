using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DvrNext.App.ViewModels;

namespace DvrNext.App.Views;

/// <summary>Teclado e botão direito: janelas que prendem o foco e a lista de câmeras.</summary>
public partial class MainWindow
{
    // ---------- Janelas abertas por cima do app ----------

    private Control[] _dialogs = [];
    private IInputElement? _focusBeforeDialog;

    private void SetupKeyboard()
    {
        _dialogs = [ExportVideoDialog, DeviceFormDialog, ImportZipDialog, TransferDialog, DeleteDialog, KeysDialog, RestoreDialog, LayoutChooser, ViewsPanel];
        foreach (var dialog in _dialogs)
        {
            KeyboardNavigation.SetTabNavigation(dialog, KeyboardNavigationMode.Cycle);
            dialog.PropertyChanged += OnDialogPropertyChanged;
        }
        SidebarList.AddHandler(KeyDownEvent, OnSidebarKeyDown);
        SidebarList.AddHandler(ContextRequestedEvent, OnSidebarContextRequested);
        SidebarList.AddHandler(PointerPressedEvent, (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) _rowMenu?.Hide(); }, RoutingStrategies.Tunnel);
        SidebarSearch.AddHandler(KeyDownEvent, OnSidebarSearchKeyDown, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, OnAnyGotFocus, handledEventsToo: true);
    }

    private Control? OpenDialog => _dialogs.FirstOrDefault(d => d.IsVisible);

    private void OnDialogPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || sender is not Control dialog) return;
        if (dialog.IsVisible)
        {
            if (!_dialogs.Any(d => d != dialog && d.IsVisible)) _focusBeforeDialog = FocusManager?.GetFocusedElement();
            Dispatcher.UIThread.Post(() => { if (dialog.IsVisible && !HasFocus(dialog)) FocusInto(dialog); }, DispatcherPriority.Loaded);
        }
        else if (OpenDialog is null)
        {
            var previous = _focusBeforeDialog;
            _focusBeforeDialog = null;
            if (previous is Visual { IsEffectivelyVisible: true } visual && ReferenceEquals(TopLevel.GetTopLevel(visual), this)) previous.Focus();
        }
    }

    /// <summary>O primeiro campo ou botão da janela; na de excluir, é o Cancelar.</summary>
    private static void FocusInto(Control dialog, NavigationMethod method = NavigationMethod.Unspecified) =>
        dialog.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(e => e.Focusable && e.IsEffectivelyEnabled && e.IsEffectivelyVisible && KeyboardNavigation.GetIsTabStop(e))?.Focus(method);

    private bool HasFocus(Control dialog)
    {
        if (FocusManager?.GetFocusedElement() is not Visual focused) return false;
        // Lista de opções aberta: fica numa janelinha própria do sistema.
        if (!ReferenceEquals(TopLevel.GetTopLevel(focused), this)) return true;
        return ReferenceEquals(focused, dialog) || dialog.IsVisualAncestorOf(focused) || (focused is ILogical logical && logical.GetLogicalAncestors().Contains(dialog));
    }

    /// <summary>Com uma janela aberta, nenhuma tecla chega ao que está atrás dela.</summary>
    private bool KeepKeyInDialog(KeyEventArgs e)
    {
        if (e.Key == Key.Escape || OpenDialog is not { } dialog || HasFocus(dialog)) return false;
        FocusInto(dialog, NavigationMethod.Tab);
        e.Handled = true;
        return true;
    }

    // ---------- Lista de câmeras ----------

    private (long Device, ushort? Channel)? _listFocus;
    private Border? _focusedRow;
    private object? _focusFallback;

    /// <summary>Linhas à vista, na ordem da tela: cada equipamento e, se aberto, as câmeras dele.</summary>
    private List<Border> SidebarRows() =>
        [.. SidebarList.GetVisualDescendants().OfType<Border>().Where(b => b.Focusable && b.IsEffectivelyVisible)];

    private static (long Device, ushort? Channel)? RowKey(object? context) => context switch
    {
        DeviceRowViewModel row => (row.Id, null),
        SidebarChannelViewModel { Row: { } row } channel => (row.Id, channel.Number),
        _ => null,
    };

    private static void FocusRow(Border row, NavigationMethod method)
    {
        row.Focus(method);
        row.BringIntoView();
    }

    private void OnAnyGotFocus(object? sender, RoutedEventArgs e)
    {
        var row = (e.Source as Visual)?.FindAncestorOfType<Border>(includeSelf: true);
        var inList = row is not null && SidebarList.IsVisualAncestorOf(row);
        if (!inList)
        {
            // Quando a linha é recriada, o sistema passa o foco para outro botão sozinho; aí a posição na lista continua valendo.
            if (_focusedRow is { } gone && !SidebarList.IsVisualAncestorOf(gone)) _focusFallback = e.Source;
            else _listFocus = null;
            _focusedRow = null;
            return;
        }
        _focusFallback = null;
        _focusedRow = row;
        _listFocus = RowKey(row!.DataContext);
        KeyboardNavigation.SetTabOnceActiveElement(SidebarList, row);
    }

    /// <summary>A lista é refeita quando o DVR informa as câmeras: devolve o foco à mesma linha.</summary>
    private void OnDevicesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_listFocus is not { } key) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_listFocus != key || (FocusManager?.GetFocusedElement() is { } focused && !ReferenceEquals(focused, this) && !ReferenceEquals(focused, _focusFallback))) return;
            var rows = SidebarRows();
            var row = rows.FirstOrDefault(r => RowKey(r.DataContext) == key) ?? rows.FirstOrDefault(r => RowKey(r.DataContext)?.Device == key.Device);
            if (row is not null) FocusRow(row, NavigationMethod.Directional);
        }, DispatcherPriority.Loaded);
    }

    private void OnSidebarSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Down || SidebarRows() is not [var first, ..]) return;
        FocusRow(first, NavigationMethod.Directional);
        e.Handled = true;
    }

    private void OnSidebarKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || e.KeyModifiers != KeyModifiers.None || e.Source is not Border { Focusable: true } current) return;
        var rows = SidebarRows();
        var index = rows.IndexOf(current);
        if (index < 0) return;
        var device = current.DataContext as DeviceRowViewModel;
        var channel = current.DataContext as SidebarChannelViewModel;
        switch (e.Key)
        {
            case Key.Up: index--; break;
            case Key.Down: index++; break;
            case Key.Home: index = 0; break;
            case Key.End: index = rows.Count - 1; break;
            case Key.Enter or Key.Space:
                if (device is not null) _vm.OnSidebarDeviceClicked(device);
                else if (channel?.Row is { } owner) _vm.OnSidebarChannelClicked(owner, channel);
                e.Handled = true;
                return;
            case Key.Right when device is not null:
                if (!device.IsExpanded) _vm.OnSidebarChevronClicked(device);
                e.Handled = true;
                return;
            case Key.Left when device is not null:
                if (device.IsExpanded) _vm.OnSidebarChevronClicked(device);
                e.Handled = true;
                return;
            case Key.Left when channel is not null: index = rows.FindIndex(r => ReferenceEquals(r.DataContext, channel.Row)); break;
            default: return;
        }
        if (index >= 0 && index < rows.Count) FocusRow(rows[index], NavigationMethod.Directional);
        e.Handled = true;
    }

    private MenuFlyout? _rowMenu;

    /// <summary>Botão direito, ou a tecla de menu, numa linha da lista.</summary>
    private void OnSidebarContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || (e.Source as Visual)?.FindAncestorOfType<Border>(includeSelf: true) is not { } inner) return;
        var row = inner.GetSelfAndVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Focusable);
        if (row is null || !SidebarList.IsVisualAncestorOf(row)) return;
        MenuItem Item(string text, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            item.Click += (_, _) => action();
            return item;
        }
        // Com o menu aberto, clicar em outra linha já vale para ela.
        var menu = new MenuFlyout { OverlayInputPassThroughElement = SidebarList };
        if (row.DataContext is DeviceRowViewModel device)
        {
            menu.Items.Add(Item("Abrir câmeras", () => vm.OnSidebarDeviceClicked(device)));
            menu.Items.Add(Item("Conectar de novo", () => _ = vm.ReconnectDeviceAsync(device)));
            menu.Items.Add(Item("Editar cadastro…", () => vm.EditDevice(device), !vm.Busy));
        }
        else if (row.DataContext is SidebarChannelViewModel { Row: { } owner } channel)
        {
            menu.Items.Add(Item("Abrir câmera", () => vm.OnSidebarChannelClicked(owner, channel)));
            // As gravações de um servidor DvrNext ficam na página dele.
            menu.Items.Add(Item("Ver gravações", () => vm.OpenRecording(owner.Device, channel.Number), !owner.Device.Config.IsServer));
            menu.Items.Add(Item("Editar cadastro do DVR…", () => vm.EditDevice(owner), !vm.Busy));
        }
        else return;
        _rowMenu?.Hide();
        _rowMenu = menu;
        row.Focus();
        menu.ShowAt(row, showAtPointer: e.TryGetPosition(row, out _));
        e.Handled = true;
    }
}
