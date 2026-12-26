using System.Net.Sockets;
using DvrNext.App.Controls;
using DvrNext.App.Services;
using DvrNext.App.ViewModels;
using DvrNext.Core;

namespace DvrNext.Tests;

public sealed class InterfaceTests
{
    [Fact]
    public void Timeline_marks_are_round_hours_of_the_searched_period()
    {
        var twoHours = TimelineScale.Marks(8 * 3600, 10 * 3600, 720);
        Assert.Equal(["08:00", "08:10", "08:20"], twoHours.Take(3).Select(TimelineScale.Label));
        Assert.Equal(10 * 3600, twoHours[^1]);
        var day = TimelineScale.Marks(0, 86399, 748);
        Assert.Equal(["00:00", "02:00", "04:00"], day.Take(3).Select(TimelineScale.Label));
        // Um começo quebrado não desloca as marcas.
        Assert.Equal("08:20", TimelineScale.Label(TimelineScale.Marks(8 * 3600 + 17 * 60, 10 * 3600, 720)[0]));
        Assert.Empty(TimelineScale.Marks(100, 100, 700));
        Assert.Equal("00:00:30", TimelineScale.Label(TimelineScale.Marks(1, 120, 700).First(s => s == 30)));
    }

    [Fact]
    public void Timeline_hover_names_the_kind_of_recording()
    {
        static string At(double fraction) => TimelineScale.Describe([new(0, 0.5, 0, 0), new(0.25, 0.5, 2, 0), new(0.5, 0.75, 1, 0)], 8 * 3600, 10 * 3600, fraction);
        Assert.Equal("08:12:00", At(0.1));
        Assert.Equal("08:36:00 · movimento", At(0.3));
        Assert.Equal("09:12:00 · alarme", At(0.6));
        Assert.Equal("09:48:00 · sem gravação", At(0.9));
    }

    [Fact]
    public void Every_connection_state_has_its_own_symbol()
    {
        var row = new DeviceRowViewModel(new Device(1, new DeviceDraft { Name = "DVR", Address = "192.0.2.1", Username = "admin", Channels = [new Channel(0, "Entrada")] }), 0, false);
        var seen = new List<string?>();
        row.PropertyChanged += (_, e) => seen.Add(e.PropertyName);
        Assert.Equal(MarkKind.Off, row.Mark);
        row.ApplyState(DeviceConnectionState.Reconnecting, ""); Assert.Equal(MarkKind.Busy, row.Mark);
        row.ApplyState(DeviceConnectionState.Online, ""); Assert.Equal(MarkKind.Ok, row.Mark);
        row.ApplyState(DeviceConnectionState.Error, ""); Assert.Equal(MarkKind.Error, row.Mark);
        Assert.Equal(3, seen.Count(n => n == nameof(row.Mark)));
        var camera = row.Channels[0];
        Assert.Equal(MarkKind.Off, camera.Mark);
        camera.SetChecking(); Assert.Equal(MarkKind.Busy, camera.Mark);
        camera.ApplyResult(new ChannelProbeResult(false, "", "sem imagem")); Assert.Equal(MarkKind.Error, camera.Mark);
        camera.ApplyResult(new ChannelProbeResult(true, "", null)); Assert.Equal(MarkKind.Ok, camera.Mark);
    }

    [Theory]
    [InlineData(150, 10, 160)]
    [InlineData(195, 10, 300)] // pula o buraco e cai no próximo trecho
    [InlineData(305, -10, 190)] // volta para o final do trecho anterior
    [InlineData(103, -10, 100)] // antes da primeira gravação, fica no começo dela
    [InlineData(395, 10, null)]
    public void Ten_second_jumps_always_land_on_a_recording(int from, int delta, int? expected) =>
        Assert.Equal(expected, PlaybackViewModel.SkipTarget([(100, 200), (300, 400)], from, delta));

    [Fact]
    public void Connection_failures_say_what_to_check_and_keep_the_technical_reason()
    {
        static ProtocolException Socket(SocketError error) => new(ProtocolErrorKind.Communication, "Falha de comunicação com o DVR: motivo do sistema", -1, new SocketException((int)error));
        Assert.Contains("endereço e a porta", FriendlyError.Text(Socket(SocketError.ConnectionRefused)));
        Assert.Contains("não foi encontrado", FriendlyError.Text(Socket(SocketError.HostNotFound)));
        Assert.Contains("cabo ou o Wi-Fi", FriendlyError.Text(Socket(SocketError.HostUnreachable)));
        Assert.Contains("não respondeu", FriendlyError.Text(new ProtocolException(ProtocolErrorKind.Timeout, "Tempo limite na comunicação com o DVR.")));
        Assert.Contains("usuário ou a senha", FriendlyError.Text(new ProtocolException(ProtocolErrorKind.Authentication, "Autenticação recusada pelo DVR (código 1).", 1)));
        Assert.DoesNotContain("motivo do sistema", FriendlyError.Text(Socket(SocketError.ConnectionReset)));
        Assert.Contains("motivo do sistema", FriendlyError.Technical(Socket(SocketError.ConnectionReset)));
        // As mensagens do servidor DvrNext já são claras.
        var server = new ProtocolException(ProtocolErrorKind.Communication, "Não foi possível falar com o servidor DvrNext.", -1, new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal(server.Message, FriendlyError.Text(server));
    }
}
