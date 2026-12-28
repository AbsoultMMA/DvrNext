using System.Globalization;
using System.Text.Json;
using DvrNext.Core;

namespace DvrNext.Server;

/// <summary>Resultado escrito pelo atualizador do sistema, numa pasta em que o servidor só lê.</summary>
public sealed record UpdateOutcome(string Quando, bool Ok, string Versao, string Texto);

/// <summary>
/// O servidor roda sem privilégios e não troca os próprios arquivos. Ele só procura a versão e deixa um pedido;
/// quem baixa, confere e instala é o serviço dvrnext-server-update, criado pelo install.sh.
/// </summary>
public sealed class ServerUpdates : IAsyncDisposable
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(2), Tick = TimeSpan.FromMinutes(10), Interval = TimeSpan.FromHours(24), InstallTime = TimeSpan.FromMinutes(30);
    private readonly string? _request;
    private readonly string _outcome;
    private readonly Func<string> _mode;
    private readonly UpdateSource _source;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly object _gate = new();
    private DateTime _checked, _requested;
    private UpdateRelease? _release;
    private string _message = "";

    public ServerUpdates(ServerOptions options, Func<string> mode, UpdateSource? source = null)
    {
        _mode = mode; _source = source ?? new UpdateSource();
        _outcome = Path.Combine(options.UpdateFolder, "estado.json");
        // As duas pastas só existem quando o install.sh criou o atualizador.
        _request = options.RequestFolder is { Length: > 0 } folder && Directory.Exists(folder) && Directory.Exists(options.UpdateFolder) ? Path.Combine(folder, "atualizar") : null;
    }

    public UpdateRelease? Release { get { lock (_gate) return _release; } }

    public void Start() => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(FirstCheck, _stop.Token).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    var mode = UpdateModes.Normalize(_mode());
                    if (mode != UpdateModes.Off)
                    {
                        bool due;
                        lock (_gate) due = DateTime.UtcNow - _checked >= Interval;
                        if (due) await CheckAsync().ConfigureAwait(false);
                        if (mode == UpdateModes.Auto) RunNight(DateTime.Now);
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex) { AppLog.Error("Falha ao verificar atualizações.", ex); }
                await Task.Delay(Tick, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    });

    /// <summary>Uma versão que já falhou aqui não é tentada de novo sozinha, para o servidor não ficar reiniciando toda madrugada.</summary>
    internal bool RunNight(DateTime now)
    {
        lock (_gate)
        {
            if (_request is null || _release is null || !UpdateModes.IsNight(now) || Installing || ReadOutcome() is { Ok: false } last && last.Versao == _release.Version) return false;
            try { Install(); return true; }
            catch (ServerException ex) { AppLog.Warn(ex.Message); return false; }
        }
    }

    /// <summary>Procura a versão nova. Devolve falso quando já existe uma procura em andamento.</summary>
    public async Task<bool> CheckAsync()
    {
        if (!await _busy.WaitAsync(0).ConfigureAwait(false)) return false;
        try
        {
            UpdateRelease? release;
            try
            {
                release = await _source.FindAsync(ServerHost.Version, UpdateSource.ServerPackage, _stop.Token).ConfigureAwait(false);
            }
            catch (UpdateException ex)
            {
                AppLog.Warn("Não foi possível procurar atualizações. " + ex.Message);
                lock (_gate) _message = ex.Message;
                // Sem sucesso a data não avança: o laço tenta de novo no próximo intervalo.
                return true;
            }
            catch (OperationCanceledException) { return true; }
            lock (_gate)
            {
                _release = release;
                _checked = DateTime.UtcNow;
                _message = "";
            }
            return true;
        }
        finally { _busy.Release(); }
    }

    private bool Installing => DateTime.UtcNow - _requested < InstallTime && !(ReadOutcome() is { } last && DateTime.TryParse(last.Quando, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when) && when >= _requested.AddSeconds(-1));

    public void Install()
    {
        lock (_gate)
        {
            if (_request is null) throw new ServerException("Esta instalação não se atualiza sozinha. Rode o install.sh do pacote novo uma vez.");
            if (_release is null) throw new ServerException("Não há versão nova para instalar.");
            if (Installing) throw new ServerException("A atualização já começou.");
            // O conteúdo do pedido é ignorado de propósito: o serviço decide sozinho o que baixar.
            try { File.WriteAllText(_request, ""); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ServerException("Não foi possível pedir a atualização ao sistema."); }
            _requested = DateTime.UtcNow;
            AppLog.Info($"Atualização para a versão {_release.Version} pedida ao sistema.");
        }
    }

    private UpdateOutcome? ReadOutcome()
    {
        // Opções estáticas: antes cada poll do painel criava um JsonSerializerOptions novo só para ler um arquivo pequeno.
        try { return File.Exists(_outcome) ? JsonSerializer.Deserialize<UpdateOutcome>(File.ReadAllText(_outcome), OutcomeJson) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    private static readonly JsonSerializerOptions OutcomeJson = new(JsonSerializerDefaults.Web);

    public object Read()
    {
        lock (_gate)
        {
            return new
            {
                modo = UpdateModes.Normalize(_mode()), nova = _release?.Version, pagina = _release?.Page, instala = _request is not null, instalando = _requested != default && Installing,
                procurou = _checked == default ? null : _checked.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture), erro = _message, ultimo = ReadOutcome(),
            };
        }
    }

    public ValueTask DisposeAsync() { _stop.Cancel(); _source.Dispose(); return ValueTask.CompletedTask; }
}
