using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

public sealed record SidebarChannelViewModel(ushort Number, string Text);

public sealed partial class DeviceRowViewModel : ObservableObject
{
    private static readonly IBrush SelectedBackground = new SolidColorBrush(Color.Parse("#E6F4EA"));
    private static readonly IBrush EvenBackground = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush OddBackground = new SolidColorBrush(Color.Parse("#FAFBFD"));
    private static readonly IBrush SidebarSelected = new SolidColorBrush(Color.Parse("#EAF3EF"));
    private readonly bool _odd;

    public DeviceRowViewModel(Device device, int index, bool showSerialInEndpoint)
    {
        Device = device;
        _odd = index % 2 == 1;
        Endpoint = showSerialInEndpoint && device.Config.Serial is { } serial
            ? $"{device.Config.Address}:{device.Config.Port} · Serial {serial}"
            : $"{device.Config.Address}:{device.Config.Port}";
        Channels = new ObservableCollection<SidebarChannelViewModel>(
            device.Config.Channels.Select(c => new SidebarChannelViewModel(c.Number, $"{(c.Number + 1):00}   {c.Name}")));
    }

    public Device Device { get; }
    public long Id => Device.Id;
    public string Name => Device.Config.Name;
    public string Endpoint { get; }
    public string Summary => $"{Device.Config.Channels.Count} canais";
    public ObservableCollection<SidebarChannelViewModel> Channels { get; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private DeviceConnectionState _state;
    [ObservableProperty] private string _stateText = "Desconectado";

    public IBrush RowBackground => IsSelected ? SelectedBackground : _odd ? OddBackground : EvenBackground;
    public IBrush SidebarBackground => IsSelected ? SidebarSelected : Brushes.Transparent;
    public bool IsOnline => State == DeviceConnectionState.Online;
    public bool IsError => State == DeviceConnectionState.Error;
    public bool IsConnecting => State is DeviceConnectionState.Connecting or DeviceConnectionState.Reconnecting;

    partial void OnIsSelectedChanged(bool value) { OnPropertyChanged(nameof(RowBackground)); OnPropertyChanged(nameof(SidebarBackground)); }

    partial void OnStateChanged(DeviceConnectionState value)
    {
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsConnecting));
    }

    public void ApplyState(DeviceConnectionState state, string message)
    {
        State = state;
        StateText = state switch
        {
            DeviceConnectionState.Connecting => "Conectando…",
            DeviceConnectionState.Online => "Conectado",
            DeviceConnectionState.Reconnecting => "Reconectando…",
            DeviceConnectionState.Error => "Falha na conexão",
            _ => "Desconectado",
        };
    }
}
