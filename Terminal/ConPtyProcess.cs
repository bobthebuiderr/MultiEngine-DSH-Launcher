using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DSHLauncher;

/// <summary>Owns a Windows pseudo-console. Closing it can block on older Windows builds, so release is done off-thread by the host.</summary>
internal sealed class SafePseudoConsoleHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafePseudoConsoleHandle() : base(true) { }
    protected override bool ReleaseHandle() { ClosePseudoConsole(handle); return true; }
    [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr hPC);
}

/// <summary>
/// Hosts a child process inside a native Windows pseudo-console (ConPTY). Every native handle is wrapped in a SafeHandle and
/// every failure path disposes everything created so far; failures report which API failed, its error code and the Windows build.
/// </summary>
internal sealed class ConPtyProcess : IDisposable
{
    private static readonly Logger Log = LogService.For("terminal");
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint STILL_ACTIVE = 259;
    /// <summary>ConPTY first shipped in Windows 10 version 1809.</summary>
    public const int MinimumBuild = 17763;

    private SafePseudoConsoleHandle? _console;
    private SafeProcessHandle? _process;
    private SafeProcessHandle? _thread;
    private SafeFileHandle? _inputWriteSide;
    private SafeFileHandle? _outputReadSide;
    private FileStream? _inputStream;
    private FileStream? _outputStream;
    private readonly object _writeGate = new();
    private bool _disposed;

    public int ProcessId { get; private set; }
    public Stream OutputStream => _outputStream ?? throw new ObjectDisposedException(nameof(ConPtyProcess));

    /// <summary>Whether this Windows version can host a pseudo-console, with the reason if not.</summary>
    public static bool IsSupported(out string reason)
    {
        if (!OperatingSystem.IsWindows()) { reason = "The embedded terminal requires Windows."; return false; }
        var build = Environment.OSVersion.Version.Build;
        if (build < MinimumBuild) { reason = $"The embedded terminal requires Windows 10 version 1809 (build {MinimumBuild}) or newer; this is build {build}."; return false; }
        if (NativeLibrary.TryLoad("kernel32.dll", out var kernel) && !NativeLibrary.TryGetExport(kernel, "CreatePseudoConsole", out _))
        { reason = "kernel32.dll does not export CreatePseudoConsole (the ConPTY API) on this system."; return false; }
        reason = "";
        return true;
    }

    public static ConPtyProcess Start(string executable, IEnumerable<string> arguments, string workingDirectory, IDictionary<string, string>? environment, short cols, short rows)
    {
        if (!IsSupported(out var reason)) throw new PlatformNotSupportedException(reason);
        var host = new ConPtyProcess();
        try { host.StartCore(executable, arguments, workingDirectory, environment, cols, rows); }
        catch { host.Dispose(); throw; }
        return host;
    }

    private static Win32Exception Failure(string api, int? errorCode = null)
    {
        var code = errorCode ?? Marshal.GetLastWin32Error();
        return new Win32Exception(code, $"{api} failed (error {code}, Windows build {Environment.OSVersion.Version.Build}).");
    }

    private void StartCore(string executable, IEnumerable<string> arguments, string workingDirectory, IDictionary<string, string>? environment, short cols, short rows)
    {
        // Resolve how to launch first: scripts go through the same validated planner as every other process.
        var plan = ProcessPlanner.Plan(executable, arguments);
        ProcessPlanner.Audit(plan, workingDirectory);
        var commandLine = plan.RawArguments != null
            ? CommandLine.QuoteArgument(plan.FileName) + " " + plan.RawArguments
            : CommandLine.Build(plan.FileName, plan.ArgumentList);

        var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = false };
        SafeFileHandle? inputRead = null, outputWrite = null;
        IntPtr attrList = IntPtr.Zero, envBlock = IntPtr.Zero;
        var attrListInitialised = false;
        try
        {
            if (!CreatePipe(out inputRead, out _inputWriteSide, ref sa, 0)) throw Failure("CreatePipe (input)");
            if (!CreatePipe(out _outputReadSide, out outputWrite, ref sa, 0)) throw Failure("CreatePipe (output)");

            var size = new COORD { X = Math.Max((short)20, cols), Y = Math.Max((short)5, rows) };
            var hr = CreatePseudoConsole(size, inputRead, outputWrite, 0, out var console);
            if (hr != 0) throw Failure("CreatePseudoConsole", hr);
            _console = new SafePseudoConsoleHandle();
            Marshal.InitHandle(_console, console);
            // The pseudo-console now owns its ends of the pipes; the parent's copies must be closed or EOF is never delivered.
            inputRead.Dispose(); inputRead = null;
            outputWrite.Dispose(); outputWrite = null;

            var attrSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);       // expected to fail with the required size
            if (attrSize == IntPtr.Zero) throw Failure("InitializeProcThreadAttributeList (size query)");
            attrList = Marshal.AllocHGlobal(attrSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize)) throw Failure("InitializeProcThreadAttributeList");
            attrListInitialised = true;
            if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _console.DangerousGetHandle(), (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw Failure("UpdateProcThreadAttribute");

            envBlock = BuildUnicodeEnvironmentBlock(environment);
            var si = new STARTUPINFOEX { StartupInfo = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFOEX>() }, lpAttributeList = attrList };
            var workDir = string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory;
            if (!CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, envBlock, workDir, ref si, out var pi))
                throw Failure($"CreateProcessW for '{Path.GetFileName(plan.FileName)}'");
            _process = new SafeProcessHandle(pi.hProcess, true);
            _thread = new SafeProcessHandle(pi.hThread, true);
            ProcessId = pi.dwProcessId;

            _inputStream = new FileStream(_inputWriteSide!, FileAccess.Write, 4096, false);
            _outputStream = new FileStream(_outputReadSide!, FileAccess.Read, 4096, false);
            Log.Info($"ConPTY process started: PID {ProcessId}, {cols}x{rows}.");
        }
        finally
        {
            // Runs on success and failure alike: nothing created here may outlive this method unless it was handed to a field.
            inputRead?.Dispose(); outputWrite?.Dispose();
            if (attrList != IntPtr.Zero) { if (attrListInitialised) DeleteProcThreadAttributeList(attrList); Marshal.FreeHGlobal(attrList); }
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
        }
    }

    public void Resize(short cols, short rows)
    {
        var console = _console;
        if (_disposed || console == null || console.IsInvalid || console.IsClosed) return;
        var hr = ResizePseudoConsole(console.DangerousGetHandle(), new COORD { X = Math.Max((short)20, cols), Y = Math.Max((short)5, rows) });
        if (hr != 0) Log.Debug($"ResizePseudoConsole failed (HRESULT 0x{hr:X8}).");
    }

    public void WriteInput(string text)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        lock (_writeGate)
        {
            if (_disposed || _inputStream == null) return;
            try { _inputStream.Write(bytes, 0, bytes.Length); _inputStream.Flush(); }
            catch (IOException ex) { Log.Debug("Terminal input write failed: " + ex.Message); }
            catch (ObjectDisposedException) { }
        }
    }

    public bool HasExited
    {
        get
        {
            var process = _process;
            if (process == null || process.IsClosed || process.IsInvalid) return true;
            return !GetExitCodeProcess(process, out var code) || code != STILL_ACTIVE;
        }
    }

    /// <summary>The process exit code once it has exited.</summary>
    public bool TryGetExitCode(out int exitCode)
    {
        exitCode = 0;
        var process = _process;
        if (process == null || process.IsClosed || process.IsInvalid) return false;
        if (!GetExitCodeProcess(process, out var code) || code == STILL_ACTIVE) return false;
        exitCode = unchecked((int)code);
        return true;
    }

    /// <summary>Completes with the exit code when the child exits (or null if the host is disposed first). The output pipe does not reliably close on child exit, so exit is detected by polling the process handle.</summary>
    public async Task<int?> WaitForExitAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            if (TryGetExitCode(out var code)) return code;
            try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return null; }
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 1. Terminate the child tree so nothing keeps the pseudo-console alive.
        try { if (ProcessId > 0 && !HasExited) { using var proc = Process.GetProcessById(ProcessId); proc.Kill(entireProcessTree: true); } } catch { }

        // 2. ClosePseudoConsole can block until its output has been drained (older Windows builds). The reader thread is still
        //    consuming the output stream, so close it on a worker and wait only briefly instead of freezing the UI thread.
        var console = _console; _console = null;
        if (console != null)
        {
            var closer = new Thread(() => { try { console.Dispose(); } catch { } }) { IsBackground = true, Name = "ConPTY close" };
            closer.Start();
            if (!closer.Join(TimeSpan.FromSeconds(3))) Log.Warn("ClosePseudoConsole did not return within 3 seconds; continuing shutdown.");
        }

        // 3. Streams (this also unblocks any thread still reading), then the raw handles, in a fixed order.
        lock (_writeGate) { try { _inputStream?.Dispose(); } catch { } _inputStream = null; }
        try { _outputStream?.Dispose(); } catch { } _outputStream = null;
        try { _inputWriteSide?.Dispose(); } catch { }
        try { _outputReadSide?.Dispose(); } catch { }
        try { _thread?.Dispose(); } catch { }
        try { _process?.Dispose(); } catch { }
    }

    private static IntPtr BuildUnicodeEnvironmentBlock(IDictionary<string, string>? overrides)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string k && entry.Value is string v) merged[k] = v;
        merged["TERM"] = "xterm-256color";
        merged["COLORTERM"] = "truecolor";
        merged["PYTHONUTF8"] = "1";
        merged["PYTHONIOENCODING"] = "utf-8";
        if (overrides != null) foreach (var kv in overrides) merged[kv.Key] = kv.Value;
        var sb = new StringBuilder();
        foreach (var kv in merged) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        sb.Append('\0');
        return Marshal.StringToHGlobalUni(sb.ToString());
    }

    [StructLayout(LayoutKind.Sequential)] private struct COORD { public short X; public short Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFO { public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle; public int dwX; public int dwY; public int dwXSize; public int dwYSize; public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute; public int dwFlags; public short wShowWindow; public short cbReserved2; public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);
    [DllImport("kernel32.dll")] private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);
    [DllImport("kernel32.dll")] private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);
}
