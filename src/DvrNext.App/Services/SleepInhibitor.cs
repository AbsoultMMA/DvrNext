using System.Diagnostics;
using System.Runtime.InteropServices;
using DvrNext.Core;

namespace DvrNext.App.Services;

/// <summary>Backend de inibição de sono. Apply é sempre invocado pela mesma thread dedicada do SleepInhibitor.</summary>
public interface ISleepInhibitorBackend
{
    /// <summary>Liga/desliga a inibição. Retorna false quando o sistema recusa a chamada.</summary>
    bool Apply(bool keepSystemAwake, bool keepDisplayAwake);
}

/// <summary>
/// Mantém o PC acordado somente enquanto há câmera aberta ao vivo. O backend é sempre chamado na mesma thread
/// (SetThreadExecutionState é por thread); ao parar, o estado é liberado com ES_CONTINUOUS.
/// </summary>
public sealed class SleepInhibitor : IDisposable
{
    private readonly ISleepInhibitorBackend _backend;
    private readonly AutoResetEvent _signal = new(false);
    private readonly object _gate = new();
    private readonly Thread _thread;
    private bool _requestedActive;
    private bool _requestedDisplay;
    private bool _appliedActive;
    private bool _appliedDisplay;
    private bool _disposed;
    private int _threadId;

    public SleepInhibitor(ISleepInhibitorBackend? backend = null)
    {
        _backend = backend ?? SleepInhibitorBackendFactory.Create();
        _thread = new Thread(Loop) { IsBackground = true, Name = "DvrNext inibição de sono" };
        _thread.Start();
    }

    /// <summary>Thread na qual o backend é chamado (exposto para diagnóstico e testes).</summary>
    public int ThreadId => Volatile.Read(ref _threadId);

    public void Update(bool active, bool keepDisplayAwake)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _requestedActive = active;
            _requestedDisplay = active && keepDisplayAwake;
            _signal.Set();
        }
    }

    private void Loop()
    {
        Volatile.Write(ref _threadId, Environment.CurrentManagedThreadId);
        while (true)
        {
            bool active, display, stopping;
            lock (_gate)
            {
                active = _requestedActive; display = _requestedDisplay; stopping = _disposed;
            }
            if (stopping)
            {
                if (_appliedActive || _appliedDisplay) TryApply(false, false);
                return;
            }
            if (active != _appliedActive || display != _appliedDisplay)
            {
                TryApply(active, display);
                _appliedActive = active; _appliedDisplay = display;
                continue;
            }
            _signal.WaitOne();
        }
    }

    private void TryApply(bool active, bool display)
    {
        try
        {
            if (!_backend.Apply(active, display)) AppLog.Warn("O sistema recusou a alteração da inibição de sono.");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Falha ao alterar a inibição de sono.", ex);
            if (_backend is IDisposable disposable)
            {
                try { disposable.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _signal.Set();
        }
        try { _thread.Join(TimeSpan.FromSeconds(2)); } catch { }
        if (!_thread.IsAlive) _signal.Dispose();
    }
}

public static class SleepInhibitorBackendFactory
{
    public static ISleepInhibitorBackend Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsExecutionStateBackend();
        if (OperatingSystem.IsLinux()) return new LinuxSystemdInhibitBackend();
        return new UnsupportedSleepInhibitorBackend();
    }
}

/// <summary>Windows: SetThreadExecutionState na thread dedicada; tela só com ES_DISPLAY_REQUIRED no modo TV.</summary>
internal sealed class WindowsExecutionStateBackend : ISleepInhibitorBackend
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    /// <summary>ES_CONTINUOUS sempre; ES_SYSTEM_REQUIRED para vídeo; ES_DISPLAY_REQUIRED somente no modo TV.</summary>
    internal static uint Flags(bool keepSystemAwake, bool keepDisplayAwake)
    {
        var flags = EsContinuous;
        if (keepSystemAwake) flags |= EsSystemRequired;
        if (keepSystemAwake && keepDisplayAwake) flags |= EsDisplayRequired;
        return flags;
    }

    public bool Apply(bool keepSystemAwake, bool keepDisplayAwake) => SetThreadExecutionState(Flags(keepSystemAwake, keepDisplayAwake)) != 0;
}

/// <summary>Linux: usa systemd-inhibit quando disponível; se não existir, apenas registra a indisponibilidade.</summary>
internal sealed class LinuxSystemdInhibitBackend : ISleepInhibitorBackend, IDisposable
{
    private readonly object _gate = new();
    private Process? _process;
    private bool _startedDisplay;
    private bool _missingLogged;

    internal static IReadOnlyList<string> BuildArguments(bool keepDisplayAwake) =>
    [
        "--what=" + (keepDisplayAwake ? "idle:sleep" : "sleep"),
        "--who=DvrNext", "--why=Vídeo ao vivo", "--mode=block", "cat",
    ];

    /// <summary>
    /// O "cat" só termina quando a entrada padrão fecha. Como o app mantém a outra ponta aberta, o inibidor acaba
    /// junto com o app, inclusive em queda ou kill -9; um "sleep infinity" ficaria órfão impedindo o sono para sempre.
    /// </summary>
    internal static ProcessStartInfo BuildStartInfo(string executable, bool keepDisplayAwake)
    {
        var info = new ProcessStartInfo { FileName = executable, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in BuildArguments(keepDisplayAwake)) info.ArgumentList.Add(argument);
        return info;
    }

    public bool Apply(bool keepSystemAwake, bool keepDisplayAwake)
    {
        lock (_gate)
        {
            if (!keepSystemAwake && !keepDisplayAwake)
            {
                Stop();
                return true;
            }
            if (_process is { } running)
            {
                var alive = false;
                try { alive = !running.HasExited; } catch { }
                if (alive && _startedDisplay == keepDisplayAwake) return true;
                // O modo TV muda --what (idle:sleep); nesse caso o inibidor precisa ser relançado.
                Stop();
            }
            var executable = FindOnPath("systemd-inhibit");
            if (executable is null)
            {
                if (!_missingLogged)
                {
                    _missingLogged = true;
                    AppLog.Warn("systemd-inhibit não encontrado; não será possível impedir que o PC durma durante o vídeo ao vivo.");
                }
                return true;
            }
            try
            {
                var process = Process.Start(BuildStartInfo(executable, keepDisplayAwake));
                if (process is null) return true;
                _process = process;
                _startedDisplay = keepDisplayAwake;
                // Drena os pipes para o processo nunca ficar bloqueado por buffer cheio.
                _ = process.StandardOutput.ReadToEndAsync(); _ = process.StandardError.ReadToEndAsync();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Não foi possível iniciar systemd-inhibit; o PC poderá dormir durante o vídeo ao vivo.", ex);
                return true;
            }
        }
    }

    private void Stop()
    {
        if (_process is null) return;
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
        DisposeProcess();
    }

    private void DisposeProcess()
    {
        try { _process?.Dispose(); } catch { }
        _process = null;
        _startedDisplay = false;
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public void Dispose()
    {
        lock (_gate) Stop();
    }
}

internal sealed class UnsupportedSleepInhibitorBackend : ISleepInhibitorBackend
{
    private bool _logged;

    public bool Apply(bool keepSystemAwake, bool keepDisplayAwake)
    {
        if ((keepSystemAwake || keepDisplayAwake) && !_logged)
        {
            _logged = true;
            AppLog.Warn("Inibição de sono não é suportada neste sistema.");
        }
        return true;
    }
}
