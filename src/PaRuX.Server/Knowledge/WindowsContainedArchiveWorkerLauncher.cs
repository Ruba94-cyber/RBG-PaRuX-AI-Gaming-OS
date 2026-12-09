using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Windows OS-contained archive worker launcher. Runs PaRuX.Server --archive-worker inside a
/// per-attempt Job Object (256 MiB hard memory cap, active-process limit 1, UI restrictions,
/// kill-on-close), with anonymous stdin/stdout pipes only, NUL stderr, scrubbed environment,
/// PARUX_CORPORATE=1 offline guard, and Gaming hard-off cancellation.
/// </summary>
internal sealed class WindowsContainedArchiveWorkerLauncher : IArchiveWorkerSupervisorLauncher
{
    internal static readonly WindowsContainedArchiveWorkerLauncher Shared = new();

    private const long MemoryLimitBytes = 256L * 1024 * 1024;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint StartfUseShowWindow = 0x00000001;
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitTimeout = 0x00000102;
    private const uint Infinite = 0xFFFFFFFF;

    public async Task<ArchiveWorkerLaunchOutcome> LaunchAsync(
        Guid identity,
        ArchiveWorkerHandoff handoff,
        CancellationToken workCancellation,
        CancellationToken cleanupDeadline)
    {
        ArgumentNullException.ThrowIfNull(handoff);
        if (!OperatingSystem.IsWindows())
            return ArchiveWorkerLaunchOutcome.RefusedCleanly;

        GamingChildScope? gamingScope = GamingChildGate.Ambient;
        if (workCancellation.IsCancellationRequested || (gamingScope?.IsClosed ?? false) || (gamingScope?.Token.IsCancellationRequested ?? false))
            return ArchiveWorkerLaunchOutcome.RefusedCleanly;
        if (gamingScope is not null)
        {
            try { _ = gamingScope.Capture(); }
            catch (UnavailableDuringGamingException) { return ArchiveWorkerLaunchOutcome.RefusedCleanly; }
        }

        if (!TryResolveWorkerCommand(out string executable, out string arguments))
            return ArchiveWorkerLaunchOutcome.RefusedCleanly;

        IntPtr job = IntPtr.Zero;
        IntPtr attributes = IntPtr.Zero;
        IntPtr handleList = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;
        SafeFileHandle? childStdinRead = null;
        SafeFileHandle? parentStdinWrite = null;
        SafeFileHandle? childStdoutWrite = null;
        SafeFileHandle? parentStdoutRead = null;
        SafeFileHandle? nulStderr = null;
        PROCESS_INFORMATION process = default;
        bool processCreated = false;
        bool attributeListInitialized = false;
        bool transferred = false;

        try
        {
            if (!CreateAnonymousPipe(out childStdinRead, out parentStdinWrite, inheritRead: true, inheritWrite: false) ||
                !CreateAnonymousPipe(out parentStdoutRead, out childStdoutWrite, inheritRead: false, inheritWrite: true))
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;

            var inheritable = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = true
            };
            nulStderr = CreateFileW("NUL", 0x40000000 /*GENERIC_WRITE*/ | 0x80000000 /*GENERIC_READ*/,
                3, ref inheritable, 3 /*OPEN_EXISTING*/, 0x80, IntPtr.Zero);
            if (nulStderr.IsInvalid)
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;

            job = CreateContainmentJob();
            if (job == IntPtr.Zero)
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;

            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;
            attributeListInitialized = true;

            handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleList, 0, childStdinRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size, childStdoutWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, nulStderr.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(0x20002), handleList,
                    new IntPtr(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero))
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;

            var startup = new STARTUPINFOEX();
            startup.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            startup.StartupInfo.dwFlags = unchecked((int)(StartfUseStdHandles | StartfUseShowWindow));
            startup.StartupInfo.wShowWindow = 0;
            startup.StartupInfo.hStdInput = childStdinRead.DangerousGetHandle();
            startup.StartupInfo.hStdOutput = childStdoutWrite.DangerousGetHandle();
            startup.StartupInfo.hStdError = nulStderr.DangerousGetHandle();
            startup.lpAttributeList = attributes;

            environment = BuildEnvironment();
            var commandLine = new StringBuilder(Quote(executable)).Append(' ').Append(arguments);

            if (workCancellation.IsCancellationRequested || (gamingScope?.Token.IsCancellationRequested ?? false))
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;

            // Listed in GamingHardOffProcessLaunchAllowList.txt (STOPPED-BY-HARDOFF).
            bool CreateProcessW(string app, StringBuilder line, IntPtr procAttr, IntPtr threadAttr, bool inherit, uint flags, IntPtr env, string cwd, ref STARTUPINFOEX info, out PROCESS_INFORMATION created) =>
                NativeCreateProcess(app, line, procAttr, threadAttr, inherit, flags, env, cwd, ref info, out created);
            if (!CreateProcessW(executable, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateSuspended | CreateNoWindow,
                    environment, AppContext.BaseDirectory, ref startup, out process))
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;
            processCreated = true;

            // Close child pipe ends in parent immediately so EOF is observed cleanly when either side closes.
            childStdinRead.Dispose(); childStdinRead = null;
            childStdoutWrite.Dispose(); childStdoutWrite = null;
            nulStderr.Dispose(); nulStderr = null;

            if (!AssignProcessToJobObject(job, process.hProcess))
                return await StopProvisionalAsync(process.hProcess, assignedJob: IntPtr.Zero, cleanupDeadline).ConfigureAwait(false);
            if (workCancellation.IsCancellationRequested || (gamingScope?.IsClosed ?? false)
                || (gamingScope?.Token.IsCancellationRequested ?? false) || ResumeThread(process.hThread) == uint.MaxValue)
                return await StopProvisionalAsync(process.hProcess, assignedJob: job, cleanupDeadline).ConfigureAwait(false);

            CloseHandle(process.hThread);
            process.hThread = IntPtr.Zero;

            var lease = new WindowsArchiveWorkerDuplexLease(
                identity,
                parentStdinWrite,
                parentStdoutRead,
                job,
                process.hProcess,
                gamingScope,
                workCancellation);

            // Ownership of parentStdinWrite, parentStdoutRead, job, and process.hProcess moved into lease.
            parentStdinWrite = null;
            parentStdoutRead = null;
            job = IntPtr.Zero;
            process.hProcess = IntPtr.Zero;

            if (!handoff.TryTransfer(lease))
            {
                await lease.StopAndDisposeAsync(stop: true, cleanupDeadline).ConfigureAwait(false);
                return ArchiveWorkerLaunchOutcome.RefusedCleanly;
            }

            transferred = true;
            return ArchiveWorkerLaunchOutcome.Transferred;
        }
        finally
        {
            if (!transferred && processCreated && process.hProcess != IntPtr.Zero)
            {
                try { TerminateProcess(process.hProcess, 1); } catch { }
            }
            childStdinRead?.Dispose();
            parentStdinWrite?.Dispose();
            childStdoutWrite?.Dispose();
            parentStdoutRead?.Dispose();
            nulStderr?.Dispose();
            if (process.hThread != IntPtr.Zero) CloseHandle(process.hThread);
            if (process.hProcess != IntPtr.Zero) CloseHandle(process.hProcess);
            if (job != IntPtr.Zero) CloseHandle(job);
            if (attributes != IntPtr.Zero)
            {
                if (attributeListInitialized) DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
        }
    }

    private static Task<ArchiveWorkerLaunchOutcome> StopProvisionalAsync(IntPtr process, IntPtr assignedJob,
        CancellationToken cleanupDeadline)
        => ArchiveWorkerProvisionalCleanup.StopAndObserveAsync(
            () =>
            {
                if (assignedJob == IntPtr.Zero || !TerminateJobObject(assignedJob, 1))
                    _ = TerminateProcess(process, 1);
            },
            () => process == IntPtr.Zero ? ArchiveWorkerExitObservation.Unknown :
                WaitForSingleObject(process, 0) switch
                {
                    WaitObject0 => ArchiveWorkerExitObservation.Exited,
                    WaitTimeout => ArchiveWorkerExitObservation.Pending,
                    _ => ArchiveWorkerExitObservation.Unknown
                }, cleanupDeadline);

    internal static bool TryResolveWorkerCommand(out string executable, out string arguments) =>
        TryResolveWorkerCommand(AppContext.BaseDirectory, FindDotnetHost, out executable, out arguments);

    // Keep host discovery at the Windows entry point while allowing the
    // command selection and quoting rules to be exercised without a launch.
    internal static bool TryResolveWorkerCommand(string baseDir, Func<string?> findDotnetHost,
        out string executable, out string arguments)
    {
        string serverExe = Path.Combine(baseDir, "PaRuX.Server.exe");
        if (File.Exists(serverExe))
        {
            executable = serverExe;
            arguments = "--archive-worker";
            return true;
        }
        string serverDll = Path.Combine(baseDir, "PaRuX.Server.dll");
        if (File.Exists(serverDll))
        {
            string? dotnetExe = findDotnetHost();
            if (!string.IsNullOrEmpty(dotnetExe))
            {
                executable = dotnetExe;
                arguments = Quote(serverDll) + " --archive-worker";
                return true;
            }
        }
        executable = string.Empty;
        arguments = string.Empty;
        return false;
    }

    private static string? FindDotnetHost()
    {
        string? proc = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(proc) &&
            string.Equals(Path.GetFileName(proc), "dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(proc))
            return proc;

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            string candidate = Path.Combine(dotnetRoot, "dotnet.exe");
            if (File.Exists(candidate)) return candidate;
        }

        string programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        if (File.Exists(programFiles)) return programFiles;

        return null;
    }

    internal static Dictionary<string, string> BuildScrubbedEnvironmentMap()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SYSTEMROOT"] = windows,
            ["WINDIR"] = windows,
            ["COMSPEC"] = Path.Combine(system32, "cmd.exe"),
            ["PATH"] = system32,
            ["DOTNET_EnableDiagnostics"] = "0",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["PARUX_CORPORATE"] = "1",
            ["PARUX_ARCHIVE_WORKER"] = "1"
        };
        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(dotnetRoot))
            env["DOTNET_ROOT"] = dotnetRoot;
        return env;
    }

    private static IntPtr BuildEnvironment()
    {
        Dictionary<string, string> env = BuildScrubbedEnvironmentMap();
        var block = new StringBuilder();
        foreach (KeyValuePair<string, string> entry in env)
            block.Append(entry.Key).Append('=').Append(entry.Value).Append('\0');
        block.Append('\0');
        byte[] bytes = Encoding.Unicode.GetBytes(block.ToString());
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private static bool CreateAnonymousPipe(
        out SafeFileHandle readHandle,
        out SafeFileHandle writeHandle,
        bool inheritRead,
        bool inheritWrite)
    {
        var sa = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            bInheritHandle = true
        };
        if (!CreatePipe(out readHandle, out writeHandle, ref sa, 64 * 1024))
            return false;

        if (!inheritRead && !SetHandleInformation(readHandle, HandleFlagInherit, 0))
        {
            readHandle.Dispose();
            writeHandle.Dispose();
            return false;
        }
        if (!inheritWrite && !SetHandleInformation(writeHandle, HandleFlagInherit, 0))
        {
            readHandle.Dispose();
            writeHandle.Dispose();
            return false;
        }
        return true;
    }

    private static IntPtr CreateContainmentJob()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var extended = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        extended.BasicLimitInformation.LimitFlags =
            0x2000 /*KILL_ON_JOB_CLOSE*/ |
            0x0008 /*ACTIVE_PROCESS*/ |
            0x0100 /*PROCESS_MEMORY*/ |
            0x0200 /*JOB_MEMORY*/ |
            0x0400 /*DIE_ON_UNHANDLED_EXCEPTION*/;
        extended.BasicLimitInformation.ActiveProcessLimit = 1;
        extended.ProcessMemoryLimit = (UIntPtr)(ulong)MemoryLimitBytes;
        extended.JobMemoryLimit = (UIntPtr)(ulong)MemoryLimitBytes;
        if (!SetJob(job, 9, extended))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }

        // Deny clipboard, desktop switching, display/system-parameter changes, global atoms, and USER handles.
        var ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = 0x000000FF };
        if (!SetJob(job, 4, ui))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }
        return job;
    }

    private static bool SetJob<T>(IntPtr job, uint infoClass, T value) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, buffer, false);
            return SetInformationJobObject(job, infoClass, buffer, (uint)size);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string Quote(string value) =>
        value.Contains(' ') || value.Contains('"') ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;

    private sealed class WindowsArchiveWorkerDuplexLease : IArchiveWorkerDuplexLease
    {
        private readonly FileStream _request;
        private readonly FileStream _output;
        private readonly IntPtr _job;
        private readonly IntPtr _process;
        private readonly CancellationTokenRegistration _workReg;
        private readonly CancellationTokenRegistration _gamingReg;
        private int _disposed;

        internal WindowsArchiveWorkerDuplexLease(
            Guid identity,
            SafeFileHandle stdinWrite,
            SafeFileHandle stdoutRead,
            IntPtr job,
            IntPtr process,
            GamingChildScope? gamingScope,
            CancellationToken workCancellation)
        {
            Identity = identity;
            _request = new FileStream(stdinWrite, FileAccess.Write, bufferSize: 16 * 1024, isAsync: false);
            _output = new FileStream(stdoutRead, FileAccess.Read, bufferSize: 16 * 1024, isAsync: false);
            _job = job;
            _process = process;
            _workReg = workCancellation.Register(static state => ((WindowsArchiveWorkerDuplexLease)state!).KillJob(), this);
            if (gamingScope is not null)
                _gamingReg = gamingScope.Token.Register(static state => ((WindowsArchiveWorkerDuplexLease)state!).KillJob(), this);
        }

        public Guid Identity { get; }
        public Stream Request => _request;
        public Stream Output => _output;

        public async Task CompleteRequestAsync(CancellationToken cancellationToken)
        {
            await _request.FlushAsync(cancellationToken).ConfigureAwait(false);
            _request.Dispose();
        }

        public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uint wait = WaitForSingleObject(_process, 0);
                if (wait == WaitObject0)
                    return GetExitCodeProcess(_process, out uint exitCode) ? unchecked((int)exitCode) : -1;
                if (wait != WaitTimeout)
                    return -1;
                await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task StopAndDisposeAsync(bool stop, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            try { _workReg.Dispose(); } catch { }
            try { _gamingReg.Dispose(); } catch { }

            try { _request.Dispose(); } catch { }
            try { _output.Dispose(); } catch { }

            bool exited = false;
            try
            {
                if (stop)
                    TerminateJobObject(_job, 1);

                while (!cancellationToken.IsCancellationRequested)
                {
                    uint wait = WaitForSingleObject(_process, 0);
                    if (wait == WaitObject0)
                    {
                        exited = true;
                        break;
                    }
                    if (wait != WaitTimeout) break;
                    try { await Task.Delay(15, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                if (!exited)
                    exited = WaitForSingleObject(_process, 0) == WaitObject0;
            }
            finally
            {
                CloseHandle(_process);
                CloseHandle(_job);
            }
            if (!exited)
                throw new TimeoutException("Contained archive worker process did not exit within cleanup budget.");
        }

        private void KillJob()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try { TerminateJobObject(_job, 1); } catch { }
            }
        }
    }

    // ---- Win32 P/Invokes ----

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
    {
        public uint UIRestrictionsClass;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe,
        ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, uint JobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue,
        IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeCreateProcess(string lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
