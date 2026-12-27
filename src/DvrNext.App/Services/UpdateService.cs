using System.Diagnostics;
using DvrNext.Core;

namespace DvrNext.App.Services;

public enum UpdateStage { Idle, Checking, Current, Downloading, Ready, Available, Failed }

/// <summary>Procura versões novas uma vez por dia e as deixa baixadas e conferidas. Quem reinicia é a pessoa, ou a madrugada se ela pediu.</summary>
public sealed class UpdateService : IDisposable
{
    private const string ReadyFile = "pronto";
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(2), Tick = TimeSpan.FromMinutes(10), Interval = TimeSpan.FromHours(24);
    private readonly string _folder, _install, _current, _program;
    private readonly UpdateSource _source;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private DateTime _lastCheck;
    private string? _staged;

    /// <param name="installable">Falso numa cópia de desenvolvimento, que não é um pacote completo.</param>
    public UpdateService(string dataFolder, string installFolder, string current, UpdateSource? source = null, bool? installable = null)
    {
        _folder = Path.Combine(dataFolder, "atualizacao"); _install = Path.TrimEndingDirectorySeparator(installFolder); _current = current; _source = source ?? new UpdateSource();
        _program = OperatingSystem.IsWindows() ? "DvrNext.exe" : "DvrNext";
        CanInstall = installable ?? IsPackage(_install, _program) && IsWritable(_install);
    }

    public event Action? Changed;
    /// <summary>De madrugada, com a versão pronta e a pessoa tendo escolhido instalar sozinho.</summary>
    public event Action? NightInstall;
    public string Mode { get; set; } = UpdateModes.Notify;
    public UpdateStage Stage { get; private set; }
    public UpdateRelease? Release { get; private set; }
    public int Percent { get; private set; }
    public string Error { get; private set; } = "";
    /// <summary>Falso quando a pasta pertence ao sistema, como no pacote .deb: aí só avisa.</summary>
    public bool CanInstall { get; }
    /// <summary>Versão que já foi tentada neste computador e voltou atrás.</summary>
    public string? RejectedVersion { get { try { return File.ReadAllText(Path.Combine(_folder, UpdateApplier.FailedFile)).Trim(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } } }

    public void Start() => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(FirstCheck, _stop.Token).ConfigureAwait(false);
            while (true)
            {
                if (Mode != UpdateModes.Off)
                {
                    if (DateTime.UtcNow - _lastCheck >= Interval) await CheckAsync().ConfigureAwait(false);
                    if (Mode == UpdateModes.Auto && Stage == UpdateStage.Ready && UpdateModes.IsNight(DateTime.Now) && Release?.Version != RejectedVersion) NightInstall?.Invoke();
                }
                await Task.Delay(Tick, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    });

    public async Task CheckAsync()
    {
        if (!await _busy.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            _lastCheck = DateTime.UtcNow;
            Set(UpdateStage.Checking);
            var release = await _source.FindAsync(_current, UpdateSource.AppPackage, _stop.Token).ConfigureAwait(false);
            Release = release; _staged = null;
            CleanOld(release?.Version);
            if (release is null) { Set(UpdateStage.Current); return; }
            if (!CanInstall) { Set(UpdateStage.Available); return; }
            var version = Path.Combine(_folder, release.Version); var ready = Path.Combine(version, ReadyFile); var content = Path.Combine(version, "programa");
            if (File.Exists(ready)) _staged = new[] { content }.Concat(Directory.Exists(content) ? Directory.EnumerateDirectories(content) : []).FirstOrDefault(d => File.Exists(Path.Combine(d, _program)));
            if (_staged is null)
            {
                Percent = 0; Set(UpdateStage.Downloading);
                var package = await _source.DownloadAsync(release, version, p => { Percent = p; Changed?.Invoke(); }, _stop.Token).ConfigureAwait(false);
                _staged = UpdateSource.Extract(package, content, _program);
                File.WriteAllText(ready, ""); File.Delete(package);
                AppLog.Info($"Versão {release.Version} baixada e conferida.");
            }
            Set(UpdateStage.Ready);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Não foi possível preparar a atualização.", ex);
            Error = ex is UpdateException ? ex.Message : "Não foi possível preparar a versão nova. Veja os registros.";
            Set(UpdateStage.Failed);
        }
        finally { _busy.Release(); }
    }

    /// <summary>Abre a versão nova só para trocar os arquivos. Depois disto, o aplicativo precisa fechar.</summary>
    public void LaunchInstall(IReadOnlyList<string> arguments)
    {
        if (Stage != UpdateStage.Ready || _staged is null || Release is not { } release) throw new UpdateException("A versão nova ainda não está pronta.");
        var info = new ProcessStartInfo(Path.Combine(_staged, _program)) { UseShellExecute = false };
        var pids = Environment.ProcessId + (Environment.GetEnvironmentVariable(SupervisorPolicy.ParentVariable) is { Length: > 0 } parent ? "," + parent : "");
        foreach (var argument in (string[])[UpdateApplier.Argument, _install, pids, _folder, release.Version, .. arguments]) info.ArgumentList.Add(argument);
        // O programa reaberto precisa poder ter um supervisor novo.
        info.Environment.Remove(SupervisorPolicy.ChildVariable); info.Environment.Remove(SupervisorPolicy.ParentVariable);
        using var process = Process.Start(info) ?? throw new UpdateException("Não foi possível abrir o instalador da versão nova.");
        AppLog.Info($"Instalando a versão {release.Version}.");
    }

    private void Set(UpdateStage stage) { Stage = stage; Changed?.Invoke(); }

    private void CleanOld(string? keep)
    {
        try
        {
            UpdateSwap.Clean(_install);
            if (!Directory.Exists(_folder)) return;
            foreach (var folder in Directory.EnumerateDirectories(_folder)) if (Path.GetFileName(folder) != keep && Version.TryParse(Path.GetFileName(folder), out _)) Directory.Delete(folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsPackage(string folder, string program) => File.Exists(Path.Combine(folder, program)) && File.Exists(Path.Combine(folder, OperatingSystem.IsWindows() ? "coreclr.dll" : "libcoreclr.so"));
    private static bool IsWritable(string folder)
    {
        var probe = Path.Combine(folder, $".teste-{Guid.NewGuid():N}");
        try { using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { } return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose() { _stop.Cancel(); _source.Dispose(); }
}

/// <summary>Roda na versão nova, a partir da pasta temporária: espera a antiga fechar, troca os arquivos e reabre. Se a nova não abrir, volta a antiga.</summary>
public static class UpdateApplier
{
    public const string Argument = "--apply-update";
    public const string FailedFile = "recusada.txt";
    internal static TimeSpan ExitTimeout { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>Cobre as cinco tentativas do supervisor antes de dar a versão nova como boa.</summary>
    internal static TimeSpan TrialTime { get; set; } = TimeSpan.FromSeconds(90);

    public static int Run(string[] args) => Run(args, AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DvrNext.exe" : "DvrNext");

    internal static int Run(string[] args, string source, string program)
    {
        if (args.Length < 5 || args[0] != Argument || !File.Exists(Path.Combine(args[1], program))) return 2;
        string target = args[1], folder = args[3], version = args[4]; var arguments = args[5..];
        foreach (var text in args[2].Split(',')) if (int.TryParse(text, out var pid) && !WaitExit(pid)) { AppLog.Warn("O DvrNext não fechou a tempo; a atualização fica para depois."); return 1; }
        var swap = new UpdateSwap(source, target); var registry = new RegistryCopy(arguments, folder);
        // Uma versão nova pode mudar o formato do cadastro, e a anterior não o abriria mais.
        try { registry.Keep(); swap.Apply(); }
        catch (Exception ex)
        {
            AppLog.Error($"Não foi possível instalar a versão {version}; a anterior continua.", ex);
            Reject(folder, version); Open(target, program, arguments)?.Dispose();
            return 1;
        }
        try
        {
            using var opened = Open(target, program, arguments);
            if (opened is not null && (!opened.WaitForExit(TrialTime) || opened.ExitCode == 0))
            {
                UpdateSwap.Clean(target); registry.Discard();
                try { File.Delete(Path.Combine(folder, FailedFile)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                AppLog.Info($"Versão {version} instalada.");
                return 0;
            }
            AppLog.Error($"A versão {version} fechou com erro ao abrir; voltando para a anterior.");
            Reject(folder, version); swap.Undo(); registry.Restore(); Open(target, program, arguments)?.Dispose();
        }
        catch (Exception ex) { AppLog.Error("Falha ao terminar a atualização.", ex); }
        return 1;
    }

    /// <summary>Cópia do cadastro feita com o programa fechado, só para o caso de a versão nova voltar atrás.</summary>
    private sealed class RegistryCopy(string[] arguments, string folder)
    {
        private readonly string _database = AppOptions.Parse(arguments).DatabasePath;
        private readonly string _copy = Path.Combine(folder, "cadastro-anterior");
        private static readonly string[] Parts = ["", "-wal", "-shm"];

        public void Keep()
        {
            Discard(); Directory.CreateDirectory(_copy);
            foreach (var part in Parts) if (File.Exists(_database + part)) File.Copy(_database + part, Path.Combine(_copy, "cadastro" + part));
        }

        public void Restore()
        {
            foreach (var part in Parts)
            {
                var kept = Path.Combine(_copy, "cadastro" + part);
                if (File.Exists(kept)) File.Copy(kept, _database + part, overwrite: true); else File.Delete(_database + part);
            }
            Discard();
        }

        public void Discard() { try { if (Directory.Exists(_copy)) Directory.Delete(_copy, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private static Process? Open(string target, string program, string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(target, program)) { UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        try { return Process.Start(info); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { AppLog.Error("O DvrNext não abriu depois da atualização.", ex); return null; }
    }

    private static bool WaitExit(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.WaitForExit(ExitTimeout); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return true; }
    }

    private static void Reject(string folder, string version)
    {
        try { File.WriteAllText(Path.Combine(folder, FailedFile), version); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
