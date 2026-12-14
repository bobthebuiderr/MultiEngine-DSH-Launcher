using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DSHLauncher;

/// <summary>
/// A Windows Job Object configured with KILL_ON_JOB_CLOSE. Processes assigned to it (and everything they spawn
/// afterwards) are terminated by the OS when the job handle closes - including when the launcher itself crashes or is killed.
/// Only used for processes the launcher OWNS and that must not outlive it. Never used for DSH or external runtimes.
/// </summary>
internal sealed class JobObject : IDisposable
{
    private IntPtr _handle;
    public bool IsValid => _handle != IntPtr.Zero;

    private JobObject(IntPtr handle) { _handle = handle; }

    /// <summary>Creates a kill-on-close job, or returns null (with a logged reason) if the OS refuses.</summary>
    public static JobObject? TryCreate(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, buffer, (uint)size))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return new JobObject(handle);
        }
        catch (Exception ex)
        {
            LogService.For("process").Warn($"Could not create a Job Object for '{name}': {ex.Message}. Falling back to process-tree termination.");
            return null;
        }
    }

    /// <summary>Assigns <paramref name="process"/> to the job. Returns false (logged) when the process is already in an incompatible job.</summary>
    public bool TryAssign(Process process)
    {
        if (_handle == IntPtr.Zero) return false;
        try
        {
            if (!AssignProcessToJobObject(_handle, process.Handle))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return true;
        }
        catch (Exception ex)
        {
            LogService.For("process").Warn($"Could not assign PID {SafePid(process)} to the Job Object: {ex.Message}");
            return false;
        }
    }

    public bool Terminate(uint exitCode = 1)
    {
        if (_handle == IntPtr.Zero) return false;
        try
        {
            if (TerminateJobObject(_handle, exitCode)) return true;
            var error = Marshal.GetLastWin32Error();
            LogService.For("process").Warn($"TerminateJobObject failed (Win32 {error}).");
            return false;
        }
        catch (Exception ex)
        {
            LogService.For("process").Warn($"TerminateJobObject failed: {ex.Message}");
            return false;
        }
    }

    private static int SafePid(Process p) { try { return p.Id; } catch { return -1; } }

    /// <summary>Closing the handle triggers KILL_ON_JOB_CLOSE for anything still in the job.</summary>
    public void Dispose()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero) try { _ = CloseHandle(handle); } catch { }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit; public long PerJobUserTimeLimit; public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize; public UIntPtr MaximumWorkingSetSize; public uint ActiveProcessLimit;
        public UIntPtr Affinity; public uint PriorityClass; public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount; public ulong WriteOperationCount; public ulong OtherOperationCount;
        public ulong ReadTransferCount; public ulong WriteTransferCount; public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit; public UIntPtr JobMemoryLimit; public UIntPtr PeakProcessMemoryUsed; public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
