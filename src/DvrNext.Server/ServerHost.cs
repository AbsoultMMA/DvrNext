using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Live;

namespace DvrNext.Server;

public static class ServerHost
{
    public const string Cookie = "dvrnext";
    /// <summary>Quem decide o prazo é o servidor; o navegador só não pode esquecer antes.</summary>
    private static readonly TimeSpan KeptCookie = TimeSpan.FromDays(400);
    private const long MaxCopyBytes = 16 * 1024 * 1024;
    public static string Version { get; } = typeof(ServerHost).Assembly.GetName().Version!.ToString(3);
    private static readonly DateTime Started = DateTime.UtcNow;
    private static readonly Dictionary<string, (byte[] Data, string Type)> Files = LoadFiles();

    private sealed record SetupBody(string Senha);
    private sealed record LoginBody(string Senha, string? Usuario = null, bool Manter = false);
    private sealed record UserBody(string? Id, string Nome, string? Senha, bool Todas, bool Gravacoes, List<ViewCamera> Cameras);
    private sealed record RangeBody(long Device, ushort Channel, string Inicio, string Fim, bool Proteger);
    private sealed record AppClipBody(int Camera, string Inicio, string Fim);
    private sealed record CopyBody(string Atual, string Senha);
    private sealed record PasswordBody(string Atual, string Nova);
    private sealed record ImportBody(string Arquivo, string Senha, string? Limites = null);
    private sealed record SecretBody(string Segredo);
    private sealed record UpdateBody(string? Modo);
    private sealed record ApproveBody(string Codigo, string Nome);
    private sealed record DeviceBody(long? Id, string Nome, string Endereco, int Porta, string Usuario, string Senha, string Fabricante);
    private sealed record ViewBody(string? Slug, string Nome, int Colunas, bool Hd, List<ViewCamera> Cameras, bool Imagens = false);
    private sealed record RotationBody(bool Ativo, int Segundos);
    private sealed record RecordingBody(int Dias, int MaximoGb, int LivreGb, int CompactarDias, bool CompactarAnalisar, bool Confirmado, List<RecordingCamera> Cameras);

    private static Dictionary<string, (byte[], string)> LoadFiles()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith("www/", StringComparison.Ordinal)).ToDictionary(n => n[4..], n =>
        {
            using var stream = assembly.GetManifestResourceStream(n)!;
            var data = new byte[stream.Length]; stream.ReadExactly(data);
            return (data, Path.GetExtension(n) switch { ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8", ".mp4" => "video/mp4", ".png" => "image/png", ".webmanifest" => "application/manifest+json; charset=utf-8", _ => "text/plain; charset=utf-8" });
        });
    }

    public static WebApplication Build(ServerOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Parse(options.Listen), options.Port);
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 256 * 1024;
        });
        builder.Services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(8));
        builder.Services.Configure<RouteHandlerOptions>(r => r.ThrowOnBadRequest = true);
        // Atrás de um proxy confiável (nginx/Caddy), quem informa o IP e o HTTPS reais é o cabeçalho Forwarded.
        var trust = Environment.GetEnvironmentVariable("DVR_NEXT_TRUST_PROXY");
        var trustProxy = string.Equals(trust, "1", StringComparison.Ordinal) || string.Equals(trust, "true", StringComparison.OrdinalIgnoreCase);
        if (trustProxy) builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost);
        // Fábrica (e não instância pronta): o DI cria e descarta o ServerState, esperando o encerramento de Hub/Images.
        builder.Services.AddSingleton(_ => new ServerState(options));
        var app = builder.Build();
        if (trustProxy) app.UseForwardedHeaders();
        var state = app.Services.GetRequiredService<ServerState>();

        // Precisa vir antes da checagem de origem, que só reconhece o pedido de vídeo depois deste passo.
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(30) });
        app.Use(async (http, next) =>
        {
            var headers = http.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; media-src 'self' blob:; connect-src 'self' ws: wss:; manifest-src 'self'; worker-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
            headers.XContentTypeOptions = "nosniff"; headers["Referrer-Policy"] = "no-referrer"; headers.CacheControl = "no-store";
            try
            {
                // Outro site aberto no mesmo navegador não pode usar o login: a origem precisa ser esta página.
                var writes = !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method);
                if ((writes || http.WebSockets.IsWebSocketRequest) && !SameOrigin(http.Request)) throw new ServerException("Origem não permitida.", 403);
                // Só a cópia do servidor inteiro passa do tamanho comum, e só para quem já entrou como administrador.
                if (http.Request.Path == "/api/admin/restaurar" && state.Access.RoleOf(http.Request.Cookies[Cookie]) == Role.Admin && http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxCopyBytes;
                await next(http);
            }
            catch (Exception) when (http.Response.HasStarted) { http.Abort(); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
            catch (ServerException ex) { await Fail(http, ex.Status, ex.Message); }
            catch (BadHttpRequestException ex) { await Fail(http, ex.StatusCode, "Pedido inválido."); }
            catch (Exception ex) { state.LastFailure = ex; AppLog.Error("Falha ao atender um pedido.", ex); await Fail(http, 500, "Erro interno. Veja os registros do servidor."); }
        });

        app.MapGet("/", () => Results.Redirect("/tv"));
        app.MapGet("/admin", () => Page("admin.html"));
        app.MapGet("/tv/{slug?}", () => Page("tv.html"));
        app.MapGet("/licenca", () => Page("LICENSE"));
        foreach (var name in Files.Keys.Where(n => n.EndsWith(".js", StringComparison.Ordinal) || n.EndsWith(".css", StringComparison.Ordinal) || n.EndsWith(".mp4", StringComparison.Ordinal) || n.EndsWith(".png", StringComparison.Ordinal) || n.EndsWith(".webmanifest", StringComparison.Ordinal))) app.MapGet("/" + name, () => Page(name));

        string Token(HttpContext http) => http.Request.Cookies[Cookie] ?? "";
        string Address(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "?";
        Visitor Need(HttpContext http, Role minimum)
        {
            var visitor = state.Access.Who(Token(http));
            if (visitor.Role < minimum) throw new ServerException("Entre para continuar.", 401);
            return visitor;
        }
        // Recusa igual para câmera proibida e inexistente: a resposta não revela o que há no cadastro.
        void NeedRecording(HttpContext http, long device, ushort channel)
        {
            Need(http, Role.User);
            var visitor = state.Access.Who(Token(http));
            if (!visitor.SeesRecordings || (visitor.Role != Role.Admin && !state.MayWatch(visitor, device, channel))) throw new ServerException("Gravação não disponível.", 404);
        }
        void SetCookie(HttpContext http, string token, TimeSpan? age) => http.Response.Cookies.Append(Cookie, token,
            new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = http.Request.IsHttps, Path = "/", MaxAge = age });

        app.MapGet("/api/estado", (HttpContext http) => Results.Json(new { versao = Version, nome = state.Panel.Name, tema = state.Panel.Theme, cor = state.Panel.Color, configurado = !state.NeedsPassword, papel = state.Access.RoleOf(Token(http)).ToString().ToLowerInvariant(), fonte = options.SourceUrl, hoje = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }));
        app.MapPost("/api/configurar", (HttpContext http, SetupBody body) => { SetCookie(http, state.Access.Setup(body.Senha ?? ""), null); return Ok(); });
        app.MapPost("/api/entrar", (HttpContext http, LoginBody body) => { SetCookie(http, state.Access.Login(body.Usuario ?? "", body.Senha ?? "", Address(http), body.Manter), body.Manter ? KeptCookie : null); return Ok(); });
        app.MapPost("/api/sair", (HttpContext http) => { state.Access.Logout(Token(http)); http.Response.Cookies.Delete(Cookie); return Ok(); });

        app.MapPost("/api/tv/parear", (HttpContext http) => { var (secret, code) = state.Access.StartPairing(Address(http)); return Results.Json(new { segredo = secret, codigo = code }); });
        app.MapPost("/api/tv/parear/estado", (HttpContext http, SecretBody body) =>
        {
            var token = state.Access.ClaimPairing(body.Segredo ?? "");
            if (token is not null) SetCookie(http, token, TimeSpan.FromDays(3650));
            return Results.Json(new { autorizada = token is not null });
        });
        app.MapGet("/api/tv/telas", (HttpContext http) => { var visitor = Need(http, Role.Tv); return Results.Json(state.ViewsFor(visitor).Select(v => new { v.Slug, v.Name, Total = v.Cameras.Count }), Web); });
        app.MapGet("/api/tv/rodizio", (HttpContext http) => { Need(http, Role.Tv); var rotation = state.Rotation; return Results.Json(new { ativo = rotation.Active, segundos = rotation.Seconds }, Web); });
        app.MapGet("/api/tv/tela/{slug}", (HttpContext http, string slug) =>
        {
            var visitor = Need(http, Role.Tv);
            var view = state.ViewFor(visitor, slug) ?? throw new ServerException("Esta tela não existe mais.", 404);
            var devices = state.Devices.ToDictionary(d => d.Id);
            return Results.Json(new
            {
                versao = Version, view.Slug, view.Name, view.Columns, view.Hd, view.Images, Ampliar = visitor.Role >= Role.User,
                Cameras = view.Cameras.Where(c => devices.ContainsKey(c.Device)).Select(c => new { c.Device, c.Channel, Name = devices[c.Device].Config.Channels.FirstOrDefault(x => x.Number == c.Channel)?.Name ?? $"Canal {c.Channel + 1}" }),
            }, Web);
        });
        app.MapGet("/api/video", async (HttpContext http, long device, ushort channel, bool hd, bool imagens = false) =>
        {
            bool Allowed(LiveKey wanted) => state.Access.Who(Token(http)) is var now && (now.Role == Role.Tv ? state.HasCamera(wanted.Device, wanted.Channel) && state.TvMayWatch(wanted) : state.MayWatch(now, wanted.Device, wanted.Channel));
            Need(http, Role.Tv);
            var key = new LiveKey(device, channel, hd);
            if (!http.WebSockets.IsWebSocketRequest) throw new ServerException("Abra o vídeo pela página da TV.");
            if (!Allowed(key)) throw new ServerException("Câmera não disponível.", 404);
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            // A permissão vale para o pedido original; as fotos saem sempre da qualidade normal, que pesa menos para converter.
            if (imagens) await SendImagesAsync(socket, state, key with { Hd = false }, () => Allowed(key), http.RequestAborted);
            else await SendVideoAsync(socket, state, key, () => Allowed(key), http.RequestAborted);
        });

        // App do Windows: um dispositivo só, com as câmeras que a conta pode ver.
        app.MapGet("/api/app/cameras", (HttpContext http) => { Need(http, Role.User); return Results.Json(state.AppCameras(state.Access.Who(Token(http))).Select(c => new { numero = c.Number, nome = c.Name })); });
        app.MapGet("/api/app/video", async (HttpContext http, int camera, bool hd) =>
        {
            Need(http, Role.User);
            bool Allowed() => state.AppCamera(camera) is { } c && state.MayWatch(state.Access.Who(Token(http)), c.Device, c.Channel);
            if (!Allowed() || state.AppCamera(camera) is not { } wanted) throw new ServerException("Câmera não liberada para este usuário.", 404);
            await StreamAppAsync(http, state, new LiveKey(wanted.Device, wanted.Channel, hd), Allowed);
        });

        // Gravações no app, com as mesmas permissões da página.
        ViewCamera AppRecording(HttpContext http, int camera)
        {
            Need(http, Role.User);
            if (!state.Access.Who(Token(http)).SeesRecordings) throw new ServerException("Esta conta não pode ver gravações. O administrador libera na página do servidor, em Acesso.", 403);
            var wanted = state.AppCamera(camera) ?? throw new ServerException("Gravação não disponível.", 404);
            NeedRecording(http, wanted.Device, wanted.Channel);
            return wanted;
        }
        app.MapGet("/api/app/gravacoes", (HttpContext http, int camera, string dia) =>
        {
            var c = AppRecording(http, camera); var day = Day(dia).ToDateTime(TimeOnly.MinValue);
            return Results.Json(state.Spans(c.Device, c.Channel, day, day.AddDays(1)).Select(s => new { inicio = Moment(s.File.Start), fim = Moment(s.End) }));
        });
        app.MapGet("/api/app/movimento", (HttpContext http, int camera, string dia) => Results.Json(state.Motion.Read(AppRecording(http, camera), Day(dia)).Select(m => new { inicio = Moment(m.Start), fim = Moment(m.End) })));
        app.MapGet("/api/app/gravacao", (HttpContext http, int camera, string inicio) =>
        {
            var c = AppRecording(http, camera);
            return RecordingFile(state, c.Device, c.Channel, Moment(inicio), null);
        });
        app.MapPost("/api/app/corte", async (HttpContext http, AppClipBody b) =>
        {
            var c = AppRecording(http, b.Camera);
            var (id, _) = await state.CreateClipAsync(c.Device, c.Channel, Moment(b.Inicio), Moment(b.Fim), http.RequestAborted);
            var clip = state.Clip(id) ?? throw new ServerException("Este trecho venceu. Prepare de novo.", 404);
            return Results.File(clip.Path, "video/mp4", clip.Name);
        });

        app.MapGet("/api/pessoa", (HttpContext http) =>
        {
            Need(http, Role.User);
            var visitor = state.Access.Who(Token(http));
            return Results.Json(new
            {
                papel = "user", nome = visitor.User?.Name ?? "admin", gravacoes = visitor.SeesRecordings,
                dvrs = state.Devices.Select(d => new { d.Id, nome = d.Config.Name, canais = d.Config.Channels.Where(c => visitor.Allows(d.Id, c.Number)).Select(c => new { numero = c.Number, nome = c.Name }).ToList() }).Where(d => d.canais.Count > 0),
            }, Web);
        });

        var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (context, next) => { Need(context.HttpContext, Role.Admin); return await next(context); });
        admin.MapGet("/painel", () => Results.Json(Dashboard(state, options), Web));
        admin.MapPost("/dvr", async (HttpContext http, DeviceBody b) =>
        {
            var maker = b.Fabricante == "jufeng" ? Manufacturer.Jufeng : Manufacturer.Dahua;
            var count = await state.SaveDeviceAsync(b.Id, (b.Nome ?? "").Trim(), (b.Endereco ?? "").Trim(), b.Porta, (b.Usuario ?? "").Trim(), b.Senha ?? "", maker, http.RequestAborted);
            return Results.Json(new { canais = count });
        });
        admin.MapPost("/senha", (HttpContext http, PasswordBody b) =>
        {
            var keep = state.Access.IsKept(Token(http));
            SetCookie(http, state.Access.ChangePassword(b.Atual ?? "", b.Nova ?? "", Address(http), keep), keep ? KeptCookie : null);
            return Ok();
        });
        admin.MapPost("/desconectar", (HttpContext http) => Results.Json(new { encerrados = state.Access.EndOthers(Token(http)) }));
        admin.MapPost("/importar", (ImportBody b) => { var (added, skipped) = state.ImportDevices(b.Arquivo ?? "", b.Senha ?? ""); return Results.Json(new { novos = added, ignorados = skipped }); });
        admin.MapPost("/copia", (HttpContext http, CopyBody b) =>
        {
            state.Access.Confirm(b.Atual ?? "", Address(http));
            return Results.Json(new { nome = $"copia-dvrnext-{DateTime.Now:yyyy-MM-dd}.dvrcopia", arquivo = state.ExportCopy(b.Senha ?? "") });
        });
        admin.MapPost("/restaurar", (ImportBody b) =>
        {
            var done = state.RestoreCopy(b.Arquivo ?? "", b.Senha ?? "", b.Limites switch { "copia" => true, "atuais" => false, _ => null });
            return Results.Json(new { pergunta = done.Question, dvrs = done.Devices, data = done.Taken.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture) });
        });
        admin.MapPost("/avisos", (AlertSettings b) => { state.SaveAlerts(b); return Ok(); });
        admin.MapPost("/avisos/teste", async (HttpContext http, AlertSettings b) => { await state.Alerting.TestAsync(state.PrepareAlerts(b), http.RequestAborted); return Ok(); });
        admin.MapPost("/avisos/conversas", async (HttpContext http, AlertSettings b) =>
        {
            b.Email = false;
            return Results.Json((await state.Alerting.FindChatsAsync(state.PrepareAlerts(b), http.RequestAborted)).Select(c => new { id = c.Id, nome = c.Name }));
        });
        admin.MapPost("/aparencia", (PanelSettings b) => { state.SavePanel(b); return Ok(); });
        admin.MapPost("/atualizacao/modo", (UpdateBody b) => { state.UpdateMode = b.Modo ?? ""; return Ok(); });
        admin.MapPost("/atualizacao/procurar", async () => { if (!await state.Updates.CheckAsync()) throw new ServerException("Já existe uma procura em andamento. Tente de novo em instantes.", 409); return Ok(); });
        admin.MapPost("/atualizacao/instalar", () => { state.Updates.Install(); return Ok(); });
        admin.MapDelete("/dvr/{id:long}", (long id) => { state.DeleteDevice(id); return Ok(); });
        admin.MapPost("/tela", (ViewBody b) => Results.Json(new { slug = state.SaveView(b.Slug, b.Nome ?? "", b.Colunas, b.Hd, b.Cameras ?? [], b.Imagens) }));
        admin.MapDelete("/tela/{slug}", (string slug) => { state.DeleteView(slug); return Ok(); });
        admin.MapPost("/rodizio", (RotationBody b) => { state.SaveRotation(b.Ativo, b.Segundos); return Ok(); });
        admin.MapPost("/tv", (ApproveBody b) => { state.Access.ApprovePairing(b.Codigo ?? "", b.Nome ?? ""); return Ok(); });
        admin.MapDelete("/tv/{id}", (string id) => { state.Access.RevokeTv(id); return Ok(); });
        admin.MapPost("/usuario", (UserBody b) => { state.SaveUser(b.Id, b.Nome ?? "", b.Senha ?? "", b.Todas, b.Gravacoes, b.Cameras ?? []); return Ok(); });
        admin.MapDelete("/usuario/{id}", (string id) => { state.Access.DeleteUser(id); return Ok(); });
        admin.MapPost("/gravacao", (RecordingBody b) =>
        {
            var saved = state.Recording;
            if (!b.Confirmado)
            {
                var warning = "";
                if (saved.RetentionDays != b.Dias || saved.MaxGb != b.MaximoGb || saved.MinFreeGb != b.LivreGb)
                {
                    var (files, gb) = state.CleanupPreview(b.Dias, b.MaximoGb, b.LivreGb);
                    if (files > 0) warning = $"Com esses limites, {files} arquivo(s) antigos ({gb:0.0} GB) serão apagados para sempre. ";
                }
                if (b.CompactarDias > 0 && (saved.CompactAfterDays == 0 || b.CompactarDias < saved.CompactAfterDays))
                    warning += $"Gravações com mais de {b.CompactarDias} dia(s) ficarão sem o vídeo dos momentos parados, só com fotos, e isso não tem volta. Hoje são {state.CompactPreview(b.CompactarDias)}. As protegidas não mudam.";
                if (warning.Length > 0) return Results.Json(new { confirmar = warning.Trim() });
            }
            state.SaveRecording(b.Dias, b.MaximoGb, b.LivreGb, b.CompactarDias, b.CompactarAnalisar, b.Cameras ?? []);
            return Ok();
        });
        admin.MapPost("/gravacao/data-certa", () => { state.Recorder.ConfirmClock(); return Ok(); });
        admin.MapPost("/gravacao/usar-pasta", () => { state.Recorder.AcceptDisk(); return Ok(); });
        // Estes quatro atendem também quem só assiste, dentro das câmeras liberadas.
        app.MapGet("/api/admin/linha", (HttpContext http, long device, ushort channel, string dia) =>
        {
            NeedRecording(http, device, channel);
            var day = Day(dia); var start = day.ToDateTime(TimeOnly.MinValue);
            var days = state.RecordingDays(device, channel);
            return Results.Json(new
            {
                // Segundos desde a meia-noite; negativo = o arquivo começou na véspera.
                trechos = state.Spans(device, channel, start, start.AddDays(1)).Select(s => new
                {
                    dia = s.File.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), hora = s.File.Start.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    inicio = (s.File.Start - start).TotalSeconds, fim = Math.Round((s.End - start).TotalSeconds, 1), mb = Math.Round(s.File.Bytes / 1048576d, 2), protegido = s.File.Protected, compactado = s.File.Compacted,
                }),
                movimento = state.Motion.Read(new(device, channel), day).Select(m => new[] { (m.Start - start).TotalSeconds, (m.End - start).TotalSeconds }),
                anterior = days.Where(d => d < day).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).LastOrDefault(),
                proximo = days.Where(d => d > day).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).FirstOrDefault(),
                hoje = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            });
        });
        admin.MapPost("/proteger", (RangeBody b) => Results.Json(new { arquivos = state.Protect(b.Device, b.Channel, Moment(b.Inicio), Moment(b.Fim), b.Proteger) }));
        admin.MapGet("/protegidos", () => Results.Json(state.ProtectedRanges().Select(r => new
        {
            device = r.Device, channel = r.Channel, inicio = r.From.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), fim = r.To.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), mb = Math.Round(r.Bytes / 1048576d, 1),
        })));
        app.MapPost("/api/admin/corte", async (HttpContext http, RangeBody b) =>
        {
            NeedRecording(http, b.Device, b.Channel);
            var (id, bytes) = await state.CreateClipAsync(b.Device, b.Channel, Moment(b.Inicio), Moment(b.Fim), http.RequestAborted);
            return Results.Json(new { id, mb = Math.Round(bytes / 1048576d, 1) });
        });
        app.MapGet("/api/admin/corte/{id}", (HttpContext http, string id) =>
        {
            Need(http, Role.User);
            if (state.Clip(id) is not { } clip) throw new ServerException("Este trecho venceu. Prepare de novo.", 404);
            NeedRecording(http, clip.Camera.Device, clip.Camera.Channel);
            return Results.File(clip.Path, "video/mp4", clip.Name, enableRangeProcessing: true);
        });
        app.MapGet("/api/admin/arquivo", (HttpContext http, long device, ushort channel, string dia, string hora, bool baixar = false) =>
        {
            NeedRecording(http, device, channel);
            var start = Moment($"{dia}T{hora}");
            return RecordingFile(state, device, channel, start, baixar ? $"{device}-{channel + 1}_{start:yyyy-MM-dd_HH-mm-ss}.mp4" : null);
        });
        return app;
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    /// <summary>O caminho vem sempre da lista de gravações, nunca do pedido.</summary>
    private static IResult RecordingFile(ServerState state, long device, ushort channel, DateTime start, string? download)
    {
        var file = state.FindRecording(device, channel, start) ?? throw new ServerException("Gravação não encontrada.", 404);
        FileStream stream;
        try { stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ServerException("Gravação não encontrada.", 404); }
        return Results.File(stream, "video/mp4", download, enableRangeProcessing: true);
    }
    private static string Moment(DateTime time) => time.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    private static IResult Ok() => Results.Json(new { ok = true });
    private static IResult Page(string name) => Results.Bytes(Files[name].Data, Files[name].Type, enableRangeProcessing: Files[name].Type == "video/mp4");
    private static DateOnly Day(string text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.Year is > 1999 and < 2200 ? day : throw new ServerException("Data inválida.");
    private static DateTime Moment(string text) => DateTime.TryParseExact(text, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) && value.Year is > 1999 and < 2200 ? value : throw new ServerException("Horário inválido.");
    private static async Task Fail(HttpContext http, int status, string message) { http.Response.StatusCode = status; await http.Response.WriteAsJsonAsync(new { erro = message }); }

    private static bool SameOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        // A porta padrão some dos dois lados, inclusive atrás de um proxy HTTPS.
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) && Uri.TryCreate($"{uri.Scheme}://{request.Host}", UriKind.Absolute, out var host)
            && string.Equals(uri.Authority, host.Authority, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Texto = estado em JSON; binário = vídeo. A autorização é conferida durante a exibição, para valer ao remover uma TV.</summary>
    private static async Task SendVideoAsync(WebSocket socket, ServerState state, LiveKey key, Func<bool> allowed, CancellationToken aborted)
    {
        using var viewer = state.Hub.Subscribe(key);
        await SendAsync(socket, state, viewer.Reader, message => message.Chunk is { } chunk ? (chunk.IsInit ? new { mime = chunk.Mime } : null, chunk.Data) : (new { estado = message.Status }, null), allowed, aborted);
    }

    private static async Task SendImagesAsync(WebSocket socket, ServerState state, LiveKey key, Func<bool> allowed, CancellationToken aborted)
    {
        using var viewer = state.Images.Subscribe(key);
        await SendAsync(socket, state, viewer.Reader, message => (message.Jpeg is null ? new { estado = message.Status } : null, message.Jpeg), allowed, aborted);
    }

    private static async Task SendAsync<T>(WebSocket socket, ServerState state, System.Threading.Channels.ChannelReader<T> messages, Func<T, (object? Text, byte[]? Data)> split, Func<bool> allowed, CancellationToken aborted)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        // A página não envia nada; esta leitura só percebe quando ela fecha.
        var closed = Task.Run(async () =>
        {
            var buffer = new byte[256];
            try { while ((await socket.ReceiveAsync(buffer, stop.Token)).MessageType != WebSocketMessageType.Close) { } } catch { }
            stop.Cancel();
        }, CancellationToken.None);
        var check = Environment.TickCount64;
        try
        {
            await foreach (var message in messages.ReadAllAsync(stop.Token))
            {
                if (Environment.TickCount64 - check > 5000) { check = Environment.TickCount64; if (!allowed()) break; }
                var (text, data) = split(message);
                if (text is not null) await Text(text);
                if (data is null) continue;
                await socket.SendAsync(data, WebSocketMessageType.Binary, true, stop.Token);
                state.Statistics.Sent(data.Length);
            }
            if (socket.State == WebSocketState.Open) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, stop.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        finally { stop.Cancel(); await closed; }

        Task Text(object value) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value), WebSocketMessageType.Text, true, stop.Token);
    }

    /// <summary>Vídeo ao vivo em resposta comum. Termina quando a fonte recomeça, porque um MP4 não aceita cabeçalho novo no meio.</summary>
    private static async Task StreamAppAsync(HttpContext http, ServerState state, LiveKey key, Func<bool> allowed)
    {
        using var viewer = state.Hub.Subscribe(key);
        var status = "";
        Mp4Chunk? first = null;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted))
        {
            wait.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                while (first is null && await viewer.Reader.WaitToReadAsync(wait.Token))
                    while (first is null && viewer.Reader.TryRead(out var message)) { if (message.Chunk is { } chunk) first = chunk; else if (message.Status != "Conectando…") status = message.Status; }
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested) { }
        }
        if (first is null) throw new ServerException(status.Length > 0 ? status : "A câmera não enviou vídeo.", 503);
        http.Response.ContentType = "video/mp4";
        await http.Response.Body.WriteAsync(first.Data, http.RequestAborted);
        var check = Environment.TickCount64;
        await foreach (var message in viewer.Reader.ReadAllAsync(http.RequestAborted))
        {
            if (message.Chunk is not { } chunk) continue;
            if (chunk.IsInit) return;
            if (Environment.TickCount64 - check > 5000) { check = Environment.TickCount64; if (!allowed()) return; }
            await http.Response.Body.WriteAsync(chunk.Data, http.RequestAborted);
            state.Statistics.Sent(chunk.Data.Length);
            await http.Response.Body.FlushAsync(http.RequestAborted);
        }
    }

    private static object Dashboard(ServerState state, ServerOptions options)
    {
        var snapshot = state.Recorder.Snapshot;
        var settings = state.Recording;
        var alerts = state.Alerts;
        var watched = state.Alerting.Watched;
        using var process = Process.GetCurrentProcess();
        const double gb = 1024d * 1024 * 1024;
        return new
        {
            dvrs = state.Devices.Select(d => new
            {
                d.Id, nome = d.Config.Name, endereco = d.Config.Address, porta = d.Config.Port, usuario = d.Config.Username, fabricante = d.Config.Manufacturer.ToString().ToLowerInvariant(), online = state.Alerting.IsOnline(d.Id),
                canais = d.Config.Channels.Select(c =>
                {
                    var status = snapshot.Find(d.Id, c.Number);
                    var camera = settings.Cameras.FirstOrDefault(x => x.Device == d.Id && x.Channel == c.Number);
                    return new
                    {
                        numero = c.Number, nome = c.Name, modo = (int)(camera?.Mode ?? RecordingMode.Off), hd = camera?.Hd ?? true, dias = camera?.Days ?? RecordingCamera.EveryDay,
                        inicio = camera?.StartMinute ?? 18 * 60, fim = camera?.EndMinute ?? 6 * 60, estado = status?.Status.Message ?? "", gravando = status?.Status.State == Media.Recording.RecorderState.Recording, problema = status?.HasProblem == true,
                    };
                }),
            }),
            telas = state.Views,
            rodizio = new { ativo = state.Rotation.Active, segundos = state.Rotation.Seconds },
            tvs = state.Access.Tvs.Select(t => new { t.Id, nome = t.Name, desde = t.Created.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) }),
            // O resumo da senha não sai do servidor.
            usuarios = state.Access.Users.Select(u => new { u.Id, nome = u.Name, todas = u.AllCameras, gravacoes = u.Recordings, u.Cameras }),
            gravacao = new { dias = settings.RetentionDays, maximoGb = settings.MaxGb, livreGb = settings.MinFreeGb, compactarDias = settings.CompactAfterDays, compactarAnalisar = settings.CompactAnalyze, pasta = options.RecordingsDirectory },
            // As senhas nunca saem do servidor: a página só sabe se existem.
            avisos = new
            {
                alerts.DelayMinutes, alerts.Telegram, alerts.TelegramChat, alerts.Email, alerts.SmtpHost, alerts.SmtpPort, alerts.SmtpUser, alerts.EmailFrom, alerts.EmailTo,
                alerts.Motion, alerts.MotionPhoto, alerts.MotionCameras, alerts.MotionStart, alerts.MotionEnd, alerts.MotionPause, alerts.MotionSensitivity, alerts.MotionAllDay, alerts.PublicUrl, vigiando = state.Alerting.Watched.Count,
                temToken = alerts.TelegramToken.Length > 0, temSenha = alerts.SmtpPassword.Length > 0,
                ultimos = state.Alerting.History.Take(30).Select(a => new { hora = a.Time.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture), texto = a.Text, resultado = a.Result, ver = a.Camera is { } c && state.HasCamera(c.Device, c.Channel) ? AlertService.Anchor(c, a.Time) : null }),
            },
            aparencia = state.Panel,
            copia = state.CopyTaken?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            atualizacao = state.Updates.Read(),
            estatisticas = state.Statistics.Read(),
            saude = new
            {
                versao = Version, horas = Math.Round((DateTime.UtcNow - Started).TotalHours, 1), memoriaMb = process.WorkingSet64 / 1048576, ffmpeg = FfmpegProcess.ActiveCount,
                gravando = snapshot.Recording, paraGravar = snapshot.Wanted, usadoGb = Math.Round(snapshot.UsedBytes / gb, 1), protegidoGb = Math.Round(snapshot.ProtectedBytes / gb, 1),
                compactacao = settings.CompactAfterDays == 0 ? null : new { arquivos = snapshot.Compaction.Files, economiaGb = Math.Round(snapshot.Compaction.SavedBytes / gb, 1), situacao = snapshot.Compaction.Message }, livreGb = snapshot.FreeBytes is { } free ? Math.Round(free / gb, 1) : (double?)null,
                diasRestantes = snapshot.RemainingDays is { } days ? Math.Round(days, 1) : (double?)null, problema = snapshot.StorageProblem, semDisco = snapshot.DiskMissing, dataErrada = snapshot.ClockProblem, hora = DateTime.Now.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
                // A vigia de movimento usa a mesma conexão, mas não é uma tela.
                aoVivo = state.Hub.Streams.Select(s => (Stream: s, Screens: s.Viewers - (watched.Contains(s.Key) ? 1 : 0))).Where(s => s.Screens > 0).Select(s => new { device = s.Stream.Key.Device, channel = s.Stream.Key.Channel, hd = s.Stream.Key.Hd, telas = s.Screens, estado = s.Stream.Status }),
            },
        };
    }
}
