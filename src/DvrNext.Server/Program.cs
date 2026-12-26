using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Server;

ServerOptions options;
try { options = ServerOptions.Parse(args); }
catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }

Directory.CreateDirectory(options.DataDirectory);
using var guard = SingleInstanceGuard.TryAcquire(options.DatabasePath);
if (guard is null) { Console.Error.WriteLine("O servidor já está aberto para esta pasta de dados."); return 3; }
AppLog.Initialize(Path.Combine(options.DataDirectory, "logs"));
MediaThreads.Reserve();
try
{
    await using var app = ServerHost.Build(options);
    var state = app.Services.GetRequiredService<ServerState>();
    await app.StartAsync();
    Console.WriteLine($"DvrNext Server {ServerHost.Version} em http://{options.Listen}:{options.Port}");
    if (state.SetupCode is { } code) Console.WriteLine($"Primeiro acesso: abra /admin e use o código {code} para criar a senha.");
    AppLog.Info($"Servidor {ServerHost.Version} iniciado na porta {options.Port}.");
    await app.WaitForShutdownAsync();
    return 0;
}
catch (Exception ex)
{
    AppLog.Fatal("O servidor parou por erro.", ex);
    Console.Error.WriteLine("O servidor parou: " + ex.Message);
    return 1;
}
finally { AppLog.Shutdown(); }
