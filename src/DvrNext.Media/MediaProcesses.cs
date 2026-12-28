using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>
/// Job Object do Windows com JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. Fechar o handle (inclusive quando o app morre)
/// encerra todos os processos atribuídos; nunca procuramos nem matamos processos pelo nome.
/// </summary>
public sealed class WindowsJob : IDisposable
{
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private IntPtr _handle;
    private bool _disposed;

    public WindowsJob()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Job Objects são exclusivos do Windows.");
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Não foi possível criar o Job Object.");
        var info = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            CloseHandle(handle);
            throw new Win32Exception(error, "Não foi possível configurar o Job Object.");
        }
        _handle = handle;
    }

    public IntPtr Handle => _handle;

    /// <summary>Atribui um processo já iniciado ao Job. Retorna false e preserva o último erro do Windows em falha.</summary>
    public bool Assign(Process process)
    {
        if (_disposed || _handle == IntPtr.Zero) return false;
        return AssignProcessToJobObject(_handle, process.Handle);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    internal static bool IsProcessInJob(IntPtr processHandle, IntPtr jobHandle, out bool result) => IsProcessInJobNative(processHandle, jobHandle, out result);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount; public ulong WriteOperationCount; public ulong OtherOperationCount;
        public ulong ReadTransferCount; public ulong WriteTransferCount; public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JobObjectExtendedLimitInformation lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", EntryPoint = "IsProcessInJob", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJobNative(IntPtr processHandle, IntPtr jobHandle, [MarshalAs(UnmanagedType.Bool)] out bool result);
}

/// <summary>Ponto único de lançamento de todo processo FFmpeg/ffprobe do aplicativo.</summary>
public static class FfmpegProcess
{
    private static readonly object JobGate = new();
    private static readonly ConcurrentDictionary<int, Process> Active = new();
    private static WindowsJob? _sharedJob;

    /// <summary>Inicia o processo; no Windows ele é atribuído ao Job compartilhado antes de qualquer I/O ser consumido.</summary>
    public static Process Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!OperatingSystem.IsWindows())
        {
            var plain = Process.Start(startInfo) ?? throw new InvalidOperationException("Não foi possível iniciar o processo de mídia.");
            Track(plain);
            return plain;
        }
        var job = GetSharedJob();
        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Não foi possível iniciar o processo de mídia.");
        }
        catch
        {
            process.Dispose();
            throw;
        }
        try
        {
            if (!job.Assign(process))
            {
                var error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Não foi possível colocar o FFmpeg no Job Object (erro {error}).");
            }
        }
        catch (Exception ex)
        {
            TryKill(process);
            process.Dispose();
            AppLog.Error("Falha ao conter o processo FFmpeg no Job Object; processo encerrado.", ex);
            throw;
        }
        Track(process);
        return process;
    }

    private static WindowsJob GetSharedJob()
    {
        lock (JobGate)
        {
            if (_sharedJob is not null) return _sharedJob;
            try { _sharedJob = new WindowsJob(); }
            catch (Exception ex) { AppLog.Error("Não foi possível criar o Job Object dos processos FFmpeg.", ex); throw; }
            return _sharedJob;
        }
    }

    private static void Track(Process process)
    {
        int pid;
        try { pid = process.Id; } catch { return; }
        Active[pid] = process;
        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Active.TryRemove(pid, out _);
            if (process.HasExited) Active.TryRemove(pid, out _);
        }
        catch { }
    }

    /// <summary>Remove do acompanhamento ao descartar o processo, caso o evento de saída ainda não tenha chegado.</summary>
    internal static void Untrack(Process process)
    {
        try { Active.TryRemove(process.Id, out _); } catch { }
    }

    /// <summary>Quantidade de processos FFmpeg/ffprobe ainda vivos, para a linha de saúde.</summary>
    public static int ActiveCount
    {
        get
        {
            var count = 0;
            foreach (var pair in Active)
            {
                try
                {
                    if (pair.Value.HasExited) Active.TryRemove(pair.Key, out _);
                    else count++;
                }
                catch { Active.TryRemove(pair.Key, out _); }
            }
            return count;
        }
    }

    /// <summary>Processos ainda vivos, só para diagnóstico em testes (sem argumentos, que contêm credenciais).</summary>
    internal static string DescribeActive() => string.Join("; ", Active.Select(p =>
    {
        try { return $"{p.Key} {p.Value.StartInfo.FileName} desde {p.Value.StartTime:HH:mm:ss.fff}"; } catch { return $"{p.Key} encerrado"; }
    }));

    internal static bool IsInSharedJob(Process process)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var job = GetSharedJob();
        return WindowsJob.IsProcessInJob(process.Handle, job.Handle, out var inJob) && inJob;
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }
}
