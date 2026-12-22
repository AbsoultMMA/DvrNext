using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

public sealed record SidebarChannelViewModel(ushort Number, string Text);

public sealed partial class DeviceRowViewModel : ObservableObject
{
    public DeviceRowViewModel(Device device, int index, bool showSerialInEndpoint)
    {
        Device = device;
        IsOdd = index % 2 == 1;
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
    public bool IsOdd { get; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private DeviceConnectionState _state;
    [ObservableProperty] private string _stateText = "Desconectado";

    public bool IsOnline => State == DeviceConnectionState.Online;
    public bool IsError => State == DeviceConnectionState.Error;
    public bool IsConnecting => State is DeviceConnectionState.Connecting or DeviceConnectionState.Reconnecting;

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
