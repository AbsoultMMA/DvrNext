using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Server;

ServerOptions options;
// RUNTIME_DIRECTORY vem do systemd: é onde o pedido de atualização é deixado.
try { options = ServerOptions.Parse(args) with { RequestFolder = Environment.GetEnvironmentVariable("RUNTIME_DIRECTORY") }; }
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
    if (state.NeedsPassword) Console.WriteLine("Primeiro acesso: abra /admin e crie a senha. Até lá, qualquer pessoa na rede pode criá-la.");
    state.Updates.Start();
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
