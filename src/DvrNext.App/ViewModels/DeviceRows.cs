using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DvrNext.App.Controls;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

public enum ChannelHealth { Unknown, Checking, Working, Failed }

/// <summary>Item de canal na barra lateral, com estado da verificação de vídeo.</summary>
public sealed partial class SidebarChannelViewModel : ObservableObject
{
    public SidebarChannelViewModel(ushort number, string text)
    {
        Number = number;
        Text = text;
    }

    public ushort Number { get; }
    public string Text { get; }
    /// <summary>Equipamento a que a câmera pertence.</summary>
    public DeviceRowViewModel? Row { get; init; }
    [ObservableProperty] private ChannelHealth _health = ChannelHealth.Unknown;
    [ObservableProperty] private string _statusText = "Ainda não testada";
    [ObservableProperty] private string _details = "";

    public bool IsWorking => Health == ChannelHealth.Working;
    public bool IsFailed => Health == ChannelHealth.Failed;
    public bool IsChecking => Health == ChannelHealth.Checking;
    public MarkKind Mark => Health switch { ChannelHealth.Working => MarkKind.Ok, ChannelHealth.Failed => MarkKind.Error, ChannelHealth.Checking => MarkKind.Busy, _ => MarkKind.Off };

    partial void OnHealthChanged(ChannelHealth value)
    {
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsChecking));
        OnPropertyChanged(nameof(Mark));
    }

    public void SetChecking()
    {
        Health = ChannelHealth.Checking;
        Details = "";
        StatusText = "Testando câmera…";
    }

    public void ApplyResult(ChannelProbeResult result)
    {
        if (result.Ok)
        {
            Health = ChannelHealth.Working;
            Details = result.Summary;
            StatusText = result.Summary.Length > 0 ? $"Funcionando · {result.Summary}" : "Funcionando";
        }
        else
        {
            Health = ChannelHealth.Failed;
            Details = "";
            StatusText = $"Sem vídeo: {result.Error ?? "falha na verificação"}";
        }
    }

    public void SetUnknown()
    {
        Health = ChannelHealth.Unknown;
        Details = "";
        StatusText = "Ainda não testada";
    }
}

public sealed partial class DeviceRowViewModel : ObservableObject
{
    public DeviceRowViewModel(Device device, int index, bool showSerialInEndpoint)
    {
        Device = device;
        IsOdd = index % 2 == 1;
        Endpoint = showSerialInEndpoint && !device.Config.IsServer && device.Config.Serial is { } serial
            ? $"{device.Config.Address}:{device.Config.Port} · Serial {serial}"
            : $"{device.Config.Address}:{device.Config.Port}";
        Channels = new ObservableCollection<SidebarChannelViewModel>(
            device.Config.Channels.Select(c => new SidebarChannelViewModel(c.Number, $"{(c.Number + 1):00}   {c.Name}") { Row = this }));
    }

    public Device Device { get; }
    public long Id => Device.Id;
    public string Name => Device.Config.Name;
    public string Endpoint { get; }
    public string Summary => $"{Device.Config.Channels.Count} câmeras";
    public ObservableCollection<SidebarChannelViewModel> Channels { get; }
    public bool IsOdd { get; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private DeviceConnectionState _state;
    [ObservableProperty] private string _stateText = "Desconectado";

    public bool IsOnline => State == DeviceConnectionState.Online;
    public bool IsError => State == DeviceConnectionState.Error;
    public bool IsConnecting => State is DeviceConnectionState.Connecting or DeviceConnectionState.Reconnecting;
    public MarkKind Mark => IsOnline ? MarkKind.Ok : IsError ? MarkKind.Error : IsConnecting ? MarkKind.Busy : MarkKind.Off;

    partial void OnStateChanged(DeviceConnectionState value)
    {
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(Mark));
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
