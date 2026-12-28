using System.Reflection;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.Tests;

/// <summary>Avisos no programa quando um servidor DvrNext cadastrado cai ou volta.</summary>
public partial class AppFlowTests
{
    private static MethodInfo DeviceStateMethod() => typeof(MainWindowViewModel).GetMethod("ApplyDeviceState", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public async Task App_warns_when_a_server_device_goes_offline_and_when_it_returns()
    {
        var db = TempDb();
        using (var store = DvrNextStore.Open(db))
            store.InsertBatch([NewDevice.Create(new DeviceDraft
            {
                Name = "Servidor da Loja", Address = "127.0.0.1", Port = 8080, Username = "u", Serial = DeviceDraft.ServerMark,
                Channels = [new Channel(0, "Caixa")],
            }, "p")]);
        using var ui = new InlineUi();
        var previousDuration = MainWindowViewModel.PhotoMessageDuration;
        MainWindowViewModel.PhotoMessageDuration = TimeSpan.FromSeconds(30);
        await using var vm = FilesViewModel(db);
        try
        {
            await vm.InitializeAsync();
            var id = vm.Devices.Single().Id;
            var apply = DeviceStateMethod();
            void State(DeviceConnectionState state, string message) => apply.Invoke(vm, [new DeviceStateChange(id, state, message)]);
            State(DeviceConnectionState.Connecting, "Conectando ao equipamento…");
            State(DeviceConnectionState.Online, "Conectado ao servidor DvrNext.");
            State(DeviceConnectionState.Reconnecting, "Reconectando… O servidor não respondeu.");
            Assert.True(vm.IsPhotoMessageVisible);
            Assert.True(vm.IsPhotoMessageError);
            Assert.Contains("Servidor da Loja", vm.PhotoMessage);
            Assert.Contains("saiu do ar", vm.PhotoMessage);
            State(DeviceConnectionState.Online, "Conectado ao servidor DvrNext.");
            Assert.True(vm.IsPhotoMessageVisible);
            Assert.False(vm.IsPhotoMessageError);
            Assert.Contains("Servidor da Loja", vm.PhotoMessage);
            Assert.Contains("voltou", vm.PhotoMessage);
            State(DeviceConnectionState.Error, "Autenticação recusada pelo servidor DvrNext. Confira o usuário e a senha.");
            Assert.True(vm.IsPhotoMessageError);
            Assert.Contains("Sem conexão com o servidor Servidor da Loja", vm.PhotoMessage);
        }
        finally { MainWindowViewModel.PhotoMessageDuration = previousDuration; }
    }

    [Fact]
    public async Task App_warns_on_an_unreachable_server_at_startup()
    {
        var db = TempDb();
        using (var store = DvrNextStore.Open(db))
            store.InsertBatch([NewDevice.Create(new DeviceDraft
            {
                Name = "Servidor Novo", Address = "127.0.0.1", Port = 8080, Username = "u", Serial = DeviceDraft.ServerMark,
                Channels = [new Channel(0, "Portão")],
            }, "p")]);
        using var ui = new InlineUi();
        var previousDuration = MainWindowViewModel.PhotoMessageDuration;
        MainWindowViewModel.PhotoMessageDuration = TimeSpan.FromSeconds(30);
        await using var vm = FilesViewModel(db);
        try
        {
            await vm.InitializeAsync();
            var id = vm.Devices.Single().Id;
            var apply = DeviceStateMethod();
            apply.Invoke(vm, [new DeviceStateChange(id, DeviceConnectionState.Connecting, "Conectando ao equipamento…")]);
            apply.Invoke(vm, [new DeviceStateChange(id, DeviceConnectionState.Error, "Não foi possível falar com o servidor DvrNext.")]);
            Assert.True(vm.IsPhotoMessageVisible);
            Assert.True(vm.IsPhotoMessageError);
            Assert.Contains("Sem conexão com o servidor Servidor Novo", vm.PhotoMessage);
        }
        finally { MainWindowViewModel.PhotoMessageDuration = previousDuration; }
    }

    [Fact]
    public async Task App_does_not_warn_for_an_ordinary_dvr_reconnecting()
    {
        var db = TempDb();
        using (var store = DvrNextStore.Open(db))
            store.InsertBatch([NewDevice.Create(new DeviceDraft
            {
                Name = "DVR Local", Address = "127.0.0.1", Port = 37777, Username = "admin",
                Channels = [new Channel(0, "Entrada")],
            }, "p")]);
        using var ui = new InlineUi();
        await using var vm = FilesViewModel(db);
        await vm.InitializeAsync();
        var id = vm.Devices.Single().Id;
        var apply = DeviceStateMethod();
        apply.Invoke(vm, [new DeviceStateChange(id, DeviceConnectionState.Connecting, "Conectando ao equipamento…")]);
        apply.Invoke(vm, [new DeviceStateChange(id, DeviceConnectionState.Online, "Conectado por IP / domínio.")]);
        apply.Invoke(vm, [new DeviceStateChange(id, DeviceConnectionState.Reconnecting, "Reconectando…")]);
        Assert.DoesNotContain("saiu do ar", vm.PhotoMessage);
        Assert.False(vm.IsPhotoMessageVisible);
    }
}
