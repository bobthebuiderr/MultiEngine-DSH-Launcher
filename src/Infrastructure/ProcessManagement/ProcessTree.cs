using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DSHLauncher;

/// <summary>A process identified by PID *and* start time, so a recycled PID is never mistaken for the original.</summary>
internal readonly record struct ProcessIdentity(int Pid, DateTime StartTimeUtc, string Name)
{
    /// <summary>True when a live process with this PID still has the recorded start time.</summary>
    public bool IsAlive()
    {
        try
        {
            using var p = Process.GetProcessById(Pid);
            if (p.HasExited) return false;
            return Math.Abs((p.StartTime.ToUniversalTime() - StartTimeUtc).TotalSeconds) < 2;
        }
        catch { return false; }
    }

    public static ProcessIdentity? TryCapture(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return new ProcessIdentity(pid, p.StartTime.ToUniversalTime(), p.ProcessName);
        }
        catch { return null; }
    }

    /// <summary>Force-kills the process only if it is still the same process that was recorded.</summary>
    public bool TryKill()
    {
        try
        {
            using var p = Process.GetProcessById(Pid);
            if (p.HasExited) return false;
            // Revalidate after opening the handle. The PID may have been recycled between
            // the initial observation and Process.GetProcessById.
            if (Math.Abs((p.StartTime.ToUniversalTime() - StartTimeUtc).TotalSeconds) >= 2) return false;
            p.Kill();
            return true;
        }
        catch { return false; }
    }
}

/// <summary>Enumerates process parent/child relationships using a Toolhelp32 snapshot.</summary>
internal static class ProcessTree
{
    /// <summary>Returns the pid -> parent pid map of every running process (empty off Windows or on failure).</summary>
    public static Dictionary<int, int> SnapshotParents()
    {
        var map = new Dictionary<int, int>();
        if (!OperatingSystem.IsWindows()) return map;
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == INVALID_HANDLE_VALUE || snapshot == IntPtr.Zero) return map;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry)) return map;
            do { map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID; }
            while (Process32NextW(snapshot, ref entry));
        }
        finally { _ = CloseHandle(snapshot); }
        return map;
    }

    /// <summary>All current descendants of <paramref name="rootPid"/> (children, grandchildren...), excluding the root.</summary>
    public static IReadOnlyList<int> GetDescendantPids(int rootPid, Dictionary<int, int>? parents = null)
    {
        parents ??= SnapshotParents();
        return Descendants(rootPid, parents);
    }

    /// <summary>Pure graph walk (testable): breadth-first over a pid -> parent map, guarding against cycles from recycled PIDs.</summary>
    internal static IReadOnlyList<int> Descendants(int rootPid, IReadOnlyDictionary<int, int> parents)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var (pid, parent) in parents)
        {
            if (pid == parent) continue;
            if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
            list.Add(pid);
        }
        var result = new List<int>();
        var seen = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!children.TryGetValue(current, out var kids)) continue;
            foreach (var kid in kids)
                if (seen.Add(kid)) { result.Add(kid); queue.Enqueue(kid); }
        }
        return result;
    }

    /// <summary>Descendants captured with start times, dropping any whose start time precedes the root's (a recycled PID).</summary>
    public static IReadOnlyList<ProcessIdentity> CaptureDescendants(int rootPid)
    {
        var root = ProcessIdentity.TryCapture(rootPid);
        var result = new List<ProcessIdentity>();
        foreach (var pid in GetDescendantPids(rootPid))
        {
            var identity = ProcessIdentity.TryCapture(pid);
            if (identity == null) continue;
            if (root != null && identity.Value.StartTimeUtc < root.Value.StartTimeUtc.AddSeconds(-2)) continue;
            result.Add(identity.Value);
        }
        return result;
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize; public uint cntUsage; public uint th32ProcessID; public UIntPtr th32DefaultHeapID; public uint th32ModuleID;
        public uint cntThreads; public uint th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Asks a console process to stop the way Ctrl+C would, so engines such as llama-server can release the GPU cleanly.</summary>
internal static class GracefulStop
{
    private static readonly object Gate = new();

    /// <summary>
    /// Sends CTRL_C to <paramref name="pid"/> by briefly attaching to its console. Returns true if the signal was delivered.
    /// Only meaningful for console programs started directly (not through cmd.exe, which would prompt "Terminate batch job?").
    /// </summary>
    public static bool TrySendCtrlC(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        lock (Gate)
        {
            var attached = false;
            try
            {
                _ = FreeConsole();
                attached = AttachConsole((uint)pid);
                if (!attached) return false;
                _ = SetConsoleCtrlHandler(IntPtr.Zero, true);   // the launcher itself must ignore the signal
                var sent = GenerateConsoleCtrlEvent(0 /* CTRL_C_EVENT */, 0);
                return sent;
            }
            catch { return false; }
            finally
            {
                if (attached) { _ = FreeConsole(); }
                try { _ = SetConsoleCtrlHandler(IntPtr.Zero, false); } catch { }
            }
        }
    }

    /// <summary>Politely closes a process with a window.</summary>
    public static bool TryCloseMainWindow(Process process)
    {
        try { return !process.HasExited && process.CloseMainWindow(); }
        catch { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetConsoleCtrlHandler(IntPtr handler, [MarshalAs(UnmanagedType.Bool)] bool add);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
}
