namespace DvrNext.Server;

public sealed record ServerOptions(string DataDirectory, string RecordingsDirectory, string Listen = "0.0.0.0", int Port = 8080, int RtspPort = 554, string SourceUrl = "https://github.com/AbsoultMMA/DvrNext", string TelegramUrl = "https://api.telegram.org",
    string UpdateFolder = "/var/lib/dvrnext-server-update", string? RequestFolder = null)
{
    public const string Usage = "Uso: dvrnext-server [--data pasta] [--recordings pasta] [--listen ip] [--port 8080] [--rtsp-port 554] [--source url] [--telegram-url url]";
    public string DatabasePath => Path.Combine(DataDirectory, "dvrnext-server.db");

    public static ServerOptions Parse(string[] args)
    {
        string? data = null, recordings = null; var listen = "0.0.0.0"; int port = 8080, rtsp = 554; var source = "https://github.com/AbsoultMMA/DvrNext"; var telegram = "https://api.telegram.org";
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Falta o valor de {args[i]}. {Usage}");
            switch (args[i])
            {
                case "--data": data = Next(); break;
                case "--recordings": recordings = Next(); break;
                case "--listen": listen = Next(); if (!System.Net.IPAddress.TryParse(listen, out _)) throw new ArgumentException("--listen precisa ser um endereço IP."); break;
                case "--port": port = PortOf(Next()); break;
                case "--rtsp-port": rtsp = PortOf(Next()); break;
                case "--source": source = Next(); break;
                case "--telegram-url": telegram = Next(); if (!Uri.TryCreate(telegram, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("--telegram-url precisa ser um endereço http ou https."); break;
                default: throw new ArgumentException($"Argumento desconhecido: {args[i]}. {Usage}");
            }
        }
        data = Path.GetFullPath(data ?? Path.Combine(Core.DvrNextPaths.DataDirectory(), "server"));
        return new ServerOptions(data, Path.GetFullPath(recordings ?? Path.Combine(data, "gravacoes")), listen, port, rtsp, source, telegram);
    }

    private static int PortOf(string text) => int.TryParse(text, out var port) && port is >= 1 and <= 65535 ? port : throw new ArgumentException("Porta inválida. Use um número entre 1 e 65535.");
}
