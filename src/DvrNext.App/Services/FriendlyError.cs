using System.Net.Sockets;
using DvrNext.Core;

namespace DvrNext.App.Services;

/// <summary>Explica uma falha de conexão para quem opera; o texto técnico continua na barra do T.I. e nos registros.</summary>
public static class FriendlyError
{
    public static string Text(Exception exception)
    {
        if (exception is DeviceValidationException or InvalidOperationException) return exception.Message;
        if (exception is not ProtocolException protocol) return "Não foi possível conectar. O detalhe técnico está nos registros.";
        if (protocol.Kind == ProtocolErrorKind.Authentication) return "O equipamento recusou o usuário ou a senha. Corrija o cadastro e tente de novo.";
        // O servidor DvrNext já manda mensagens prontas para quem opera.
        if (Causes(protocol).Any(e => e is HttpRequestException)) return protocol.Message;
        switch (Causes(protocol).OfType<SocketException>().FirstOrDefault()?.SocketErrorCode)
        {
            case SocketError.ConnectionRefused:
                return "O equipamento não aceitou a conexão. Veja se ele está ligado e se o endereço e a porta estão certos.";
            case SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain:
                return "Este endereço não foi encontrado na rede. Confira o endereço no cadastro.";
            case SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown:
                return "Este computador não alcança o equipamento. Confira o cabo ou o Wi-Fi e o endereço no cadastro.";
            case SocketError.TimedOut:
                return NoAnswer;
        }
        return protocol.Kind switch
        {
            ProtocolErrorKind.Timeout when protocol.Message.StartsWith("Tempo limite", StringComparison.Ordinal) => NoAnswer,
            ProtocolErrorKind.Communication or ProtocolErrorKind.Closed => "A conexão com o equipamento falhou. Veja se ele está ligado e na mesma rede.",
            _ => protocol.Message,
        };
    }

    private const string NoAnswer = "O equipamento não respondeu. Veja se ele está ligado e se o endereço está certo.";

    /// <summary>Texto para o T.I.: a mensagem original, com o motivo do sistema.</summary>
    public static string Technical(Exception exception) => exception.Message.ReplaceLineEndings(" ").Trim();

    private static IEnumerable<Exception> Causes(Exception exception)
    {
        for (Exception? e = exception; e is not null; e = e.InnerException) yield return e;
    }
}
