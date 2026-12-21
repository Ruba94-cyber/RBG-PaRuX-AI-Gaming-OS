using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Keeps every native AI child tied to Core lifetime.</summary>
internal static class ChildProcessJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    private static readonly IntPtr Handle = Create();

    private static IntPtr Create()
    {
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE }
            };
            uint size = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            return SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, size) ? job : IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// True only when the child is really bound to the kill-on-close job. A missing job or a failed
    /// assignment is reported (never silently ignored): the child could then outlive Core, which is
    /// why ownership never trusts a runtime this session did not itself launch and record.
    /// </summary>
    public static bool Assign(Process process)
    {
        if (Handle == IntPtr.Zero)
        {
            Trace.TraceWarning("PaRuX child-process job object is unavailable; child processes are not bound to Core lifetime.");
            return false;
        }
        try
        {
            if (AssignProcessToJobObject(Handle, process.Handle)) return true;
            Trace.TraceWarning("PaRuX could not assign pid " + process.Id + " to the child-process job (Win32 error "
                + Marshal.GetLastWin32Error() + ").");
            return false;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("PaRuX child-process job assignment failed: " + ex.Message);
            return false;
        }
    }
}

/// <summary>
/// Native local-AI lifecycle. Text/media transitions remain serialized. Arbitrary managed text
/// loads may use llama.cpp router mode when a useful VRAM-safe pool exists; router mode is accepted
/// only after CLI capability detection and a real one-token forwarding self-test. Any failure falls
/// back to the established single-model path in the same request.
/// </summary>
public sealed class LocalAiProcessManager
{
    private int _vramMibOverrideForTests = -1;

    public LocalAiProcessManager() { }

    internal LocalAiProcessManager(int vramMibOverrideForTests)
    {
        if (vramMibOverrideForTests < 0) throw new ArgumentOutOfRangeException(nameof(vramMibOverrideForTests));
        _vramMibOverrideForTests = vramMibOverrideForTests;
    }

    /// <summary>The adapter inventory behind the CPU-only launch decision. Production reads DXGI; tests inject a fixed one.</summary>
    internal Func<GpuInventoryStatus> InventoryProbe { get; set; } = () => new GpuInventoryService().GetStatus();

    /// <summary>Corporate RAM admission uses a live OS sample. Launch-order tests supply fixed
    /// snapshots so their simulated device behavior is independent of test-host memory pressure.</summary>
    internal Func<SystemRamSnapshot?> CorporateRamSnapshot { get; set; } = ExecutionResourceGuard.TryGetSystemRamSnapshot;

    /// <summary>Test seam: when set, a launch reports this result instead of starting a process, so the arguments the
    /// planner chose can be asserted. Production code never sets it.</summary>
    internal Func<string, IReadOnlyList<string>, RuntimeResult>? LaunchInterceptForTests { get; set; }

    /// <summary>Gaming Mode shutdown retry state. The Gaming guard drives it and the runtime status reports it.</summary>
    internal GamingShutdownRetry GamingShutdown { get; } = new();

    /// <summary>On-demand AI child groups (retrieval servers, avatar, CLIP judge) that the Gaming guard stops with the runtime.</summary>
    internal GamingHardOffRegistry HardOff { get; } = new();

    /// <summary>Test seam: replaces the text health probe for this instance. The canonical ports belong to whatever else runs
    /// on the host, so a test of another behaviour can fix the precondition. Production code never sets it.</summary>
    internal Func<CancellationToken, Task<bool>>? TextHealthProbeForTests { get; set; }

    /// <summary>Test seam: replaces the media health probe for this instance. See <see cref="TextHealthProbeForTests"/>.</summary>
    internal Func<CancellationToken, Task<bool>>? MediaHealthProbeForTests { get; set; }

    /// <summary>Test seam: replaces the post-health output sanity probe for this instance. Production code never sets it.</summary>
    internal Func<CancellationToken, Task<RuntimeOutputSanity.Verdict>>? TextOutputSanityProbeForTests { get; set; }

    /// <summary>Test seam: substitutes router capability detection while keeping the pool launch itself real.</summary>
    internal Func<string, string, CancellationToken, Task<bool>>? HotModelRouterSupportProbeForTests { get; set; }

    /// <summary>Test seam: substitutes the post-launch route check while keeping the pool launch itself real.</summary>
    internal Func<string, CancellationToken, Task<bool>>? HotModelRouteValidationProbeForTests { get; set; }

    /// <summary>One entry per attempt of the most recent text start (the launch ladder), empty before any start.</summary>
    public IReadOnlyList<string> LastTextLaunchTrace => _lastTextLaunchTrace;
    private IReadOnlyList<string> _lastTextLaunchTrace = [];

    /// <summary>
    /// Why the most recent text launch used the flags it did (one line per decision, with the reason), or the reason no plan
    /// was applied. Empty before any start. Every speed statement in it is labelled unmeasured.
    /// </summary>
    public string LastLaunchPlanExplanation => _lastLaunchPlanExplanation;
    private volatile bool _corporateBusyAdmission;
    /// <summary>True while the resident Corporate text model was admitted "busy" (it fits only because Windows can page idle programs out).</summary>
    internal bool CorporateBusyAdmission => _corporateBusyAdmission;

    private static string? _lastTextRequestedGpuLayers;

    /// <summary>What the offload actually looked like at the latest text load, parsed from llama-server's own log
    /// (stdout+stderr of the current launch). The requested <c>--gpu-layers</c> rides along but is only a request.
    /// <paramref name="vramUsedMib"/> is the whole-card used VRAM the caller sampled, when known.</summary>
    internal RuntimeTextLoadReport ReadTextLoadReport(int? vramUsedMib)
    {
        string text = string.Empty;
        foreach (string name in new[] { "llama-server.stderr.log", "llama-server.stdout.log" })
        {
            try
            {
                string path = Path.Combine(LocalAiPaths.LogsPath, name);
                if (!File.Exists(path)) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text += reader.ReadToEnd() + "\n";
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        RuntimeTextLoadReport report = LlamaLoadLogParser.Parse(text, Volatile.Read(ref _lastTextRequestedGpuLayers));
        report.VramUsedMib = vramUsedMib;
        return report;
    }
    private string _lastLaunchPlanExplanation = string.Empty;

    /// <summary>How the current text runtime was launched, kept so a switch that fails can restore it. Cleared on every stop.</summary>
    private TextLaunchSnapshot? _lastTextLaunch;

    private sealed record TextLaunchSnapshot(string ModelPath, string Executable, string RuntimeDirectory,
        IReadOnlyList<string> Arguments, string ProfileLabel, LlamaPerformanceProfileDto? LaunchProfile, long VramHeldBytes = 0);

    /// <summary>Client for the output sanity probe. It has no timeout of its own because the probe bounds itself.</summary>
    private static readonly HttpClient OutputSanityHttp = new(ManagedRuntimePeers.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    private static TextLaunchBinding? _textLaunchIdentity;
    private static readonly object TextLaunchProofGate = new();

    /// <summary>
    /// The identity (PID + creation time + image path) of the text runtime PaRuX itself launched, captured
    /// right after Process.Start. This - not the PID file, which only checks the process NAME and so
    /// accepts any recycled PID that happens to be a llama-server - is what connected-peer attestation
    /// trusts. If the capture fails the record is cleared, so attestation refuses rather than guesses.
    /// </summary>
    internal static void RecordTextLaunchIdentity(int processId) => RecordTextLaunchIdentity(processId, null);

    /// <summary>
    /// Same as <see cref="RecordTextLaunchIdentity(int)"/>, additionally binding the versioned launch
    /// descriptor derived from the exact argv/environment handed to that process. Identity and
    /// descriptor are published as one immutable record, so a reader can never pair one launch's
    /// identity with another launch's arguments.
    /// </summary>
    internal static TextLaunchBinding? RecordTextLaunchIdentity(int processId, TextLaunchDescriptor? descriptor,
        IReadOnlyList<HotModelPoolCatalog.Entry>? launchedPoolEntries = null, string? descriptorRefusal = null,
        int contextProbePort = 0, object? contextProbeWitness = null, VisionTextLaunchProof? vision = null,
        bool mediaAssistantLaunch = false)
    {
        TextLaunchBinding? started = ConnectedPeerAttestation.TryCaptureIdentity(processId) is { } captured
            ? new TextLaunchBinding(captured, descriptor, launchedPoolEntries, descriptorRefusal,
                contextProbePort, contextProbeWitness, vision, mediaAssistantLaunch) : null;
        lock (TextLaunchProofGate)
        {
            Volatile.Write(ref _verifiedTextModelProof, null);
            Volatile.Write(ref _textLaunchIdentity, started);
        }
        return started;
    }

    /// <summary>
    /// The launch descriptor of the text runtime THIS Core session launched, returned only while that
    /// exact process (PID + creation time + image) is still alive. Null when there is no record, the
    /// process was replaced/recycled, the launch was a router/unsupported argv, or Core restarted -
    /// every consumer must treat null as "actual launch unknown" and fail closed.
    /// </summary>
    internal static TextLaunchDescriptor? GetVerifiedTextLaunchDescriptor(IPeerProcessInspector? inspector = null) =>
        GetVerifiedTextLaunchBinding(inspector)?.Descriptor;

    internal static TextLaunchBinding? GetVerifiedTextLaunchBinding(IPeerProcessInspector? inspector = null)
    {
        TextLaunchBinding? recorded = ReadTextLaunchBinding();
        return recorded?.Descriptor is not null && recorded.VerifyStillCurrent(ReadTextLaunchBinding, inspector)
            ? recorded : null;
    }

    internal static TextLaunchBinding? ReadTextLaunchBinding() => Volatile.Read(ref _textLaunchIdentity);

    /// <summary>
    /// Whether an executable image lives under PaRuX's own runtime root. On Windows both sides are compared as final
    /// (symlink, junction and subst resolved) paths, so a link cannot make an outside image look like PaRuX's runtime.
    /// Failing to resolve either side means "not under the root", and therefore never a kill.
    /// </summary>
    private static bool IsImageUnderRuntimeRoot(string image)
    {
        if (!OperatingSystem.IsWindows()) return IsUnderDirectory(image, LocalAiPaths.RuntimeRoot);
        try
        {
            string? root = ResolveFinalPath(Path.GetFullPath(LocalAiPaths.RuntimeRoot));
            string? resolved = ResolveFinalPath(Path.GetFullPath(image));
            if (root is null || resolved is null) return false;
            root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return resolved.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Final on-disk path of an existing file or directory (GetFinalPathNameByHandle), or null.</summary>
    internal static string? ResolveFinalPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        const uint FileShareAll = 0x7;           // read | write | delete
        const uint OpenExisting = 3;
        const uint BackupSemantics = 0x02000000; // required to open directories
        IntPtr handle = CreateFileW(path, 0, FileShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle == new IntPtr(-1)) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) return null;
            if (length >= buffer.Capacity)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= buffer.Capacity) return null;
            }
            string resolved = buffer.ToString();
            if (resolved.StartsWith("\\\\?\\UNC\\", StringComparison.Ordinal)) return "\\\\" + resolved[8..];
            return resolved.StartsWith("\\\\?\\", StringComparison.Ordinal) ? resolved[4..] : resolved;
        }
        finally { CloseHandle(handle); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr file, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    internal static void ClearTextLaunchIdentity()
    {
        lock (TextLaunchProofGate)
        {
            Volatile.Write(ref _textLaunchIdentity, null);
            Volatile.Write(ref _verifiedTextModelProof, null);
            // SEC-F01: the key belongs to the launch it was issued for; a stopped or failed runtime has none.
            ManagedRuntimeCredentials.RetireText();
        }
    }

    /// <summary>
    /// PID of the text runtime THIS Core session launched, re-verified against the live process
    /// (creation time + image path), or null. A PID file alone proves nothing: it checks only the
    /// process name, so a recycled PID owned by any llama-server would pass. Null means "not
    /// verified", which every ownership decision treats as not owned.
    /// </summary>
    internal static int? GetVerifiedTextLaunchProcessId(IPeerProcessInspector? inspector = null)
    {
        TextLaunchBinding? recorded = ReadTextLaunchBinding();
        return recorded is not null && recorded.VerifyStillCurrent(ReadTextLaunchBinding, inspector)
            ? recorded.Identity.ProcessId : null;
    }

    internal static bool TryGetTextLaunchIdentity(out ExpectedPeerIdentity identity)
    {
        TextLaunchBinding? recorded = Volatile.Read(ref _textLaunchIdentity);
        identity = recorded?.Identity ?? default;
        return recorded is not null;
    }

    private static ExactTextModelProof? _verifiedTextModelProof;

    private static int TextPort => LocalAiPaths.TextPort;
    private const int MediaPort = 8188;
    internal int MediaPortForTests { get; set; } = MediaPort;
    internal Func<CancellationToken, Task<bool>>? FreeMediaCachedModelsForTests { get; set; }
    // A sleeping llama-server keeps the process alive but unloads the model. On a 27B profile
    // that turns the next message into another minute-scale cold load while the UI misleadingly
    // looks ready. Keep the selected text model resident until an explicit media/game/OFF
    // transition releases it; those paths already stop text before claiming the GPU.
    private const int WarmTextKeepAliveSeconds = -1;
    private static string TextEndpoint => "http://127.0.0.1:" + TextPort;
    /// <summary>Loopback URL of the resident text runtime (read-only; used by the Model Arena runner).</summary>
    public string TextEndpointUrl => TextEndpoint;
    private static readonly string MediaEndpointUrl = "http://127.0.0.1:" + MediaPort;
    private string CurrentMediaEndpointUrl => MediaPortForTests == MediaPort
        ? MediaEndpointUrl
        : "http://127.0.0.1:" + MediaPortForTests;
    internal const string MediaAssistantProfileLabel = "Qwen3.5-4B media assistant";
    private const string LegacyMediaAssistantProfileLabel = "Qwen3.5-4B Uncensored media assistant";

    // Legacy profiles are recognizable for cleanup, never for reuse as the standard assistant.
    internal static bool IsMediaAssistantProfile(string? profile) =>
        profile is MediaAssistantProfileLabel or LegacyMediaAssistantProfileLabel;

    internal static bool CanReuseStandardMediaAssistant(string? profile, string? activeModel, string standardModel) =>
        profile == MediaAssistantProfileLabel && File.Exists(standardModel) &&
        IsExactCorporateCpuModelPath(activeModel, standardModel);
    // A live llama-server under heavy prompt-processing load (large context, GPU offload short of
    // ideal) can leave its HTTP listener thread starved for several seconds before it answers even
    // a trivial /health GET. Confirmed live: a real coding-agent task on a borderline-VRAM 27B
    // profile pinned every CPU core, and /health calls at the old 5s timeout intermittently timed
    // out mid-request - IsTextHealthyAsync then reported the process unhealthy, EnsureReadyAsync
    // stopped and relaunched it, and the in-flight prompt processing was thrown away and restarted
    // from scratch. 20s gives a genuinely busy-but-alive process room to answer without weakening
    // the check: a process that is truly hung or dead still fails immediately (connection refused),
    // and the outer six-minute EnsureReadyTimeout still bounds the whole operation.
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    /// <summary>Attested client that also carries the SEC-F01 runtime key, for text routes that need it (/props).</summary>
    private static readonly HttpClient TextHttp = new(ManagedRuntimePeers.CreateHandler()) { Timeout = TimeSpan.FromSeconds(20) };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record RuntimeResult(bool Success, string Message)
    {
        internal ManagedProcessRecord? PrewarmStartedProcess { get; init; }
        internal TextLaunchBinding? OwnedTextLaunch { get; init; }
        internal Func<bool>? ExplicitMediaIdleStillOwned { get; init; }
    }

    /// <summary>
    /// Smallest NVIDIA VRAM, in MiB, that qualifies for the CUDA flagship profile. nvidia-smi reports
    /// MiB and a nominal 12 GB card can report slightly under 12288 MiB, so the bar is 12000.
    /// </summary>
    internal const int HeavyGpuVramThresholdMib = 12000;

    /// <summary>
    /// The same 12 GB bar for DXGI, which reports dedicated video memory in bytes: a full 12 GiB. The two
    /// are deliberately different numbers: the MiB bar admits cards that the byte bar would refuse.
    /// </summary>
    internal const long HeavyGpuDedicatedVramThresholdBytes = 12L * 1024 * 1024 * 1024;

    /// <summary>
    /// Whether the heavy tier applies. It is decided from the same inventory the launch reads (see <see cref="TextLaunchTierSelector"/>),
    /// so the status line and the launch cannot disagree about the GPU.
    /// </summary>
    public async Task<bool> HasHeavyGpuAsync(CancellationToken ct)
    {
        TextLaunchTier tier = TextLaunchTierSelector.Select(InventoryProbe(), await GetVramMibAsync(ct).ConfigureAwait(false));
        if (tier.HeavyGpu) return true;
        if (tier.VramMib > 0) LogGpuDetection("Found GPU(s) but the largest reports only " + tier.VramMib + " MiB VRAM from " + tier.VramSource + "; falling back to the small model.");
        return false;
    }

    /// <summary>
    /// Whether an NVIDIA device has the VRAM for the CUDA build, judged by nvidia-smi alone. Every decision that selects the CUDA build or a
    /// text-cuda backend key uses this. <see cref="HasHeavyGpuAsync"/> also admits a DXGI-judged AMD or Intel card for the Vulkan build,
    /// which must never be read as CUDA.
    /// </summary>
    public async Task<bool> HasCudaHeavyGpuAsync(CancellationToken ct) =>
        await GetVramMibAsync(ct).ConfigureAwait(false) >= HeavyGpuVramThresholdMib;

    /// <summary>
    /// How long a VRAM probe is reused. Installed VRAM cannot change between two requests to the
    /// same process except when a user physically attaches or removes an external GPU, so the TTL
    /// is short enough that an eGPU hot-plug is still noticed on its own without a restart, and
    /// long enough that the probe leaves the per-request path entirely.
    /// </summary>
    internal static readonly TimeSpan VramProbeTtl = TimeSpan.FromSeconds(30);

    private static readonly SemaphoreSlim VramProbeGate = new(1, 1);
    private static int _cachedVramMib;
    private static long _cachedVramProbedTicks;   // 0 = never probed
    internal IDisposable OverrideVramMibForTests(int mib)
    {
        if (mib < 0) throw new ArgumentOutOfRangeException(nameof(mib));
        return new VramOverrideScope(this, mib);
    }

    private sealed class VramOverrideScope : IDisposable
    {
        private readonly LocalAiProcessManager _process;
        private readonly int _previous;
        private bool _disposed;

        internal VramOverrideScope(LocalAiProcessManager process, int mib)
        {
            _process = process;
            _previous = Interlocked.Exchange(ref process._vramMibOverrideForTests, mib);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Exchange(ref _process._vramMibOverrideForTests, _previous);
        }
    }

    /// <summary>Forces the next call to probe again - for an explicit "re-detect my hardware"
    /// action, and so tests never inherit another test's cached probe.</summary>
    internal static void InvalidateVramCache() => Volatile.Write(ref _cachedVramProbedTicks, 0);

    /// <summary>
    /// Cached in front of <see cref="ProbeVramMibAsync"/> because this sits on the routed chat
    /// path: SmartRouterService resolves a role on every request, that calls
    /// RuntimeManagerService.GetStatusAsync, and this was underneath it. On a machine with no
    /// NVIDIA device all three nvidia-smi candidates fail, and each failure also appended to
    /// gpu-detect.log - measured at ~109 ms of subprocess spawning plus a disk write on every
    /// single chat request, for a value that cannot change between two requests.
    /// </summary>
    public async Task<int> GetVramMibAsync(CancellationToken ct)
    {
        int scopedVram = Volatile.Read(ref _vramMibOverrideForTests);
        if (scopedVram >= 0) return scopedVram;
        if (TryGetCachedVramMib(out int cached)) return cached;

        // Stale-while-revalidate: once a probe has succeeded, an expired value is still returned immediately and
        // refreshed off the request path. Every 30 s the synchronous nvidia-smi spawn (80-100 ms, measured as the
        // r.status spike in the chat phase trace) otherwise landed in front of one unlucky first token.
        if (Volatile.Read(ref _cachedVramProbedTicks) != 0 && Volatile.Read(ref _cachedVramMib) > 0
            && VramProbeGate.Wait(0))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    int refreshed = await ProbeVramMibAsync(CancellationToken.None).ConfigureAwait(false);
                    Volatile.Write(ref _cachedVramMib, refreshed);
                    Volatile.Write(ref _cachedVramProbedTicks, DateTime.UtcNow.Ticks);
                }
                catch { }
                finally { VramProbeGate.Release(); }
            });
            return Volatile.Read(ref _cachedVramMib);
        }
        if (Volatile.Read(ref _cachedVramProbedTicks) != 0 && Volatile.Read(ref _cachedVramMib) > 0)
            return Volatile.Read(ref _cachedVramMib);

        await VramProbeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-check: another request may have probed while this one waited for the gate.
            if (TryGetCachedVramMib(out cached)) return cached;

            int probed = await ProbeVramMibAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref _cachedVramMib, probed);
            // Written last so a concurrent reader can never see a fresh timestamp against a stale
            // value; a reader that observes the old timestamp simply probes again.
            Volatile.Write(ref _cachedVramProbedTicks, DateTime.UtcNow.Ticks);
            return probed;
        }
        finally { VramProbeGate.Release(); }
    }

    private static bool TryGetCachedVramMib(out int mib)
    {
        long probedTicks = Volatile.Read(ref _cachedVramProbedTicks);
        mib = Volatile.Read(ref _cachedVramMib);
        return probedTicks != 0
            && DateTime.UtcNow - new DateTime(probedTicks, DateTimeKind.Utc) < VramProbeTtl;
    }

    private async Task<int> ProbeVramMibAsync(CancellationToken ct)
    {
        // One bounded query. A card that answers is authoritative. A probe that hangs or fails reports 0,
        // and the caller caches that for VramProbeTtl, so the failure is logged once per TTL rather than on
        // every request. Caller cancellation propagates and is never cached as "no GPU".
        NvidiaSmiProbe.NvidiaSmiQuery query = await NvidiaSmiProbe.QueryAsync(
            NvidiaSmiProbe.RunProcessAsync, NvidiaSmiProbe.Candidates, NvidiaSmiProbe.TotalMemoryArguments,
            NvidiaSmiProbe.Timeout, ct).ConfigureAwait(false);
        if (query.Stdout != null) return NvidiaSmiProbe.ParseTotalMemoryMib(query.Stdout);

        LogGpuDetection((query.TimedOut
                ? "nvidia-smi did not answer within the probe timeout"
                : "Could not run nvidia-smi from any known location")
            + "; falling back to the small model. Tried:\n" + string.Join('\n', query.Failures));
        return 0;
    }

    private static void LogGpuDetection(string message)
    {
        try
        {
            Directory.CreateDirectory(LocalAiPaths.LogsPath);
            File.AppendAllText(Path.Combine(LocalAiPaths.LogsPath, "gpu-detect.log"),
                DateTime.UtcNow.ToString("u") + " " + message + Environment.NewLine + Environment.NewLine);
        }
        catch { }
    }

    private static readonly GamingMarkerTransition GamingMarker = new();
    public bool GamingActive => File.Exists(LocalAiPaths.GameMarkerFile);
    public string GetMode() => ReadTrimmedUpper(LocalAiPaths.ModeFile, "AUTO", "ON", "OFF", "AUTO");
    public void SetMode(string value) => WriteState(LocalAiPaths.ModeFile, value.ToUpperInvariant());
    public string GetTextProfile() => ReadTrimmedUpper(LocalAiPaths.TextProfileFile, "STANDARD", "STANDARD", "UNCENSORED");

    internal static string ResolveTextModelPath(string selectedProfileModel, bool hasHeavyGpu, string? requestedModelPath) =>
        string.IsNullOrWhiteSpace(requestedModelPath)
            ? (hasHeavyGpu ? selectedProfileModel : LocalAiPaths.SmallModel)
            : requestedModelPath;

    // Automatic startup is optional. An absent built-in starter on a fresh installation is
    // not an error. When the launch path uses a missing assignment, preserve its diagnostic;
    // CPU/Vulkan fallback already uses the small starter instead of the role assignment.
    internal Func<CancellationToken, Task<bool>>? AutomaticWarmupSkipForTests { get; set; }

    internal async Task<bool> ShouldSkipAutomaticWarmupAsync(CancellationToken ct)
    {
        if (AutomaticWarmupSkipForTests is { } testPreflight)
            return await testPreflight(ct).ConfigureAwait(false);
        string role = !CorporateMode.IsActive && GetTextProfile() == "UNCENSORED" ? "uncensored" : "standard";
        string? assigned = LocalAiPaths.GetRoleOverride(role);
        if (CorporateMode.IsActive)
            return ShouldSkipAutomaticWarmup(assigned, LocalAiPaths.FindBundledCorporateModel(), assignmentUsed: true);

        GpuInventoryStatus inventory = InventoryProbe();
        TextLaunchTier tier = TextLaunchTierSelector.Select(inventory, await GetVramMibAsync(ct).ConfigureAwait(false));
        bool portable = PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null;
        bool cpuOnly = RuntimeLaunchOptimizer.ResolveCpuOnly(tier.HeavyGpu, () => inventory);
        if (cpuOnly && portable && LocalAiPaths.FindBundledCpuRuntime() != null)
            return ShouldSkipAutomaticWarmup(assigned, role == "uncensored"
                ? LocalAiPaths.UncensoredModel : LocalAiPaths.FindBundledPortableModel(), assignmentUsed: true);
        string selected = role == "uncensored" ? LocalAiPaths.UncensoredModel : LocalAiPaths.StandardModel;
        return ShouldSkipAutomaticWarmup(assigned, ResolveTextModelPath(selected, tier.HeavyGpu, null), tier.HeavyGpu);
    }

    internal static bool ShouldSkipAutomaticWarmup(string? assigned, string? resolved, bool assignmentUsed) =>
        (!assignmentUsed || string.IsNullOrWhiteSpace(assigned)) && (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved));
    internal static TextProfileWriteFence TextProfileWrites { get; } = new();

    public void SetTextProfile(string value)
    {
        string path = LocalAiPaths.TextProfileFile;
        string lane = value.ToUpperInvariant();
        TextProfileWrites.WriteMarker(path, lane, () => WriteState(path, lane));
    }

    private static string ReadTrimmedUpper(string path, string fallback, params string[] allowed)
    {
        string value = ReadTrimmed(path).ToUpperInvariant();
        return Array.IndexOf(allowed, value) >= 0 ? value : fallback;
    }

    private static string ReadTrimmed(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;

    /// <summary>Same model regardless of casing/relative-vs-full-path spelling, and also regardless
    /// of which of two on-disk copies is named - either side blank never counts as a match (nothing
    /// resident is not "the same" as something requested).
    ///
    /// The exact-path check alone was not enough: confirmed live on a machine where the same 27B
    /// GGUF exists both under the shared runtime models folder (the plain chat/Standard path) and
    /// under PaRuX's own per-user models folder (where this machine's "coding" skill role happened
    /// to be pointed - a leftover duplicate download, not a different model). Every alternating
    /// chat-vs-coding call named a different absolute path for what is byte-for-byte the same
    /// resident file, so the exact-path guard still forced a restart on nearly every poll. Same
    /// filename plus identical size is a strong enough signal for "do not needlessly restart" -
    /// getting this wrong costs at most one avoidable reuse of a slightly different same-named file,
    /// where getting the restart storm right costs a real user a request every ~10 seconds.</summary>
    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        string fullLeft, fullRight;
        try { fullLeft = Path.GetFullPath(left); fullRight = Path.GetFullPath(right); }
        catch { fullLeft = left.Trim(); fullRight = right.Trim(); }
        if (string.Equals(fullLeft, fullRight, StringComparison.OrdinalIgnoreCase)) return true;

        if (!string.Equals(Path.GetFileName(fullLeft), Path.GetFileName(fullRight), StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var leftInfo = new FileInfo(fullLeft);
            var rightInfo = new FileInfo(fullRight);
            return leftInfo.Exists && rightInfo.Exists && leftInfo.Length == rightInfo.Length;
        }
        catch { return false; }
    }

    /// <summary>
    /// Corporate/portable bundled CPU selection is exact. A display profile, matching file
    /// size or different on-disk copy does not prove that the selected model is serving.
    /// No filesystem traversal: unknown spelling or case aliases may safely cause a reload.
    /// </summary>
    internal static bool IsExactCorporateCpuModelPath(string? activePath, string? selectedPath)
    {
        if (!TryCanonicalLocalPath(activePath, out string active) ||
            !TryCanonicalLocalPath(selectedPath, out string selected))
            return false;
        return string.Equals(active, selected, StringComparison.Ordinal);

        static bool TryCanonicalLocalPath(string? path, out string full)
        {
            full = "";
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
                || Path.EndsInDirectorySeparator(path))
                return false;
            try
            {
                string canonical = Path.GetFullPath(path);
                if (Path.EndsInDirectorySeparator(canonical)) return false;
                if (OperatingSystem.IsWindows())
                {
                    if (canonical.Length < 4 || !char.IsAsciiLetter(canonical[0]) || canonical[1] != ':'
                        || canonical[2] != Path.DirectorySeparatorChar)
                        return false;
                    // The drive letter is insensitive; directories may be configured case-sensitive.
                    canonical = char.ToUpperInvariant(canonical[0]) + canonical[1..];
                }
                full = canonical;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return false;
            }
        }
    }

    private static void WriteState(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    /// <summary>
    /// Whether anything is accepting connections on a local port, answered from the OS listener
    /// table instead of by trying to connect and catching the failure.
    ///
    /// Measured, not guessed: with no llama-server running - the normal state before a model is
    /// loaded, and the permanent state on a machine with no GPU - every GET /api/v1/health threw
    /// and caught roughly **nine** exceptions, because the probe below opened a TCP connection to
    /// a port nobody was listening on. Idle Core showed 0 exceptions/sec; 60 health requests
    /// showed 536, while runtime/status and models/roles showed 2 each over the same 60. The
    /// desktop app and the Android client poll health continuously for connection state, so that
    /// cost was permanent and paid on the hottest endpoint in the product.
    ///
    /// Checking the listener table rather than the PID file deliberately preserves the existing
    /// behaviour for a llama-server the user started outside PaRuX's own tracking: if something is
    /// listening, it is still probed exactly as before.
    /// </summary>
    private static bool IsPortListening(int port)
        => ManagedListenerOwnership.IsPortListening(port);

    /// <summary>
    /// Chooses the loopback port the next text launch listens on and records it for every consumer. Returns the refusal when every
    /// candidate is held by another program, or null once the choice is stored. Call it only after the previous text runtime has
    /// stopped, so a listener left by PaRuX itself is not mistaken for a foreign one. A foreign listener is skipped, never stopped.
    /// </summary>
    private static string? ChooseTextPortForLaunch()
    {
        TextRuntimePortChoice choice = TextRuntimePortSelector.Choose(LocalAiPaths.PreferredTextPort, IsHeldByAnotherProgram);
        if (!choice.Found) return TextRuntimePortSelector.ExhaustedMessage(choice.Skipped);
        LocalAiPaths.SetChosenTextPort(choice.Port);
        return null;
    }

    /// <summary>
    /// A listener on a candidate port that another program owns. A listener this process owns is PaRuX's own runtime port (the same
    /// reading the ownership checks use), so it is reused rather than skipped; the foreign listener is the only one that moves a launch.
    /// </summary>
    private static bool IsHeldByAnotherProgram(int port) =>
        IsPortListening(port) && !ManagedListenerOwnership.IsOwnedByThisProcess(port) && !IsHeldByResidentTextRuntime(port);

    /// <summary>
    /// The listener is the text runtime this Core launched and recorded. A model switch chooses its port while that resident is
    /// still up (it is stopped just before the new launch), so counting it as foreign moved every switch to the next port: the new
    /// server then listened on 1235 while health, chat and ownership kept using 1234, and the switch never became ready
    /// (reproduced on 4.5.1 with the load API: every second model switch hung).
    /// </summary>
    private static bool IsHeldByResidentTextRuntime(int port)
    {
        try
        {
            int? verified = GetVerifiedTextLaunchProcessId();
            if (verified.HasValue && ManagedListenerOwnership.IsStrictlyOwnedBy(port, verified.Value)) return true;
            using Process? managed = GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
            return managed != null && ManagedListenerOwnership.IsStrictlyOwnedBy(port, managed.Id);
        }
        catch { return false; }
    }

    /// <summary>
    /// Whether PaRuX's own text runtime is up and answering.
    ///
    /// "Own" is load-bearing and used to be missing. This asked the port for /health and adopted
    /// whatever answered. Demonstrated on the physical PC: with PaRuX's model unloaded, a
    /// llama-server started by hand on 1234 - no PID file, --gpu-layers 0, a context PaRuX never
    /// chose - was adopted and answered a user's chat, while Runtime Manager correctly reported
    /// both backends as not running. 1234 is also LM Studio's default port, so the collision is
    /// ordinary rather than exotic, and a local process that claims the port first would quietly
    /// receive every prompt the user types.
    ///
    /// The PID file is written immediately after Process.Start and before this is first polled, so
    /// requiring it costs a legitimate launch nothing. User-managed backends remain supported the
    /// deliberate way, through ExternalTextProviderService, where the user names the endpoint.
    ///
    /// SEC-F01: this is LIVENESS only. llama-server leaves /health open without a key, so a 200 here proves nothing about the
    /// per-launch key; key acceptance is proven by the keyed output-sanity request (and, for the hot pool, the keyed route
    /// self-test) that every launch runs after this check.
    /// </summary>
    public async Task<bool> IsTextHealthyAsync(CancellationToken ct)
    {
        // A routed chat asks this up to three times within a few milliseconds (router evidence, exact-candidate check and
        // its re-check). A positive answer is reused for one second for the SAME launch while the port still listens; a
        // new launch, a stopped runtime (port closed) or any negative answer always probes again.
        TextLaunchBinding? launch = Volatile.Read(ref _textLaunchIdentity);
        TextHealthyMemo? memo = Volatile.Read(ref _textHealthyMemo);
        if (TextHealthProbeForTests is null && memo is not null
            && IsTextHealthyMemoReusable(launch, memo.Launch, memo.Ticks, Stopwatch.GetTimestamp(),
                memo.ByTraffic ? TextHealthyTrafficTtl : TextHealthyMemoTtl)
            && IsPortListening(TextPort))
            return true;
        bool healthy = await IsTextHealthyAsync(ct, static (url, token) => Http.GetAsync(url, token)).ConfigureAwait(false);
        Volatile.Write(ref _textHealthyMemo,
            healthy && launch is not null && ReferenceEquals(launch, Volatile.Read(ref _textLaunchIdentity))
                ? new TextHealthyMemo(launch, Stopwatch.GetTimestamp()) : null);
        return healthy;
    }

    private sealed record TextHealthyMemo(TextLaunchBinding Launch, long Ticks, bool ByTraffic = false);
    private static TextHealthyMemo? _textHealthyMemo;
    internal static readonly TimeSpan TextHealthyMemoTtl = TimeSpan.FromSeconds(1);
    /// <summary>A completed chat request is stronger proof of health than a /health probe, so consecutive turns of one
    /// conversation do not each pay for a fresh probe. The port-listening and same-launch checks still apply every time.</summary>
    internal static readonly TimeSpan TextHealthyTrafficTtl = TimeSpan.FromSeconds(8);

    internal static bool IsTextHealthyMemoReusable(object? currentLaunch, object? memoLaunch, long memoTicks, long nowTicks,
        TimeSpan? ttl = null) =>
        currentLaunch is not null
        && ReferenceEquals(currentLaunch, memoLaunch)
        && Stopwatch.GetElapsedTime(memoTicks, nowTicks) < (ttl ?? TextHealthyMemoTtl);

    /// <summary>Called when the managed text runtime has just answered a real request with HTTP 200 (the proof of health).</summary>
    internal static void NoteTextHealthyFromTraffic()
    {
        TextLaunchBinding? launch = Volatile.Read(ref _textLaunchIdentity);
        if (launch is not null) Volatile.Write(ref _textHealthyMemo, new TextHealthyMemo(launch, Stopwatch.GetTimestamp(), ByTraffic: true));
    }

    internal async Task<bool> IsTextHealthyAsync(
        CancellationToken ct,
        Func<string, CancellationToken, Task<HttpResponseMessage>> getHealthAsync)
    {
        if (TextHealthProbeForTests is { } probe) return await probe(ct).ConfigureAwait(false);
        if (!IsPortListening(TextPort)) return false;

        if (!IsManagedTextRuntimeOwned()) return false;

        try
        {
            using HttpResponseMessage response = await getHealthAsync(TextEndpoint + "/health", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string? status = doc.RootElement.TryGetProperty("status", out JsonElement s) ? s.GetString() : null;
            return status is "ok" or "no slot available";
        }
        catch { return false; }
    }

    public async Task<bool> IsMediaHealthyAsync(CancellationToken ct)
    {
        if (MediaHealthProbeForTests is { } probe) return await probe(ct).ConfigureAwait(false);
        // Same reasoning as IsTextHealthyAsync: ComfyUI is absent far more often than present, and
        // asking a port nobody is listening on costs an exception every time.
        if (!IsPortListening(MediaPortForTests)) return false;
        try
        {
            using HttpResponseMessage response = await Http.GetAsync(CurrentMediaEndpointUrl + "/system_stats", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("system", out _);
        }
        catch { return false; }
    }

    /// <summary>
    /// Asks ComfyUI to unload cached models and free memory via its loopback /free endpoint.
    /// Safely no-ops and returns false if media is not running or not healthy.
    /// </summary>
    public async Task<bool> TryFreeMediaCachedModelsAsync(CancellationToken ct)
    {
        if (FreeMediaCachedModelsForTests is { } probe) return await probe(ct).ConfigureAwait(false);
        if (!await IsMediaHealthyAsync(ct).ConfigureAwait(false)) return false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var content = new StringContent(
                "{\"unload_models\":true,\"free_memory\":true}",
                Encoding.UTF8,
                "application/json");
            using HttpResponseMessage response = await Http.PostAsync(
                CurrentMediaEndpointUrl + "/free",
                content,
                timeoutCts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    /// <summary>Background eviction never sends a state-changing request to an unverified media listener.</summary>
    internal async Task<bool> TryFreeOwnedIdleMediaCacheAsync(CancellationToken ct, Func<bool>? explicitScope = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || GamingActive || explicitScope?.Invoke() == false) return false;

        try
        {
            ExpectedPeerIdentity? TryCaptureManagedPeer()
            {
                using Process? child = GetManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw");
                return child is null ? null : ConnectedPeerAttestation.TryCaptureIdentity(child.Id);
            }

            if (TryCaptureManagedPeer() is not { } expected) return false;
            Uri endpoint = new(CurrentMediaEndpointUrl + "/free");
            bool IsCurrent() => !GamingActive && explicitScope?.Invoke() != false
                && Uri.TryCreate(CurrentMediaEndpointUrl + "/free", UriKind.Absolute, out Uri? current)
                && endpoint == current && TryCaptureManagedPeer() == expected;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = new HttpClient(AttestedLoopbackHttp.CreateHandler(
                server => server.Port == endpoint.Port && IsCurrent()
                    ? new[] { expected } : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false,
                connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy))
            { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent("{\"unload_models\":true,\"free_memory\":true}", Encoding.UTF8, "application/json")
            };
            using HttpResponseMessage answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            return MediaIdleReleaseService.ConfirmCacheRequest(
                answer.IsSuccessStatusCode, IsCurrent,
                () => ManagedListenerOwnership.IsStrictlyOwnedBy(endpoint.Port, expected.ProcessId),
                ct, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static (bool Owned, DateTime CheckedUtc) _textOwnership = (false, DateTime.MinValue);
    internal static void ResetTextOwnershipCacheForTests() => _textOwnership = (false, DateTime.MinValue);
    private static readonly TimeSpan OwnershipTtl = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether the process serving PaRuX's runtime port is the one PaRuX started.
    ///
    /// Separate from <see cref="IsTextHealthyAsync"/> because the chat path cannot afford that
    /// method's HTTP round trip - per-request work added there is what cost 2.2 s before anyone
    /// measured it. This reads a PID file and, on Windows, the TCP table: no network, and cached
    /// for two seconds because ownership only changes when a process starts or stops, which PaRuX
    /// itself does.
    ///
    /// It exists because the chat path proxies straight to the endpoint without asking whether the
    /// runtime is healthy, so fixing the health check alone left the real hole open: with a
    /// hand-started llama-server on 1234, PaRuX still answered a user's chat from it while
    /// reporting providerReady=False.
    /// </summary>
    public bool IsManagedTextRuntimeOwned()
    {
        (bool owned, DateTime checkedUtc) = _textOwnership;
        if (DateTime.UtcNow - checkedUtc < OwnershipTtl) return owned;

        // A host serving the port from inside Core's own process really is PaRuX, whatever the PID
        // file says - that is how the overhead benchmarks supply an inert runtime.
        bool result = ManagedListenerOwnership.IsOwnedByThisProcess(TextPort);
        if (!result)
        {
            if (!OperatingSystem.IsWindows())
            {
                Process? managed = GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
                result = managed != null && ManagedListenerOwnership.IsOwnedBy(TextPort, managed.Id);
            }
            else
            {
                // Only the runtime this session launched and recorded can be owned. No record (Core
                // restarted, launch identity unreadable) means "not verified": readiness is false, so
                // the normal relaunch path replaces whatever the PID file points at.
                int? verified = GetVerifiedTextLaunchProcessId();
                result = verified.HasValue && ManagedListenerOwnership.IsOwnedBy(TextPort, verified.Value);
            }
        }

        _textOwnership = (result, DateTime.UtcNow);
        return result;
    }

    public int? GetTextProcessId() => GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server")?.Id;

    /// <summary>
    /// The verified launch descriptor only when that verified launch is also the process the PID file
    /// (and therefore the exact-bytes identity proof) currently names. Synchronous and in-memory apart
    /// from process identity queries; suitable for re-reading inside a CAS.
    /// </summary>
    internal TextLaunchDescriptor? GetVerifiedCurrentTextLaunchDescriptor() => GetVerifiedCurrentTextLaunchBinding()?.Descriptor;

    internal TextLaunchBinding? GetVerifiedCurrentTextLaunchBinding()
    {
        TextLaunchBinding? recorded = GetVerifiedTextLaunchBinding();
        if (recorded is null) return null;
        using Process? current = GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
        return current is not null && current.Id == recorded.Identity.ProcessId
            && ReferenceEquals(recorded, ReadTextLaunchBinding()) ? recorded : null;
    }
    internal string? ReadCurrentTextLaunchDescriptorRefusal(TextLaunchBinding? observed)
    {
        if (observed is not { HasDescriptorRefusal: true } || !ReferenceEquals(observed, ReadTextLaunchBinding())) return null;
        using Process? current = GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
        return observed.ReadCurrentDescriptorRefusal(current?.Id, ReadTextLaunchBinding);
    }

    internal TextLaunchBinding? GetVerifiedCurrentRouterLaunchBinding()
    {
        TextLaunchBinding? recorded = ReadTextLaunchBinding();
        if (recorded is not { Descriptor: null, LaunchedPoolEntries.Count: >= 2 and <= 3 }
            || !recorded.VerifyStillCurrent(ReadTextLaunchBinding)) return null;
        using Process? current = GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
        return current is not null && current.Id == recorded.Identity.ProcessId
            && ReferenceEquals(recorded, ReadTextLaunchBinding()) ? recorded : null;
    }

    public int? GetMediaProcessId() => GetManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw")?.Id;

    internal string? GetMediaProcessIdentityKey()
    {
        Process? process = GetManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw");
        if (process == null) return null;
        using (process)
        {
            try
            {
                process.Refresh();
                if (process.HasExited) return null;
                return process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":"
                    + process.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }

    public long GetTextWorkingSetBytes()
    {
        try
        {
            Process? process = GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
            if (process == null) return 0;
            return Math.Max(0, ProcessWorkingSet.Read(process));
        }
        catch { return 0; }
    }

    public long GetMediaWorkingSetBytes()
    {
        try
        {
            using Process? process = GetManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw");
            if (process == null) return 0;
            return Math.Max(0, ProcessWorkingSet.Read(process));
        }
        catch { return 0; }
    }
    public string GetActiveProfileLabel() => ReadTrimmed(LocalAiPaths.ActiveProfileFile);

    /// <summary>The model file the running text runtime was actually launched with, or empty when
    /// no text runtime is running. Read back from what <see cref="RecordActiveTextRuntime"/> wrote
    /// out of the real argument list, so it cannot drift from the live process the way a
    /// caller-supplied "the role should be serving X" claim can.</summary>
    public string GetActiveTextModelPath() => ReadTrimmed(LocalAiPaths.ActiveModelPathFile);

    internal bool TryRecordExactTextModelIdentity(TextLaunchBinding expected, string modelPath, string sha256,
        Action recordActiveRole, ExactCandidateFileId? heldFile = null)
    {
        if (GamingActive || !ReferenceEquals(expected, GetVerifiedCurrentTextLaunchBinding())) return false;
        lock (TextLaunchProofGate)
        {
            if (GamingActive) return false;
            ExactTextModelProof? proof = ExactTextModelProof.CreateForCurrentLaunch(
                expected, ReadTextLaunchBinding(), modelPath, GetActiveTextModelPath(), sha256, heldFile);
            if (proof is null) return false;
            recordActiveRole();
            Volatile.Write(ref _verifiedTextModelProof, proof);
            return true;
        }
    }

    internal bool IsActiveTextModelIdentity(bool runtimeHealthy, string? requestedPath,
        string? activePath, string? expectedSha256, ExactCandidateFileId? requiredHeldFile = null)
    {
        // The on-disk marker in older Core builds could be populated from
        // filename and size alone. It never authenticates a model launch.
        ExactTextModelProof? proof = Volatile.Read(ref _verifiedTextModelProof);
        return runtimeHealthy && proof is not null
            && proof.Matches(GetVerifiedTextLaunchBinding(), requestedPath, activePath, expectedSha256, requiredHeldFile)
            && ReferenceEquals(proof, Volatile.Read(ref _verifiedTextModelProof));
    }

    internal static string? VerifiedTextModelDigestForLaunch(TextLaunchBinding launch)
    {
        if (!ReferenceEquals(launch, ReadTextLaunchBinding())) return null;
        ExactTextModelProof? proof = Volatile.Read(ref _verifiedTextModelProof);
        string? digest = proof?.DigestFor(launch);
        return ReferenceEquals(launch, ReadTextLaunchBinding())
            && ReferenceEquals(proof, Volatile.Read(ref _verifiedTextModelProof)) ? digest : null;
    }

    private static void ClearExactTextModelIdentity()
    {
        lock (TextLaunchProofGate) Volatile.Write(ref _verifiedTextModelProof, null);
        TryDelete(LocalAiPaths.ActiveModelSha256File); // Retire the obsolete marker from older Core builds.
    }

    /// <summary>The vision projector actually attached to the running text runtime, or empty when
    /// it is serving text-only. This is the only honest answer to "can the loaded model see an
    /// image right now" - the role's configured pairing is what was WANTED, not what is loaded.</summary>
    public string GetActiveVisionProjectorPath() => ReadTrimmed(LocalAiPaths.ActiveVisionProjectorFile);

    /// <summary>Records what a text launch is really serving, taken from the argument list handed
    /// to llama-server rather than from any caller's intent. Every text launch funnels through
    /// <c>LaunchAndWaitAsync</c>, so recording here makes divergence structurally impossible: a
    /// no-heavy-GPU machine that substitutes the text-only 4B fallback for the configured 27B
    /// vision profile now records the 4B and no projector, which is what actually happened.</summary>
    internal static void RecordActiveTextRuntime(IReadOnlyList<string> args)
    {
        // Every non-Force runtime transition invalidates the exact byte proof. The scoped Force
        // path writes it back only after a fresh load, health check and post-load hash verification.
        ClearExactTextModelIdentity();
        ReasoningEffortCompatibility.Invalidate();
        string? model = ReadArgumentValue(args, "--model");
        string? mmproj = ReadArgumentValue(args, "--mmproj");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.ActiveModelPathFile)!);
            if (model != null) File.WriteAllText(LocalAiPaths.ActiveModelPathFile, model);
            else TryDelete(LocalAiPaths.ActiveModelPathFile);
            if (mmproj != null) File.WriteAllText(LocalAiPaths.ActiveVisionProjectorFile, mmproj);
            else TryDelete(LocalAiPaths.ActiveVisionProjectorFile);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void ClearActiveTextRuntime()
    {
        TryDelete(LocalAiPaths.ActiveModelPathFile);
        ClearExactTextModelIdentity();
        ReasoningEffortCompatibility.Invalidate();
        TryDelete(LocalAiPaths.ActiveVisionProjectorFile);
    }

    internal static string? ReadArgumentValue(IReadOnlyList<string> args, string option)
    {
        for (int index = args.Count - 2; index >= 0; index--)
        {
            if (string.Equals(args[index], option, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(args[index + 1]))
                return args[index + 1];
        }
        return null;
    }

    /// <summary>
    /// Identity of a process PaRuX launched, stored beside its PID file. A PID alone is not an identity:
    /// Windows reuses PIDs, so a stale PID file can name an unrelated process that shares the expected
    /// name. The start time tells apart two processes that once had the same PID; the image path shows
    /// which executable it runs.
    /// </summary>
    public sealed record ManagedProcessRecord(int ProcessId, long StartTimeUtcTicks, string? ImagePath, int? TextPort = null);

    /// <summary>
    /// Records what PaRuX just launched: the PID file, and the identity that lets a later stop prove the PID
    /// still names this process. A process whose identity cannot be recorded (Windows gives no start time, or
    /// the record cannot be written) is not left running untracked: it is stopped here and the call returns
    /// false. If it will not stop, its PID file stays with a record that cannot be verified, so every later
    /// stop refuses to report it gone.
    /// </summary>
    /// <returns>True when the identity is recorded and the process is tracked.</returns>
    internal static bool RecordManagedProcess(string pidFile, Process process) =>
        RecordManagedProcess(pidFile, process, out _);

    /// <param name="failure">Set when the PID record itself could not be written (read-only or locked state folder).
    /// The process was then stopped here rather than left running with nothing on disk that names it.</param>
    internal static bool RecordManagedProcess(string pidFile, Process process, out string? failure)
    {
        failure = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(pidFile)!);
            // A record left by an earlier process must never describe this one.
            TryDelete(IdentityPathFor(pidFile));
            WriteStateFile(pidFile, process.Id.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = ex.Message;
            if (TryTerminate(process, TimeSpan.FromSeconds(15))) ForgetManagedProcess(pidFile);
            return false;
        }
        long startTicks = 0;
        try { startTicks = ReadStartTimeUtc(process).Ticks; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        int? textPort = string.Equals(pidFile, LocalAiPaths.TextPidFile, StringComparison.OrdinalIgnoreCase)
            ? LocalAiPaths.TextPort
            : null;
        string? image = TryGetImagePath(process);
        bool recorded = TryWriteIdentity(pidFile, new ManagedProcessRecord(process.Id, startTicks, image, textPort));
        if (recorded && startTicks != 0 && (OperatingSystem.IsWindows() || image is not null)) return true;

        // Without a start time or a usable record (including the image on non-Windows),
        // PaRuX cannot prove later that this PID is still its runtime.
        if (TryTerminate(process, TimeSpan.FromSeconds(15))) ForgetManagedProcess(pidFile);
        return false;
    }

    private static bool TryWriteIdentity(string pidFile, ManagedProcessRecord record)
    {
        try { WriteStateFile(IdentityPathFor(pidFile), JsonSerializer.Serialize(record)); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>What a PID file names right now. Only <see cref="Process"/> may be stopped. An unverifiable record stays on
    /// disk, so every stop refuses to report it gone rather than dropping the only handle to a runtime that may still hold VRAM.</summary>
    private readonly record struct ManagedLookup(Process? Process, bool Unverifiable);

    private enum ManagedIdentity { Verified, Foreign, Unverifiable }

    private static ManagedLookup LookUpManagedProcess(string pidFile, params string[] expectedNames)
    {
        if (!File.Exists(pidFile)) return default;
        if (!int.TryParse(File.ReadAllText(pidFile).Trim(), out int pid)) { ForgetManagedProcess(pidFile); return default; }
        try
        {
            Process process = Process.GetProcessById(pid);
            if (Array.IndexOf(expectedNames, process.ProcessName) < 0)
            {
                process.Dispose();
                ForgetManagedProcess(pidFile);
                return default;
            }
            switch (ClassifyManagedIdentity(pidFile, process))
            {
                case ManagedIdentity.Verified:
                    return new ManagedLookup(process, false);
                case ManagedIdentity.Unverifiable:
                    process.Dispose();
                    return new ManagedLookup(null, true);
                default:
                    // A recycled PID, or a process PaRuX did not launch: forgotten, never returned, never stopped.
                    process.Dispose();
                    ForgetManagedProcess(pidFile);
                    return default;
            }
        }
        catch (ArgumentException) { ForgetManagedProcess(pidFile); return default; }
    }

    private static Process? GetManagedProcess(string pidFile, params string[] expectedNames) =>
        LookUpManagedProcess(pidFile, expectedNames).Process;

    /// <summary>True when the PID file names a runtime that is running, or one whose identity cannot be proven. The start
    /// paths stop it first and refuse to launch beside it when that stop fails.</summary>
    private static bool ManagedRuntimeMayBeRunning(string pidFile, params string[] expectedNames)
    {
        ManagedLookup lookup = LookUpManagedProcess(pidFile, expectedNames);
        lookup.Process?.Dispose();
        return lookup.Process != null || lookup.Unverifiable;
    }

    /// <summary>
    /// Classifies a live process against its PID file. Verified: PaRuX launched it, shown by the same PID, start time
    /// and image as its record. Windows retains legacy compatibility with start-only records and its runtime-root
    /// fallback. Unverifiable: a required record, start time, or live image cannot be read. Foreign: the PID now
    /// names something else, which PaRuX never stops, so a user's own llama-server or python is left alone.
    /// </summary>
    private static ManagedIdentity ClassifyManagedIdentity(string pidFile, Process process)
    {
        try
        {
            string? image = TryGetImagePath(process);
            ManagedProcessRecord? record = ReadManagedProcessRecord(pidFile);
            if (record is null)
            {
                // Only Windows keeps historical record-less compatibility. Linux has no
                // equivalent approved runtime-root or in-memory Windows identity proof.
                if (!OperatingSystem.IsWindows()) return ManagedIdentity.Unverifiable;
                // The launch identity this Core session recorded (PID, start time, image) is stronger proof than the
                // runtime-root fallback, so a runtime PaRuX launched from elsewhere is still stopped by its own stop.
                if (string.Equals(pidFile, LocalAiPaths.TextPidFile, StringComparison.OrdinalIgnoreCase)
                    && GetVerifiedTextLaunchProcessId() == process.Id)
                    return ManagedIdentity.Verified;
                return image != null && IsImageUnderRuntimeRoot(image) ? ManagedIdentity.Verified : ManagedIdentity.Foreign;
            }
            if (record.ProcessId != process.Id) return ManagedIdentity.Foreign;
            // Recorded without a start time, so PaRuX cannot prove this is the process it launched.
            if (record.StartTimeUtcTicks == 0) return ManagedIdentity.Unverifiable;
            long liveStartTicks;
            try { liveStartTicks = ReadStartTimeUtc(process).Ticks; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return ManagedIdentity.Unverifiable;
            }
            if (liveStartTicks != record.StartTimeUtcTicks) return ManagedIdentity.Foreign;
            if (record.ImagePath == null)
            {
                if (!OperatingSystem.IsWindows()) return ManagedIdentity.Unverifiable;
                RestoreManagedTextPort(pidFile, record);
                return ManagedIdentity.Verified;
            }
            if (image == null) return ManagedIdentity.Unverifiable;
            var imageComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetFullPath(image), Path.GetFullPath(record.ImagePath), imageComparison))
                return ManagedIdentity.Foreign;
            RestoreManagedTextPort(pidFile, record);
            return ManagedIdentity.Verified;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return ManagedIdentity.Foreign;
        }
    }

    private static void RestoreManagedTextPort(string pidFile, ManagedProcessRecord record)
    {
        if (string.Equals(pidFile, LocalAiPaths.TextPidFile, StringComparison.OrdinalIgnoreCase)
            && record.TextPort is > 0 and <= 65535)
            LocalAiPaths.SetChosenTextPort(record.TextPort.Value);
    }

    private static ManagedProcessRecord? ReadManagedProcessRecord(string pidFile)
    {
        try
        {
            string path = IdentityPathFor(pidFile);
            return File.Exists(path) ? JsonSerializer.Deserialize<ManagedProcessRecord>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // An unreadable record is treated as no record: only a process under PaRuX's runtime root then counts as PaRuX's.
            Trace.TraceWarning("PaRuX could not read a process identity record: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Test seam: replaces the PID and profile record writes for the current call context only, so a state
    /// folder that refuses writes can be shown. Production code never sets it.</summary>
    private static readonly AsyncLocal<Action<string, string>?> ScopedStateWriteOverride = new();

    internal static IDisposable OverrideStateWriteForTests(Action<string, string> write)
    {
        Action<string, string>? previous = ScopedStateWriteOverride.Value;
        ScopedStateWriteOverride.Value = write;
        return new StateWriteOverrideScope(previous);
    }

    private sealed class StateWriteOverrideScope : IDisposable
    {
        private readonly Action<string, string>? _previous;
        private bool _disposed;

        internal StateWriteOverrideScope(Action<string, string>? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ScopedStateWriteOverride.Value = _previous;
        }
    }

    private static void WriteStateFile(string path, string content)
    {
        if (ScopedStateWriteOverride.Value is { } write) write(path, content);
        else File.WriteAllText(path, content);
    }

    private static string IdentityPathFor(string pidFile) => pidFile + ".identity.json";

    /// <summary>Drops a PID file and its identity record together. Only used once the process is gone or was never PaRuX's.</summary>
    private static void ForgetManagedProcess(string pidFile)
    {
        TryDelete(pidFile);
        TryDelete(IdentityPathFor(pidFile));
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    /// <summary>
    /// Executable path of a live process. On Windows use the existing kernel query rather than module enumeration.
    /// On Linux use only the procfs link for the same Process, never a name, argument or guessed executable.
    /// Inaccessible and unlinked executables remain unverifiable.
    /// </summary>
    private static string? TryGetImagePath(Process process)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                string? image = new FileInfo($"/proc/{process.Id}/exe").LinkTarget;
                return image is { Length: > 0 and <= 4096 } && Path.IsPathFullyQualified(image) &&
                       !image.EndsWith(" (deleted)", StringComparison.Ordinal) && !process.HasExited
                    ? image
                    : null;
            }
            if (!OperatingSystem.IsWindows()) return null;
            var buffer = new StringBuilder(32768);
            uint size = (uint)buffer.Capacity;
            return QueryFullProcessImageNameW(process.Handle, 0, buffer, ref size) && size > 0
                ? buffer.ToString(0, (int)size)
                : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException
            || OperatingSystem.IsLinux() && (ex is IOException or UnauthorizedAccessException))
        {
            return null;
        }
    }

    private static bool IsUnderDirectory(string path, string directory)
    {
        string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }

    /// <summary>
    /// Kills a managed process and reports whether it is genuinely gone.
    ///
    /// Both stop paths used to swallow every failure and then delete the PID file regardless. A
    /// kill that threw (access denied), or a process that outlived the wait, therefore left PaRuX
    /// with no handle to a still-running llama-server that still holds VRAM, while
    /// <see cref="GetTextProcessId"/> reported "nothing running" - a silent false "stopped" plus
    /// an untracked process. Gaming Mode is a hard-off for heavy AI, so "I could not stop it" has
    /// to be an answer the caller can receive rather than one that is discarded here.
    /// </summary>
    /// <summary>Test seam: replaces the kill step for the current call context only, so a stop path can be shown
    /// to handle a runtime that survives. Production code never sets it.</summary>
    private static readonly AsyncLocal<Func<Process, bool>?> ScopedTerminateOverride = new();

    internal static IDisposable OverrideTerminateForTests(Func<Process, bool> terminate)
    {
        Func<Process, bool>? previous = ScopedTerminateOverride.Value;
        ScopedTerminateOverride.Value = terminate;
        return new TerminateOverrideScope(previous);
    }

    private sealed class TerminateOverrideScope : IDisposable
    {
        private readonly Func<Process, bool>? _previous;
        private bool _disposed;

        internal TerminateOverrideScope(Func<Process, bool>? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ScopedTerminateOverride.Value = _previous;
        }
    }

    /// <summary>Test seam: replaces the start-time read for the current call context only, so an unreadable start time can be
    /// shown. Production code never sets it.</summary>
    private static readonly AsyncLocal<Func<Process, DateTime>?> ScopedStartTimeOverride = new();

    internal static IDisposable OverrideStartTimeForTests(Func<Process, DateTime> startTimeUtc)
    {
        Func<Process, DateTime>? previous = ScopedStartTimeOverride.Value;
        ScopedStartTimeOverride.Value = startTimeUtc;
        return new StartTimeOverrideScope(previous);
    }

    private sealed class StartTimeOverrideScope : IDisposable
    {
        private readonly Func<Process, DateTime>? _previous;
        private bool _disposed;

        internal StartTimeOverrideScope(Func<Process, DateTime>? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ScopedStartTimeOverride.Value = _previous;
        }
    }

    /// <summary>The start time of a live process in UTC. Throws when Windows will not report it; callers treat that as unknown.</summary>
    private static DateTime ReadStartTimeUtc(Process process) =>
        ScopedStartTimeOverride.Value is { } read ? read(process) : process.StartTime.ToUniversalTime();

    private static bool TryTerminate(Process? process, TimeSpan patience, bool entireProcessTree = true)
    {
        if (process == null) return true;
        if (ScopedTerminateOverride.Value is { } terminate) return terminate(process);
        try
        {
            process.Kill(entireProcessTree);
            process.WaitForExit((int)patience.TotalMilliseconds);
        }
        catch (InvalidOperationException) { return true; } // already exited between lookup and kill
        catch (Exception) { /* fall through to the authoritative HasExited check below */ }

        try { return process.HasExited; }
        catch { return false; }
    }

    /// <returns>False when a text runtime is still running after the stop attempt. The PID and
    /// profile records are deliberately kept in that case, so the surviving process stays
    /// trackable and a later stop can retry it, instead of being orphaned.</returns>
    private long _textLifecycleVersion;

    /// <summary>Bumped by every text start or stop request. Lets a caller that unloaded a model tell whether anyone (the owner
    /// included) started or stopped a text model since, so it never reloads over a deliberate choice.</summary>
    public long TextLifecycleVersion => Interlocked.Read(ref _textLifecycleVersion);

    public bool StopText()
    {
        Interlocked.Increment(ref _textLifecycleVersion);
        // Any stop ends the runtime that the switch snapshot describes, so no later failure may relaunch it.
        _lastTextLaunch = null;
        ManagedLookup lookup = LookUpManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
        // A recorded runtime whose identity cannot be proven is neither killed nor reported as stopped.
        if (lookup.Unverifiable) return false;
        if (!TryTerminate(lookup.Process, TimeSpan.FromSeconds(15))) return false;
        ClearStoppedTextRuntime();
        return true;
    }

    private static void ClearStoppedTextRuntime()
    {
        ForgetManagedProcess(LocalAiPaths.TextPidFile);
        ClearTextLaunchIdentity();
        TryDelete(LocalAiPaths.ActiveProfileFile);
        TryDelete(LocalAiPaths.ActiveRoleFile);
        ClearActiveTextRuntime();
        HotModelPoolCatalog.ClearActive();
    }

    /// <summary>
    /// PERF-003c: called when Gaming starts, before the hard-off stops the runtime. Records what the text runtime is serving
    /// so the first request after Gaming reloads it lazily. Nothing loaded (or already stopped by an earlier attempt) records
    /// nothing, so a retry never overwrites the earlier memory with an empty one.
    /// </summary>
    internal void RememberTextForGaming()
    {
        string? model = _lastTextLaunch?.ModelPath;
        if (string.IsNullOrWhiteSpace(model))
        {
            string active = GetActiveTextModelPath();
            model = active.Length > 0 ? active : null;
        }
        if (model is null) return;
        string label = ReadTrimmed(LocalAiPaths.ActiveProfileFile);
        if (label.Length == 0) label = _lastTextLaunch?.ProfileLabel ?? string.Empty;
        string role = ReadTrimmed(LocalAiPaths.ActiveRoleFile);
        GamingTextMemory.Save(new GamingUnloadedText(
            model, role.Length == 0 ? null : role, label.Length == 0 ? null : label, GetTextProfile(), DateTime.UtcNow));
    }

    /// <summary>The model Gaming unloaded and nothing has reloaded yet, or null (also when a runtime is serving again).</summary>
    internal GamingUnloadedText? GetRememberedGamingUnload()
    {
        GamingUnloadedText? remembered = GamingTextMemory.Load();
        if (remembered is null) return null;
        // A runtime that is serving again makes the memory stale; drop it so status never claims a pending reload.
        if (_lastTextLaunch is not null || GetTextProcessId() is not null)
        {
            GamingTextMemory.Clear();
            return null;
        }
        return remembered;
    }

    /// <summary>The explicit model path an Ensure start should use to reload what Gaming unloaded, or null for the normal default.</summary>
    private string? ResolveGamingReloadOverride()
    {
        GamingUnloadedText? remembered = GetRememberedGamingUnload();
        if (remembered is null) return null;
        // The default profile model needs no override: the ordinary start already loads it, with its normal label.
        if (!File.Exists(remembered.ModelPath)) { GamingTextMemory.Clear(); return null; }
        if (PathsEqual(remembered.ModelPath, LocalAiPaths.StandardModel) || PathsEqual(remembered.ModelPath, LocalAiPaths.UncensoredModel)
            || PathsEqual(remembered.ModelPath, LocalAiPaths.SmallModel))
            return null;
        return remembered.ModelPath;
    }

    /// <returns>False when the media runtime is still running after the stop attempt.</returns>
    public bool StopMedia()
    {
        ManagedLookup lookup = LookUpManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw");
        if (lookup.Unverifiable) return false;
        if (!TryTerminate(lookup.Process, TimeSpan.FromSeconds(20))) return false;
        ForgetManagedProcess(LocalAiPaths.MediaPidFile);
        return true;
    }

    /// <returns>False when either runtime survived. Both are always attempted - a text runtime
    /// that refuses to die must not prevent the media runtime from being stopped.</returns>
    public bool StopAll()
    {
        bool text = StopText();
        bool media = StopMedia();
        return text && media;
    }

    // Cancelled (and replaced) by the Off action, so a start that is waiting for the gate or loading a model ends instead of
    // finishing after Off and leaving a runtime running.
    private CancellationTokenSource _offCts = new();
    private const string OffDuringStartMessage = "Local AI was turned off while this start was in progress.";

    public Task<RuntimeResult> StartTextAsync(CancellationToken ct, string? modelPathOverride = null,
        TextStartIntent intent = TextStartIntent.Ensure) =>
        StartTextScopedAsync(ct, modelPathOverride, intent, eagerRestoreStillOwned: null);

    internal Task<RuntimeResult> StartReviewedGamingRestoreAsync(CancellationToken ct, Func<bool> stillOwned) =>
        StartTextScopedAsync(ct, null, TextStartIntent.Ensure, stillOwned);

    internal static RuntimeResult SkippedEagerGamingRestore() =>
        new(true, "Automatic Gaming recovery skipped; the reviewed always-on state is no longer current.");

    private async Task<RuntimeResult> StartTextScopedAsync(CancellationToken ct, string? modelPathOverride,
        TextStartIntent intent, Func<bool>? eagerRestoreStillOwned)
    {
        if (eagerRestoreStillOwned is null) Interlocked.Increment(ref _textLifecycleVersion);
        CancellationToken off = Volatile.Read(ref _offCts).Token;
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, off);
        try { return await StartTextCoreAsync(linked.Token, modelPathOverride, intent, eagerRestoreStillOwned).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && off.IsCancellationRequested)
        {
            return new RuntimeResult(false, OffDuringStartMessage);
        }
    }

    private async Task<RuntimeResult> StartTextCoreAsync(CancellationToken ct, string? modelPathOverride, TextStartIntent intent,
        Func<bool>? eagerRestoreStillOwned)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();
            if (GamingActive) return new RuntimeResult(false, "A game is currently active; local AI start is blocked.");
            // OFF is a guarantee: a start that queued behind another one (or behind Gaming's eager restore) never runs after Off.
            if (intent == TextStartIntent.Ensure && GetMode() == "OFF") return new RuntimeResult(false, "Local AI is in OFF mode.");
            // Lazy recovery after Gaming: an Ensure/Auto/On start with no model named reloads the model Gaming unloaded.
            if (modelPathOverride == null && intent == TextStartIntent.Ensure) modelPathOverride = ResolveGamingReloadOverride();
            // The remembered choice can disappear or resolve stale at this point.
            if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();
            if (eagerRestoreStillOwned is not null) Interlocked.Increment(ref _textLifecycleVersion);
            // Corporate Lite stays CPU-only; a locally imported or explicitly downloaded GGUF can replace the starter.
            if (PaRuX.Contracts.CorporateMode.IsActive)
            {
                if (intent == TextStartIntent.ForcedRestart && !StopText())
                    return new RuntimeResult(false, "The text runtime did not stop, so the requested model was not started.");
                // No model named by the caller = the package default may fall back to a smaller bundled GGUF when it does not fit.
                return await StartCorporateCpuTextAsync(ct, modelPathOverride, allowSmallFallback: modelPathOverride == null).ConfigureAwait(false);
            }
            if (!await StopMediaAwaitingVramReleaseAsync(ct).ConfigureAwait(false)) return new RuntimeResult(false, "The media runtime did not stop, so local text was not started.");
            // One inventory decides the tier and the backend: nvidia-smi for an NVIDIA device, DXGI for every other adapter. The launch reads
            // that same decision, so the tier, the build and the status line cannot disagree about the GPU.
            GpuInventoryStatus inventory = InventoryProbe();
            TextLaunchTier tier = TextLaunchTierSelector.Select(inventory, await GetVramMibAsync(ct).ConfigureAwait(false));
            bool hasGpu = tier.HeavyGpu;
            bool heavyCuda = hasGpu && tier.Backend == TextRuntimeBackend.Cuda;
            // CPU-only means DXGI reports no usable adapter at all. A host with an integrated or non-NVIDIA
            // adapter keeps the Vulkan launch, which is the working path there. Only a host with nothing to
            // offload to skips the Vulkan attempt and launches CPU arguments directly.
            bool cpuOnly = RuntimeLaunchOptimizer.ResolveCpuOnly(hasGpu, () => inventory);
            string choice = GetTextProfile();
            bool selfContainedPortable = PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null;
            // A fresh CPU-only PC must not need a Vulkan driver. Standard Portable
            // ships a real CPU llama-server and a small local Chat model; use
            // these before attempting to launch a Vulkan-linked executable.
            if (cpuOnly && selfContainedPortable && LocalAiPaths.FindBundledCpuRuntime() != null)
            {
                if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();
                if (intent == TextStartIntent.ForcedRestart && !StopText())
                    return new RuntimeResult(false, "The previous text runtime did not stop.");
                string? cpuModel = modelPathOverride ??
                    (choice == "UNCENSORED" ? LocalAiPaths.UncensoredModel : null);
                return await StartCorporateCpuTextAsync(ct, cpuModel).ConfigureAwait(false);
            }

            string model, alias = "local-coder", runtime, profile;
            string? vision = null;
            List<string> reasoning, sampling;
            int fallbackBatch, fallbackUbatch;
            string fallbackCache;

            if (!hasGpu)
            {
                model = ResolveTextModelPath(LocalAiPaths.SmallModel, hasGpu, modelPathOverride);
                profile = modelPathOverride == null
                    ? "Qwen3.5-4B Radeon fallback"
                    : Path.GetFileNameWithoutExtension(model) + " CPU/Vulkan";
                runtime = LocalAiPaths.RuntimeVulkanPath;
                fallbackBatch = 512; fallbackUbatch = 128; fallbackCache = "q8_0";
                reasoning = ["--reasoning-effort", "low", "--reasoning-budget", "512"];
                sampling = ["--temp", "1.0", "--top-p", "0.95", "--top-k", "20", "--min-p", "0.0", "--presence-penalty", "1.5", "--repeat-penalty", "1.0"];
            }
            else if (choice == "UNCENSORED")
            {
                model = ResolveTextModelPath(LocalAiPaths.UncensoredModel, hasGpu, modelPathOverride);
                vision = modelPathOverride == null
                    ? LocalAiPaths.UncensoredVision
                    : LocalAiPaths.GetBundledVisionProjectorForModel("uncensored", modelPathOverride);
                runtime = LocalAiPaths.ResolveGpuTextRuntimePath(heavyCuda);
                profile = modelPathOverride != null || LocalAiPaths.GetRoleOverride("uncensored") != null || !IsProfileDefaultModel(model, LocalAiPaths.DefaultUncensoredModel)
                    ? Path.GetFileNameWithoutExtension(model) + " Uncensored GPU" : "Qwen3.8-27B Uncensored GPU";
                fallbackBatch = 256; fallbackUbatch = 64; fallbackCache = "q8_0";
                reasoning = ["--reasoning-effort", "medium", "--reasoning-preserve"];
                sampling = ["--temp", "0.8", "--top-p", "0.95", "--top-k", "40", "--min-p", "0.02", "--presence-penalty", "0.0", "--repeat-penalty", "1.0"];
            }
            else
            {
                model = ResolveTextModelPath(LocalAiPaths.StandardModel, hasGpu, modelPathOverride);
                vision = modelPathOverride == null
                    ? LocalAiPaths.StandardVision
                    : LocalAiPaths.GetBundledVisionProjectorForModel("standard", modelPathOverride);
                runtime = LocalAiPaths.ResolveGpuTextRuntimePath(heavyCuda);
                profile = modelPathOverride != null || LocalAiPaths.GetRoleOverride("standard") != null || !IsProfileDefaultModel(model, LocalAiPaths.DefaultStandardModel)
                    ? Path.GetFileNameWithoutExtension(model) + " Standard GPU" : "Qwen3.8-27B Standard GPU";
                fallbackBatch = 512; fallbackUbatch = 128; fallbackCache = "q8_0";
                reasoning = ["--reasoning-effort", "medium", "--reasoning-preserve"];
                sampling = ["--temp", "1.0", "--top-p", "0.95", "--top-k", "20", "--min-p", "0.0", "--presence-penalty", "0.0", "--repeat-penalty", "1.0"];
            }

            // The display-name profile string is not the only writer of ActiveProfileFile: a model
            // routed here through a "Role: X" launch (RuntimeManagerService.StartArbitraryTextModelAsync,
            // used by per-skill model-role assignment) records "Role: <name>" instead of this method's
            // own "<Model> Standard/Uncensored GPU" label, even when both name the exact same resident
            // model file. Comparing only the label meant a coding task whose "coding" role happens to
            // point at the same model as the default chat profile - a completely ordinary, even
            // recommended, configuration - saw every alternating call conclude "different profile,
            // restart", discarding a perfectly healthy, already-warm process and its KV cache each
            // time. Confirmed live: with a coding role mapped to the resident Standard model, the pid
            // in %LOCALAPPDATA%\LocalAI\llama-server.pid changed on nearly every ~10s poll while
            // completely idle, active-profile.txt flipping "Role: Coding" / "<Model> Standard GPU" on
            // each restart. Comparing the actual resident model file - what a restart would or would
            // not change - fixes the false mismatch without weakening the check: a real profile change
            // (different model, or GPU/CPU fallback switch) still changes the model path and still
            // restarts correctly.
            string current = ReadTrimmed(LocalAiPaths.ActiveProfileFile);
            bool sameModelAlreadyResident = PathsEqual(GetActiveTextModelPath(), model);
            if (intent == TextStartIntent.Ensure && (current == profile || sameModelAlreadyResident)
                && await IsTextHealthyAsync(ct).ConfigureAwait(false))
            {
                return new RuntimeResult(true, "Already running: " + profile);
            }

            // Captured before the stop below. When this start is a switch to another model and no rung of it becomes healthy,
            // the runtime that was working is relaunched from this snapshot instead of being lost.
            // An explicit profile request has always stopped the resident before starting, so it never restores one.
            TextLaunchSnapshot? residentLaunch = _lastTextLaunch;
            TextLaunchSnapshot? previous = intent == TextStartIntent.Ensure && residentLaunch is { } lastLaunch
                && await IsTextHealthyAsync(ct).ConfigureAwait(false)
                ? lastLaunch : null;

            // A resident runtime that will not stop keeps its VRAM. Launching beside it would orphan it, so the start stops here.
            // An explicit profile request defers this until its launch is built, to compare it with the resident first.
            if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();
            if (intent == TextStartIntent.Ensure && ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server"))
            {
                if (!StopText())
                    return new RuntimeResult(false, "The previous text runtime did not stop, so the requested model was not started.");
                await WaitForReplacedTextVramReleaseAsync(ct).ConfigureAwait(false);
            }

            // An explicit profile request is planned while the resident is still alive and still holds its VRAM. That
            // memory is about to be released by the stop below, so the planner must count it as free; otherwise a
            // 27B model that fit a moment ago "no longer fits" and the launch is planned onto the CPU (measured: 13.6 GB
            // resident, 2 tok/s after the second Standard).
            long reclaimableVramBytes = intent != TextStartIntent.Ensure
                ? await MeasureResidentTextVramBytesAsync(ct).ConfigureAwait(false)
                : 0;

            string exe =Path.Combine(runtime, LocalAiPaths.LlamaServerExecutable);
            if (!File.Exists(exe)) return new RuntimeResult(false, "File not found: " + exe);
            if (!File.Exists(model)) return new RuntimeResult(false, "File not found: " + model);
            string? portRefusal = ChooseTextPortForLaunch();
            if (portRefusal != null) return new RuntimeResult(false, portRefusal);

            // The backend is what actually launches, not what the tier would prefer. An NVIDIA machine without the CUDA runtime
            // installed runs the Vulkan build, and that build must get a real device choice (never a bare Vulkan0, which is the
            // iGPU on a dGPU+iGPU laptop) and Vulkan-appropriate arguments.
            bool cudaRuntime = heavyCuda && File.Exists(Path.Combine(LocalAiPaths.RuntimeCudaPath, LocalAiPaths.LlamaServerExecutable));
            (fallbackBatch, fallbackUbatch) = DefaultBatchSizes(cudaRuntime, fallbackBatch, fallbackUbatch);
            RuntimeLaunchOptimization optimization = await RuntimeLaunchOptimizer.ResolveAsync(
                model, "chat", cudaRuntime, fallbackBatch, fallbackUbatch, fallbackCache, ct, inventory,
                reclaimableDedicatedBytes: reclaimableVramBytes).ConfigureAwait(false);
            // Every GPU device failed its health probe: launch CPU arguments directly rather than a device that is known bad.
            if (optimization.DeviceCpuFallback) cpuOnly = true;

            // The user's own context choice wins over the tuned profile's, and is applied to the
            // profile rather than appended afterwards so --ctx-size and --cache-type-* keep a single
            // writer. Null for a model the user has never configured, which leaves the launch exactly
            // as it was.
            ContextPreferenceStore.ContextPreference? contextPreference =
                ContextPreferenceLaunch.ApplyTo(optimization.Profile, model);

            List<string> performanceArgs;
            try { performanceArgs = RuntimeLaunchOptimizer.BuildLaunchArguments(optimization.Profile, cudaRuntime, cpuOnly); }
            catch (InvalidDataException ex) { return new RuntimeResult(false, "Saved performance profile is not safe to apply: " + ex.Message); }

            var args = new List<string>
            {
                "--model", model, "--alias", alias, "--host", "127.0.0.1", "--port", TextPort.ToString(),
                "--jinja", "--reasoning", "auto",
                "--sleep-idle-seconds", hasGpu ? WarmTextKeepAliveSeconds.ToString() : "-1"
            };
            args.AddRange(WebUiArguments());
            args.AddRange(performanceArgs);
            args.AddRange(ContextPreferenceLaunch.ExtraArguments(contextPreference));
            args.AddRange(reasoning);
            args.AddRange(sampling);
            KeepLastValueFor(args, "--reasoning-effort");
            KeepLastValueFor(args, "--reasoning-budget");
            LlamaLoadLogParser.EnsureLoadLogVerbosity(args);

            // The launch plan's known-good fallback: the same launch built from the pre-plan profile. It exists only when
            // a plan changed something, and the ladder tries it right after the planned primary fails its health check.
            List<string>? baselineArgs = null;
            if (optimization.Plan is { Applied: true } && optimization.BaselineProfile != null)
            {
                try
                {
                    List<string> baselinePerformance = RuntimeLaunchOptimizer.BuildLaunchArguments(optimization.BaselineProfile, cudaRuntime, cpuOnly);
                    baselineArgs = new List<string>
                    {
                        "--model", model, "--alias", alias, "--host", "127.0.0.1", "--port", TextPort.ToString(),
                        "--jinja", "--reasoning", "auto",
                        "--sleep-idle-seconds", hasGpu ? WarmTextKeepAliveSeconds.ToString() : "-1"
                    };
                    baselineArgs.AddRange(WebUiArguments());
                    baselineArgs.AddRange(baselinePerformance);
                    baselineArgs.AddRange(ContextPreferenceLaunch.ExtraArguments(contextPreference));
                    baselineArgs.AddRange(reasoning);
                    baselineArgs.AddRange(sampling);
                    KeepLastValueFor(baselineArgs, "--reasoning-effort");
                    KeepLastValueFor(baselineArgs, "--reasoning-budget");
                    LlamaLoadLogParser.EnsureLoadLogVerbosity(baselineArgs);
                }
                catch (InvalidDataException) { baselineArgs = null; }
            }
            // A missing projector (a model copied by hand, a half-finished download) costs image input only, never text chat:
            // the launch records no projector, so vision requests see that this model cannot take pictures.
            if (vision != null && File.Exists(vision))
            {
                string mediaInput = Path.Combine(LocalAiPaths.Root, "media-input");
                Directory.CreateDirectory(mediaInput);
                // Let llama.cpp's --fit policy place the projector. Forcing the multimodal
                // projector onto the CPU made a single Computer Use screenshot sit at zero
                // decoded tokens for minutes on an otherwise idle RTX system. --fit already owns
                // the VRAM safety margin and can offload model layers if the projector needs room.
                // Computer Use sends a fresh desktop image for every action. At the previous
                // 1024-token floor a 1080x2400 screen expanded to ~2.5k prompt tokens and spent
                // over two minutes in prompt evaluation. A fixed 256-token visual budget keeps
                // the loop interactive while retaining enough detail for ordinary Windows UI.
                string[] visionArguments = ["--mmproj", vision,
                    "--image-min-tokens", "256", "--image-max-tokens", "256",
                    "--media-path", mediaInput];
                args.AddRange(visionArguments);
                baselineArgs?.AddRange(visionArguments);
            }

            // The launch ladder. Each rung is one bounded attempt built from the same tuned arguments: the primary engine first,
            // then flash attention off, reduced GPU offload, the Vulkan engine (flash attention kept, then off as a retry) for a CUDA primary, and CPU last. A rung that
            // fails has already stopped its own process, so the next one starts clean and the trace records every outcome.
            IReadOnlyList<TextLaunchLadder.Rung> rungs = TextLaunchLadder.Plan(
                cudaRuntime ? TextLaunchLadder.Engine.Cuda : TextLaunchLadder.Engine.Vulkan, cpuOnly, args,
                vulkanAvailable: File.Exists(Path.Combine(LocalAiPaths.RuntimeVulkanPath, LocalAiPaths.LlamaServerExecutable)),
                hasPlannedLaunch: baselineArgs != null,
                primaryAvailable: !cudaRuntime
                    || File.Exists(Path.Combine(LocalAiPaths.RuntimeCudaPath, LocalAiPaths.LlamaServerExecutable)));
            if (intent != TextStartIntent.Ensure)
            {
                // Warm reuse: the resident was launched from exactly what this request would launch, and it is alive and healthy.
                // Gaming is re-read here, so a game that started meanwhile can never reuse or start.
                bool healthy = intent == TextStartIntent.ProfileRequest && residentLaunch is not null
                    && await IsTextHealthyAsync(ct).ConfigureAwait(false);
                var resident = residentLaunch is null ? null
                    : new WarmTextReusePolicy.Resident(residentLaunch.ModelPath, residentLaunch.Executable, residentLaunch.Arguments);
                if (WarmTextReusePolicy.CanReuse(intent, GamingActive, healthy, resident, model,
                        rungs.Select(planned => new WarmTextReusePolicy.Candidate(
                            Path.Combine(planned.Engine == TextLaunchLadder.Engine.Cuda ? LocalAiPaths.RuntimeCudaPath : LocalAiPaths.RuntimeVulkanPath,
                                LocalAiPaths.LlamaServerExecutable),
                            TextLaunchLadder.ArgumentsFor(planned, args, baselineArgs)))))
                    return new RuntimeResult(true, "Already running: " + profile);
                if (GamingActive) return new RuntimeResult(false, "A game is currently active; local AI start is blocked.");
                if (!StopText())
                    return new RuntimeResult(false, "The text runtime did not stop, so the requested model was not started.");
                // llama.cpp's --fit also measures free VRAM at launch: let the driver finish releasing the old process first.
                await WaitForReplacedTextVramReleaseAsync(ct).ConfigureAwait(false);
            }
            if (optimization.Plan is { Applied: true } appliedPlan)
                _lastLaunchPlanExplanation = appliedPlan.Explain();
            else _lastLaunchPlanExplanation = optimization.Plan?.Summary ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(optimization.DeviceReason))
                _lastLaunchPlanExplanation = (_lastLaunchPlanExplanation + " GPU device: " + optimization.DeviceReason).Trim();
            var trace = new List<string>();
            // Card usage with no PaRuX text runtime on it: the baseline that tells, once the launch is healthy, how much VRAM it holds.
            // nvidia-smi cannot say per process under WDDM ("[N/A]"), so the difference of two card readings is the only figure there is.
            int? usedMibBeforeLaunch = await CardUsedMibProbe(ct).ConfigureAwait(false);
            string primaryRuntimeDirectory = cudaRuntime ? LocalAiPaths.RuntimeCudaPath : LocalAiPaths.RuntimeVulkanPath;
            int plannedRungCount = rungs.Count;
            TextLaunchEngineMemory.Remembered? rememberedRung = TextLaunchEngineMemory.Shared.Recall(primaryRuntimeDirectory, model);
            IReadOnlyList<TextLaunchLadder.Rung> rungsToRun = TextLaunchEngineMemory.StartFrom(rungs, rememberedRung);
            if (rungsToRun.Count < plannedRungCount)
                trace.Add("remembered working engine: starting at " + rungsToRun[0].Label + " (the primary engine failed for this model within the last "
                    + (int)TextLaunchEngineMemory.Lifetime.TotalMinutes + " minutes)");
            rungs = rungsToRun;
            RuntimeResult? firstFailure = null;
            RuntimeResult? lastFailure = null;
            for (int index = 0; index < rungs.Count; index++)
            {
                TextLaunchLadder.Rung rung = rungs[index];
                ct.ThrowIfCancellationRequested();
                if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();
                if (intent == TextStartIntent.Ensure && GetMode() == "OFF") return new RuntimeResult(false, "Local AI is in OFF mode.");
                if (index > 0 && !StopText())
                    return new RuntimeResult(false, (firstFailure?.Message ?? string.Empty) + " The text runtime did not stop, so the next launch rung was not started.");

                string rungRuntime = rung.Engine == TextLaunchLadder.Engine.Cuda ? LocalAiPaths.RuntimeCudaPath : LocalAiPaths.RuntimeVulkanPath;
                string rungExe = Path.Combine(rungRuntime, LocalAiPaths.LlamaServerExecutable);
                string rungProfile = profile + rung.ProfileSuffix;
                List<string> rungArguments = TextLaunchLadder.ArgumentsFor(rung, args, baselineArgs);
                bool deferSanityToBackground = intent == TextStartIntent.Ensure;
                (Func<CancellationToken, Task<RuntimeOutputSanity.Verdict>>? sanityProbe, bool hasSanityKey, RuntimeSanityCache.Key sanityKey) =
                    BuildSanityProbe(rungRuntime, model, deferSanityToBackground);
                RuntimeResult attempt = await LaunchAndWaitAsync(rungExe, rungArguments, rungRuntime, rungProfile, LocalAiPaths.TextPidFile,
                    optimization.Profile, () => IsTextHealthyAsync(ct), () => StopText(), TimeSpan.FromMinutes(5), ct,
                    sanityProbe).ConfigureAwait(false);
                trace.Add(rung.Label + (attempt.Success ? ": ready" : ": failed (" + FirstLine(attempt.Message) + ")"));
                if (attempt.Success)
                {
                    TextLaunchEngineMemory.Shared.Record(primaryRuntimeDirectory, model, rung, wasFirstPlannedRung: rungs.Count == plannedRungCount && index == 0);
                    VulkanDeviceSelector.ClearFailed(); // a healthy launch proves the devices work again
                    _lastTextLaunchTrace = trace.ToArray();
                    try { File.WriteAllText(LocalAiPaths.ActiveRoleFile, choice == "UNCENSORED" ? "uncensored" : "standard"); } catch { }
                    int? usedMibAfterLaunch = usedMibBeforeLaunch is null ? null : await CardUsedMibProbe(ct).ConfigureAwait(false);
                    long heldBytes = usedMibBeforeLaunch is int before && usedMibAfterLaunch is int after && after > before
                        ? (long)(after - before) * 1024L * 1024L : 0;
                    _lastTextLaunch = new TextLaunchSnapshot(model, rungExe, rungRuntime, rungArguments, rungProfile, optimization.Profile, heldBytes);
                    GamingTextMemory.Clear(); // a model is serving again, so nothing is waiting to be reloaded
                    if (deferSanityToBackground && sanityProbe is null
                        && (!hasSanityKey || !RuntimeSanityCache.IsVerified(sanityKey)))
                    {
                        ScheduleBackgroundSanityProbe(sanityKey, hasSanityKey, GetTextProcessId());
                    }
                    return attempt;
                }
                if (rememberedRung is not null && index == 0) TextLaunchEngineMemory.Shared.Forget(primaryRuntimeDirectory, model);
                firstFailure ??= attempt;
                lastFailure = attempt;
                // A Vulkan device whose launch never became healthy is skipped by the next device choice (bounded, ten minutes),
                // unless the launch ended because of cancellation or a game rather than the device.
                if (!ct.IsCancellationRequested && !GamingActive && GetMode() != "OFF" && rung.Engine == TextLaunchLadder.Engine.Vulkan
                    && VulkanDeviceSelector.IsDeviceFailure(attempt.Message)
                    && TextLaunchLadder.ReadValue(rungArguments, TextLaunchLadder.DeviceFlag) is { } failedDevice
                    && failedDevice.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase)
                    && index + 1 < rungs.Count && rungs[index + 1].Engine == TextLaunchLadder.Engine.Cpu)
                    VulkanDeviceSelector.MarkFailed(failedDevice);
                // Cancellation, and a game that started during the load, both end the ladder: a further rung would start a runtime during gaming.
                if (ct.IsCancellationRequested || GamingActive) break;
            }

            // A Portable machine with an unsupported Vulkan ICD can still chat
            // offline: the bundled CPU engine is the final real executable fallback
            // after the normal GPU ladder, never an external installed runtime.
            if (eagerRestoreStillOwned?.Invoke() == false) return SkippedEagerGamingRestore();
            if (selfContainedPortable && LocalAiPaths.FindBundledCpuRuntime() != null
                && !ct.IsCancellationRequested && !GamingActive)
            {
                if (!StopText())
                    return new RuntimeResult(false,
                        "GPU launch failed and the previous text process could not be stopped for CPU fallback.");
                RuntimeResult portableCpu = await StartCorporateCpuTextAsync(ct, modelPathOverride ?? model)
                    .ConfigureAwait(false);
                trace.Add("portable native CPU" +
                    (portableCpu.Success ? ": ready" : ": failed (" + FirstLine(portableCpu.Message) + ")"));
                if (portableCpu.Success)
                {
                    _lastTextLaunchTrace = trace.ToArray();
                    return portableCpu;
                }
                lastFailure = portableCpu;
            }
            _lastTextLaunchTrace = trace.ToArray();
            // A single attempt keeps its own message. Several attempts keep the first failure, which is the more useful diagnostic,
            // and add how the ladder ended so no rung's outcome is lost.
            string failure = firstFailure is null ? "The text runtime did not start."
                : trace.Count <= 1 ? firstFailure.Message
                : firstFailure.Message + " The launch ladder ended without a healthy runtime (" + string.Join(" -> ", trace)
                    + "). Last attempt: " + lastFailure?.Message;

            // A switch that fails must not leave the user with nothing. The runtime that was healthy before this start is relaunched
            // from its snapshot, unless the failure was cancellation, a game, a missing executable, or the very same model.
            if (previous is null || ct.IsCancellationRequested || GamingActive || PathsEqual(previous.ModelPath, model)
                || !File.Exists(previous.Executable))
                return new RuntimeResult(false, failure);
            if (!StopText())
                return new RuntimeResult(false, failure + " The text runtime did not stop, so the previous runtime was not restored.");
            RuntimeResult restored = await LaunchAndWaitAsync(previous.Executable, previous.Arguments.ToList(), previous.RuntimeDirectory,
                previous.ProfileLabel, LocalAiPaths.TextPidFile, previous.LaunchProfile, () => IsTextHealthyAsync(ct), () => StopText(),
                TimeSpan.FromMinutes(5), ct, ProbeTextOutputSanityAsync).ConfigureAwait(false);
            trace.Add("restore " + previous.ProfileLabel + (restored.Success ? ": ready" : ": failed (" + FirstLine(restored.Message) + ")"));
            _lastTextLaunchTrace = trace.ToArray();
            if (!restored.Success)
                return new RuntimeResult(false, failure + " Restoring the previous text runtime also failed: " + FirstLine(restored.Message) + ".");
            _lastTextLaunch = previous;
            return new RuntimeResult(false, failure + " The previous text runtime (" + previous.ProfileLabel + ") was restored.");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Test seam: VRAM in MiB held by a process id, or null when unknown (WDDM reports "[N/A]" per process).</summary>
    internal Func<int, CancellationToken, Task<long?>> ProcessVramMibProbe { get; set; } = static (pid, token) =>
        NvidiaSmiProbe.ComputeAppMemoryMibAsync(NvidiaSmiProbe.RunProcessAsync, pid, NvidiaSmiProbe.Timeout, token);

    /// <summary>Test seam: used VRAM of the whole card in MiB, or null when unknown.</summary>
    internal Func<CancellationToken, Task<int?>> CardUsedMibProbe { get; set; } = GpuMemoryReleaseWaiter.SampleUsedMibAsync;

    /// <summary>
    /// Bytes of VRAM held right now by PaRuX's own tracked llama-server, 0 when there is none or the figure is unknown.
    /// Only that process is counted: memory held by any other application stays occupied for the launch planner.
    /// The per-process figure from nvidia-smi is preferred; under WDDM it is "[N/A]", so the amount this process added to the
    /// card when it became healthy (recorded in its launch snapshot) is used instead, never more than the card uses now.
    /// </summary>
    internal async Task<long> MeasureResidentTextVramBytesAsync(CancellationToken ct)
    {
        int? pid = GetTextProcessId();
        if (pid is null) return 0;
        try
        {
            if (await GetVramMibAsync(ct).ConfigureAwait(false) <= 0) return 0;
            long? mib = await ProcessVramMibProbe(pid.Value, ct).ConfigureAwait(false);
            if (mib is > 0) return mib.Value * 1024L * 1024L;
            long recorded = _lastTextLaunch?.VramHeldBytes ?? 0;
            if (recorded <= 0) return 0;
            int? usedNow = await CardUsedMibProbe(ct).ConfigureAwait(false);
            return usedNow is int used ? Math.Min(recorded, (long)used * 1024L * 1024L) : 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return 0; }
    }

    /// <summary>Bounded wait for the driver to finish releasing the VRAM of the process that was just stopped. Never fails a launch.</summary>
    private static async Task WaitForReplacedTextVramReleaseAsync(CancellationToken ct)
    {
        try { await GpuMemoryReleaseWaiter.WaitForSettledAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
    }

    /// <summary>Seconds of idleness after which the Corporate Lite model is unloaded from RAM (llama-server reloads it on the next request).</summary>
    internal const int CorporateIdleUnloadSeconds = 300;

    /// <summary>The argument list of the Corporate Lite launch. Pure, so it is unit-tested without starting a process.</summary>
    internal static List<string> BuildCorporateCpuArguments(string model, int port, int logicalCores, int contextTokens = 4096,
        int idleUnloadSeconds = CorporateIdleUnloadSeconds) =>
    [
        "--model", model, "--alias", "local-coder", "--host", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--jinja", "--reasoning", "off",
        "--ctx-size", contextTokens.ToString(System.Globalization.CultureInfo.InvariantCulture), "--parallel", "1",
        // Leave cores to Teams/Outlook/Excel: half the logical cores, at least 2 and at most 8.
        "--threads", Math.Clamp(logicalCores / 2, 2, 8).ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--sleep-idle-seconds", idleUnloadSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        // Repacking keeps a second, private copy of the weights next to the memory-mapped file. Measured with the bundled
        // Qwen3-4B Q4_K_M on an 8-core laptop CPU: private memory 2.5 GB -> 0.8 GB, same generation speed, faster prompt
        // processing. On an 8 GB office PC that copy is the difference between fitting and paging.
        "--no-repack",
        "--no-webui"
    ];

    /// <summary>The Corporate Vulkan launch: the CPU argument list plus full GPU offload on the chosen device. Pure, so it is unit-tested.</summary>
    internal static List<string> BuildCorporateVulkanArguments(string model, int port, int logicalCores, int contextTokens,
        int idleUnloadSeconds, string device)
    {
        List<string> args = BuildCorporateCpuArguments(model, port, logicalCores, contextTokens, idleUnloadSeconds);
        args.AddRange(["--device", device, "--gpu-layers", "all"]);
        return args;
    }

    /// <summary>
    /// Corporate GPU attempt. Returns (null, note) when Vulkan was not attempted (disabled, absent, no adapter, no memory
    /// headroom, no usable device) and (result, note) when it was; the caller runs the CPU engine unless the result is a
    /// success. Never downloads, installs or terminates anything that PaRuX does not own.
    /// </summary>
    private async Task<(RuntimeResult? Result, string Note)> TryStartCorporateVulkanAsync(
        string model, SystemRamSnapshot? ram, double memoryCeiling, string cpuProfile, List<string> trace, CancellationToken ct)
    {
        string vulkanDir = LocalAiPaths.RuntimeVulkanPath;
        string vulkanExe = Path.Combine(vulkanDir, LocalAiPaths.LlamaServerExecutable);
        bool present = File.Exists(vulkanExe);
        GpuInventoryStatus? inventory = null;
        string? disable = Environment.GetEnvironmentVariable(CorporateGpuBackendPolicy.DisableEnvironmentVariable);
        if (present && !CorporateGpuBackendPolicy.IsDisabledByEnvironment(disable))
        {
            try { inventory = await Task.Run(InventoryProbe, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { inventory = null; }
        }
        CorporateGpuBackendPolicy.Decision decision = CorporateGpuBackendPolicy.Decide(
            corporate: true, disable, present, inventory, adapter => CorporateGpuBackendPolicy.RecentlyFailed(model, adapter));
        if (!decision.UseVulkan || decision.Adapter is null)
        {
            trace.Add("Corporate GPU: not used (" + decision.Reason + ")");
            _lastLaunchPlanExplanation = decision.Reason;
            return (null, string.Empty);
        }

        // Fail closed: the Vulkan footprint (shared memory included) must fit the same profile RAM ceiling.
        CorporateCpuMemoryPlanner.Plan plan;
        try
        {
            plan = CorporateGpuBackendPolicy.PlanVulkan(ram, memoryCeiling, 0,
                CpuFallbackAdmission.CreateContextEstimator(model), decision.Adapter);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException)
        {
            trace.Add("Corporate GPU: not used (model footprint could not be measured)");
            return (null, string.Empty);
        }
        if (!plan.Fits)
        {
            string why = "the GPU offload (shared memory included) does not fit the permitted RAM budget or the adapter";
            trace.Add("Corporate GPU: not used (" + why + ")");
            _lastLaunchPlanExplanation = "GPU skipped: " + why + "; running on the CPU.";
            return (null, string.Empty);
        }

        VulkanDeviceSelector.DeviceChoice device = await VulkanDeviceSelector.ChooseAsync(
            inventory, (long)Math.Ceiling(plan.NeededMib), null, ct, plannedAdapter: decision.Adapter).ConfigureAwait(false);
        if (device.Device is null || device.CpuFallback || device.UsedFallback)
        {
            trace.Add("Corporate GPU: not used (" + device.Reason + ")");
            _lastLaunchPlanExplanation = "GPU skipped: " + device.Reason;
            return (null, string.Empty);
        }

        int idle = CorporateCpuMemoryPlanner.IdleUnloadSeconds(plan);
        List<string> args = BuildCorporateVulkanArguments(model, TextPort, Environment.ProcessorCount,
            plan.ContextTokens, idle, device.Device);
        string profile = cpuProfile.Replace(" CPU (", " Vulkan (", StringComparison.Ordinal);
            RuntimeResult attempt = await LaunchAndWaitAsync(vulkanExe, args, vulkanDir, profile, LocalAiPaths.TextPidFile, null,
            () => IsTextHealthyAsync(ct), () => StopText(), CorporateGpuBackendPolicy.StartupTimeout, ct,
            BuildSanityProbe(vulkanDir, model, backgroundOnEnsure: false).Probe).ConfigureAwait(false);
        trace.Add("Corporate Vulkan " + device.Device + ": " + (attempt.Success ? "ready" : "failed (" + FirstLine(attempt.Message) + ")"));
        if (attempt.Success)
        {
            _lastTextLaunch = new TextLaunchSnapshot(model, vulkanExe, vulkanDir, args, profile, null);
            GamingTextMemory.Clear();
            _lastLaunchPlanExplanation = "GPU offload: " + decision.Reason + " Device " + device.Device + ".";
            string ctxNote = plan.Reduced ? " The context was reduced to " + plan.ContextTokens + " tokens to stay within the memory limits." : string.Empty;
            return (attempt, " GPU offload active (Vulkan, " + decision.Adapter.Name + "; shared memory counted in the RAM limit)." + ctxNote);
        }
        if (!ct.IsCancellationRequested)
        {
            // Remember the failure so every following message does not wait for another GPU timeout.
            CorporateGpuBackendPolicy.MarkFailed(model, decision.Adapter);
            _lastLaunchPlanExplanation = "GPU launch failed; CPU fallback requires a fresh memory check.";
        }
        return (attempt, " GPU start failed (" + FirstLine(attempt.Message) + "); running on the CPU engine instead.");
    }

    private async Task<RuntimeResult> StartCorporateCpuTextAsync(CancellationToken ct, string? modelPathOverride,
        bool allowSmallFallback = false)
    {
        bool corporate = CorporateMode.IsActive;
        if (corporate && modelPathOverride is null && LocalAiPaths.TryReadCorporatePortableChatPin(out string? portablePin))
        {
            if (portablePin is null)
                return new RuntimeResult(false, LocalAiPaths.CorporatePortableChatPinRecovery);
            // Treat a resolved library pin as exact, not as the old saved-path fallback lane.
            modelPathOverride = portablePin;
        }
        CorporateCpuBundleObservation? bundle = corporate ? LocalAiPaths.ObserveBundledCorporateCpuRuntime() : null;
        string? runtime = bundle is null ? LocalAiPaths.FindBundledCpuRuntime() : bundle.Directory;
        if (runtime == null) return new RuntimeResult(false,
            bundle?.RecoveryMessage ?? "The bundled CPU runtime (llama.cpp-*-cpu) was not found.");
        // A live explicit request never silently falls back. A previously saved
        // Chat role that was moved/deleted (or points to a projector) may use the
        // package-pinned starter, with a visible warning in the result message.
        CorporateTextModelChoice choice = CorporateTextModelChoicePolicy.Resolve(
            modelPathOverride,
            corporate ? LocalAiPaths.GetRoleOverride("standard") : LocalAiPaths.GetPortableOwnedRoleModel("standard"),
            corporate ? LocalAiPaths.FindBundledCorporateModel() : LocalAiPaths.FindBundledPortableModel(),
            IsUsableCorporateTextGguf);
        string? model = choice.Path;
        if (model == null || !IsUsableCorporateTextGguf(model))
            return new RuntimeResult(false,
                "The selected offline text GGUF model is missing or incompatible. Import or choose an installed text model in Model Hub.");
        string fallbackNotice = choice.RecoveredFromSavedChoice
            ? " Saved Chat model was unavailable; the bundled starter is in use. Choose a new model in Model Hub."
            : string.Empty;
        string profile = Path.GetFileNameWithoutExtension(model) +
            (corporate ? " CPU (Corporate Lite)" : " CPU (Standard Portable)");
        // The package default may be replaced by a smaller bundled model ONLY when nothing was requested (no named model, no saved
        // Chat assignment). Saved settings are never rewritten by this path.
        bool smallFallbackEligible = allowSmallFallback && corporate
            && CorporateSmallModelFallback.Eligible(true, corporate, CorporateSmallModelFallback.IsUnassignedPackageDefault(model));
        CorporateSmallModelFallback.Memory smallMemory = CorporateSmallModelFallback.Memory.Shared;
        if (smallFallbackEligible && smallMemory.Get(model) is { } remembered
            && IsExactCorporateCpuModelPath(GetActiveTextModelPath(), remembered.FallbackModelPath)
            && await IsTextHealthyAsync(ct).ConfigureAwait(false))
        {
            // The remembered fallback is serving: do not stop and reload it for every request. Look at the default model again
            // only when free RAM grew significantly since the decision (this resident's own memory counts as reclaimable).
            SystemRamSnapshot? keepRam = CorporateRamSnapshot();
            double keepCeiling = ExecutionProfileStore.Current.Get(model).Effective.Budget.MaxSystemRamPercent;
            double effectiveMib = keepRam?.IsValid == true
                ? RuntimeMemoryBudget.CalculateCorporateAvailableBytes(keepRam, keepCeiling, GetTextWorkingSetBytes()) / 1048576d
                : remembered.AvailableMib;
            bool fitsNow = false;
            if (CorporateSmallModelFallback.Memory.GrewSignificantly(remembered, effectiveMib))
            {
                try { fitsNow = CorporateCpuMemoryPlanner.ForModel(model, keepRam, keepCeiling, GetTextWorkingSetBytes()).Fits; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                    or ArgumentException or NotSupportedException) { fitsNow = false; }
            }
            if (smallMemory.ShouldKeepFallback(remembered, effectiveMib, fitsNow))
            {
                CorporateFallbackNotice? keptNotice = CorporateSmallModelFallback.CurrentFor(remembered.FallbackModelPath);
                return new RuntimeResult(true, "Already running: " + Path.GetFileNameWithoutExtension(remembered.FallbackModelPath)
                    + " CPU (Corporate Lite)" + (keptNotice is null ? string.Empty : " " + keptNotice.Combined));
            }
        }
        if (IsExactCorporateCpuModelPath(GetActiveTextModelPath(), model)
            && await IsTextHealthyAsync(ct).ConfigureAwait(false))
            return new RuntimeResult(true, "Already running: " + profile + fallbackNotice);
        if (ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server") && !StopText())
            return new RuntimeResult(false, "The previous text runtime did not stop, so the requested model was not started.");
        if (corporate)
        {
            // Any prior fallback ceased to be the serving runtime. Never carry its announcement into a new cold start.
            CorporateSmallModelFallback.ClearPublished();
        }
        // Only PaRuX-owned outgoing text was stopped above. Sample the OS AFTER
        // that release and choose the largest CPU KV context the user's existing
        // memory ceiling permits. The model itself is never silently changed.
        SystemRamSnapshot? ram = CorporateRamSnapshot();
        double memoryCeiling = ExecutionProfileStore.Current.Get(model).Effective.Budget.MaxSystemRamPercent;
        CorporateCpuMemoryPlanner.Plan memory;
        try { memory = CorporateCpuMemoryPlanner.ForModel(model, ram, memoryCeiling); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or NotSupportedException)
        {
            return new RuntimeResult(false,
                "The Corporate CPU model memory footprint could not be measured safely (" + ex.GetType().Name + "). No model was started.");
        }
        // One bounded pressure-recovery pass: only PaRuX's own *idle* ONNX
        // embedding/reranker sessions may be released. Active RAG/indexing,
        // the selected GGUF, Outlook, Teams and IT protections are untouched.
        // Re-read Windows memory after disposal; do not assume reported
        // available RAM increased merely because a session was disposed.
        if (!memory.Fits && corporate && !ct.IsCancellationRequested)
        {
            int released = 0;
            try
            {
                released = PaRuX.Server.Knowledge.KnowledgeContextProvider.Current
                    ?.ReleaseIdleRetrievalModelsForMemoryPressure() ?? 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "Corporate retrieval memory reclaim was skipped: " + ex.GetType().Name);
            }
            if (released > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);
                ram = CorporateRamSnapshot();
                try { memory = CorporateCpuMemoryPlanner.ForModel(model, ram, memoryCeiling); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or InvalidDataException or ArgumentException or NotSupportedException)
                {
                    return new RuntimeResult(false,
                        "PaRuX released its idle retrieval engines, but the CPU model footprint could not be measured safely. No model was started.");
                }
            }
        }
        CorporateFallbackNotice? smallModelNotice = null;
        double fallbackAvailableMib = 0;
        async Task<string?> PickBundledCpuAlternateAsync()
        {
            const string changedChoice = "The selected Chat model changed during Corporate fallback checks. No model was changed.";
            string refusal = CorporateCpuMemoryPlanner.Shortfall(memory, ram, memoryCeiling);
            if (!smallFallbackEligible || !CorporateSmallModelFallback.IsUnassignedPackageDefault(model))
                return refusal;
            // Bounded (at most CorporateSmallModelFallback.MaxAttempts), planner-admitted, manifest-listed, largest first. A model
            // the planner refuses is never launched; if none fits the refusal above stands, with guidance.
            IReadOnlyList<string> alternates = await CorporateSmallModelFallback.ResolveForCurrentPackageAsync(
                model, IsUsableCorporateTextGguf, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // The caller may have chosen a Chat model while the manifest was being checked.
            if (!CorporateSmallModelFallback.IsUnassignedPackageDefault(model))
                return changedChoice;
            if (alternates.Count != 0)
            {
                // A package file can take time to verify. Admit the actual CPU
                // choice against memory observed after that verification, not before.
                ram = CorporateRamSnapshot();
                memoryCeiling = ExecutionProfileStore.Current.Get(model).Effective.Budget.MaxSystemRamPercent;
                try { memory = CorporateCpuMemoryPlanner.ForModel(model, ram, memoryCeiling); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                    or ArgumentException or NotSupportedException)
                {
                    return "The selected model footprint could not be measured safely. No model was changed.";
                }
                ct.ThrowIfCancellationRequested();
                if (!CorporateSmallModelFallback.IsUnassignedPackageDefault(model)) return changedChoice;
                if (memory.Fits) return null;
                refusal = CorporateCpuMemoryPlanner.Shortfall(memory, ram, memoryCeiling);
                if (ram?.IsValid != true) return refusal;
            }
            var admittedPlans = new Dictionary<string, (CorporateCpuMemoryPlanner.Plan Plan, double Ceiling)>(StringComparer.OrdinalIgnoreCase);
            CorporateSmallModelFallback.Selection chosen = CorporateSmallModelFallback.Choose(alternates, alt =>
            {
                double altCeiling = ExecutionProfileStore.Current.Get(alt).Effective.Budget.MaxSystemRamPercent;
                CorporateCpuMemoryPlanner.Plan altPlan = CorporateCpuMemoryPlanner.ForModel(alt, ram, altCeiling);
                if (altPlan.Fits) admittedPlans[alt] = (altPlan, altCeiling);
                return altPlan.Fits;
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (!CorporateSmallModelFallback.IsUnassignedPackageDefault(model)) return changedChoice;
            if (chosen.ModelPath is null || !admittedPlans.TryGetValue(chosen.ModelPath, out var picked))
            {
                smallMemory.Forget();
                CorporateSmallModelFallback.ClearPublished();
                return CorporateSmallModelFallback.AppendNoSmallModelFits(refusal, chosen.Tried);
            }
            string defaultModel = model;
            smallModelNotice = CorporateSmallModelFallback.BuildNotice(defaultModel, chosen.ModelPath, memory.NeededMib, memory.AvailableMib);
            fallbackAvailableMib = memory.AvailableMib;
            model = chosen.ModelPath;
            memory = picked.Plan;
            memoryCeiling = picked.Ceiling;
            profile = Path.GetFileNameWithoutExtension(model) + " CPU (Corporate Lite)";
            return null;
        }
        if (!memory.Fits)
        {
            string? refusal = await PickBundledCpuAlternateAsync().ConfigureAwait(false);
            if (refusal is not null) return new RuntimeResult(false, refusal);
        }
        if (bundle is not null && !bundle.MatchesRunnableBundle(LocalAiPaths.ObserveBundledCorporateCpuRuntime()))
            return new RuntimeResult(false, CorporateCpuBundleObservation.ChangedRecovery);
        string? portRefusal = ChooseTextPortForLaunch();
        if (portRefusal != null) return new RuntimeResult(false, portRefusal);
        // Corporate only: try the bundled, hash-pinned Vulkan engine first when an adapter is usable and IT has not disabled
        // it. Any failure (no driver, VM without GPU, allocation error, timeout, implausible output) stops that process and
        // falls back only after fresh CPU memory admission. An explicitly
        // selected model is never replaced.
        string gpuNotice = string.Empty;
        bool fallbackReported = false;
        var launchTrace = new List<string>();
        if (smallModelNotice is not null)
            launchTrace.Add("Memory fallback candidate: " + smallModelNotice.UsedName);
        if (corporate)
        {
            (RuntimeResult? gpuResult, string gpuNote) = await TryStartCorporateVulkanAsync(
                model, ram, memoryCeiling, profile, launchTrace, ct).ConfigureAwait(false);
            gpuNotice = gpuNote;
            if (gpuResult is not null)
            {
                if (gpuResult.Success)
                {
                    if (smallModelNotice is not null)
                        fallbackReported = CorporateSmallModelFallback.CommitReadyLaunch(smallModelNotice, fallbackAvailableMib, gpuResult.Success, ct);
                    else
                    {
                        smallMemory.Forget();
                        CorporateSmallModelFallback.ClearPublished();
                    }
                    _lastTextLaunchTrace = launchTrace.ToArray();
                    // The busy verdict is about this PC's system RAM, so it is reported for the GPU engine too, not only for CPU.
                    _corporateBusyAdmission = memory.Busy;
                    return gpuResult with
                    {
                        Message = gpuResult.Message + gpuNotice + fallbackNotice
                            + (memory.Busy ? " " + CorporateMemoryMessages.Busy : string.Empty)
                            + (fallbackReported && smallModelNotice is not null ? " " + smallModelNotice.Combined : string.Empty)
                    };
                }
                // Cancellation (or a runtime that would not stop) is not a GPU fault: no CPU launch behind the caller's back.
                if (ct.IsCancellationRequested) return gpuResult;
                if (ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server") && !StopText())
                    return new RuntimeResult(false, gpuResult.Message
                        + " The Vulkan runtime did not stop, so the CPU fallback was not started.");

                // Vulkan may have spent its full startup budget waiting for readiness. The
                // old RAM sample is not authority to launch another process after that wait.
                ct.ThrowIfCancellationRequested();
                const string notStarted = "The Vulkan start failed and the CPU fallback was not started. ";
                RuntimeResult RefuseCpu(string reason)
                {
                    launchTrace.Add("Corporate CPU: not started (fresh memory admission failed)");
                    _lastTextLaunchTrace = launchTrace.ToArray();
                    _lastLaunchPlanExplanation = notStarted + reason;
                    return new RuntimeResult(false, _lastLaunchPlanExplanation);
                }

                ram = CorporateRamSnapshot();
                try { memory = CorporateCpuMemoryPlanner.ForModel(model, ram, memoryCeiling); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                    or ArgumentException or NotSupportedException)
                {
                    return RefuseCpu("The selected model footprint could not be measured safely. No model was changed.");
                }
                ct.ThrowIfCancellationRequested();
                if (!memory.Fits)
                {
                    // One smaller-model selection per cold start. Never silently
                    // substitute an explicitly selected or already-replaced model.
                    if (smallModelNotice is not null || !smallFallbackEligible || ram?.IsValid != true)
                        return RefuseCpu(CorporateCpuMemoryPlanner.Shortfall(memory, ram, memoryCeiling));
                    string? refusal = await PickBundledCpuAlternateAsync().ConfigureAwait(false);
                    if (refusal is not null) return RefuseCpu(refusal);
                    ct.ThrowIfCancellationRequested();
                    if (smallModelNotice is not null)
                        launchTrace.Add("Memory fallback candidate after Vulkan: " + smallModelNotice.UsedName);
                }
                _lastLaunchPlanExplanation = smallModelNotice is not null
                    ? "GPU launch failed; the smaller bundled model passed the fresh CPU memory check."
                    : "GPU launch failed; the same model passed the fresh CPU memory check.";
            }
        }
        int idleUnloadSeconds = CorporateCpuMemoryPlanner.IdleUnloadSeconds(memory);
        List<string> args = BuildCorporateCpuArguments(model, TextPort, Environment.ProcessorCount,
            memory.ContextTokens, idleUnloadSeconds);
        if (bundle is not null && !bundle.MatchesRunnableBundle(LocalAiPaths.ObserveBundledCorporateCpuRuntime()))
            return new RuntimeResult(false, CorporateCpuBundleObservation.ChangedRecovery);
        string exe = Path.Combine(runtime, LocalAiPaths.LlamaServerExecutable);
        RuntimeResult result = await LaunchAndWaitAsync(exe, args, runtime, profile, LocalAiPaths.TextPidFile, null,
            () => IsTextHealthyAsync(ct), () => StopText(), TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        if (corporate)
        {
            launchTrace.Add("Corporate CPU: " + (result.Success ? "ready" : "failed (" + FirstLine(result.Message) + ")"));
            _lastTextLaunchTrace = launchTrace.ToArray();
        }
        if (result.Success)
        {
            _lastTextLaunch = new TextLaunchSnapshot(model, exe, runtime, args, profile, null);
            GamingTextMemory.Clear();
            if (smallModelNotice is not null)
                fallbackReported = CorporateSmallModelFallback.CommitReadyLaunch(smallModelNotice, fallbackAvailableMib, result.Success, ct);
        }
        else if (smallModelNotice is not null)
        {
            // A fallback that did not start is not remembered or announced as running.
            smallMemory.Forget();
            CorporateSmallModelFallback.ClearPublished();
        }
        if (result.Success && smallModelNotice is null && corporate)
        {
            smallMemory.Forget();
            CorporateSmallModelFallback.ClearPublished();
        }
        if (result.Success && gpuNotice.Length > 0) result = result with { Message = result.Message + gpuNotice };
        // Tell the user what changed, rather than claiming a 4096-token context
        // while a memory-constrained 2048/3072-token instance is running.
        string contextNotice = result.Success && memory.Reduced
            ? " Corporate memory-aware mode used a " + memory.ContextTokens
                + "-token context (instead of 4096) to keep the selected model within the configured RAM limit."
            : string.Empty;
        if (result.Success && memory.Busy) contextNotice += " " + CorporateMemoryMessages.Busy;
        // Keep the busy admission observable (runtime status) for as long as this model stays resident, not only in the load message.
        _corporateBusyAdmission = result.Success && memory.Busy;
        if (result.Success && idleUnloadSeconds < CorporateIdleUnloadSeconds)
            contextNotice += " The CPU engine was configured to release its idle model after "
                + idleUnloadSeconds + " seconds to reduce PaRuX RAM use between requests.";
        if (fallbackReported && smallModelNotice is not null) contextNotice += " " + smallModelNotice.Combined;
        return result.Success && (choice.RecoveredFromSavedChoice || contextNotice.Length > 0)
            ? result with { Message = result.Message + contextNotice + fallbackNotice }
            : result;
    }

    /// <summary>True when the model that actually launches is the profile's own default file. A fallback (for example the
    /// bundled 4B starter) must be labelled with its real name, never with the flagship it replaces.</summary>
    internal static bool IsProfileDefaultModel(string? resolvedModel, string? profileDefaultModel) =>
        !string.IsNullOrWhiteSpace(resolvedModel) && !string.IsNullOrWhiteSpace(profileDefaultModel)
        && string.Equals(Path.GetFullPath(resolvedModel), Path.GetFullPath(profileDefaultModel), StringComparison.OrdinalIgnoreCase);

    private static bool IsUsableCorporateTextGguf(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            return CorporateModelImportPolicy.IsAcceptableModel(
                Path.GetFileName(path), new FileInfo(path).Length)
                && CorporateModelImportPolicy.HasGgufHeader(path);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public Task<RuntimeResult> StartMediaAssistantAsync(CancellationToken ct) => StartMediaAssistantAsync(ct, null);

    /// <param name="onOutgoingTextReleased">Runs once, right before the assistant's own (slow) model load begins, i.e. after
    /// the previous text resident has stopped and every precondition has passed. StartMediaAsync starts ComfyUI there so the
    /// two cold starts overlap instead of queueing. It is not called when the assistant is already resident or the start is refused.</param>
    internal async Task<RuntimeResult> StartMediaAssistantAsync(CancellationToken ct, Action? onOutgoingTextReleased)
    {
        string wanted = MediaAssistantProfileLabel;
        ct.ThrowIfCancellationRequested();
        using FileStream? modelLease = LocalAiPaths.OpenStandardMediaAssistant(out string model, out var assistantFile);
        if (assistantFile == LocalAiPaths.MediaAssistantFileState.OccupiedUnusable)
            return new RuntimeResult(false, LocalAiPaths.UnusableMediaAssistant);
        string profile = ReadTrimmed(LocalAiPaths.ActiveProfileFile);
        if (modelLease is null)
        {
            // Do not disrupt an unrelated chat runtime just to report a missing model, but retire a previous media assistant
            // that cannot satisfy this run. Never use the uncensored file merely because it is the only one installed.
            if (IsMediaAssistantProfile(profile) && ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server") && !StopText())
                return new RuntimeResult(false, "The previous media assistant did not stop. The standard media assistant is not installed.");
            return new RuntimeResult(false, "The standard media assistant is not installed. Run guided media setup to install it.");
        }

        if (CanReuseStandardMediaAssistant(profile, GetActiveTextModelPath(), model)
            && GetVerifiedTextLaunchProcessId() is int residentPid
            && await IsTextHealthyAsync(ct).ConfigureAwait(false)
            && GetVerifiedTextLaunchProcessId() == residentPid)
            return new RuntimeResult(true, "Already running.");
        if (ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server") && !StopText())
            return new RuntimeResult(false, "The previous text runtime did not stop, so the media assistant was not started.");

        // The assistant answers chat for the whole media burst window (about a minute) and writes the image prompts. Measured on the
        // RTX 5080 with this exact argv: 27 tok/s on the Vulkan build against 178 tok/s on CUDA for the same 4B model, with the same
        // ~3.2 GiB of VRAM and a Z-Image job still fitting beside it. So an NVIDIA machine with the CUDA runtime installed uses CUDA;
        // everything else keeps the Vulkan build.
        string assistantRuntime = LocalAiPaths.RuntimeVulkanPath;
        try
        {
            TextLaunchTier assistantTier = TextLaunchTierSelector.Select(InventoryProbe(), await GetVramMibAsync(ct).ConfigureAwait(false));
            if (assistantTier.HeavyGpu && assistantTier.Backend == TextRuntimeBackend.Cuda)
                assistantRuntime = LocalAiPaths.ResolveGpuTextRuntimePath(preferCuda: true);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* inventory unreadable: the Vulkan assistant is the known-good fallback */ }
        string exe = Path.Combine(assistantRuntime, LocalAiPaths.LlamaServerExecutable);
        if (!File.Exists(exe)) return new RuntimeResult(false, "File not found: " + exe);
        if (!File.Exists(model)) return new RuntimeResult(false, "File not found: " + model);
        string? portRefusal = ChooseTextPortForLaunch();
        if (portRefusal != null) return new RuntimeResult(false, portRefusal);

        var args = new List<string>
        {
            "--model", model, "--alias", "local-coder","--host", "127.0.0.1", "--port", TextPort.ToString(),
            "--ctx-size", "16384", "--parallel", "1", "--batch-size", "256",
            "--ubatch-size", "64", "--flash-attn", "on", "--cache-type-k", "q8_0", "--cache-type-v", "q8_0", "--jinja", "--reasoning", "auto",
            "--reasoning-effort", "low", "--reasoning-budget", "768", "--temp", "0.8", "--top-p", "0.95", "--top-k", "40", "--min-p", "0.02",
            "--gpu-layers", "all", "--sleep-idle-seconds", "-1"
        };
        if (PathsEqual(assistantRuntime, LocalAiPaths.RuntimeVulkanPath)) { args.Add("--device"); args.Add(VulkanDeviceSelector.ArgumentFor(VulkanDeviceSelector.ResolveBlockingChoice(await Task.Run(InventoryProbe, ct).ConfigureAwait(false)))); }
        args.AddRange(WebUiArguments());
        onOutgoingTextReleased?.Invoke();
        var assistantWatch = Stopwatch.StartNew();
        RuntimeResult assistantResult = await LaunchAndWaitAsync(exe, args, assistantRuntime, wanted, LocalAiPaths.TextPidFile,
            null, () => IsTextHealthyAsync(ct), () => StopText(), TimeSpan.FromMinutes(3), ct,
            BuildSanityProbe(assistantRuntime, model, backgroundOnEnsure: false).Probe, mediaAssistantLaunch: true).ConfigureAwait(false);
        MediaSwapTimings.Record("media-assistant-launch", assistantWatch.Elapsed, assistantResult.Success ? "ready" : "failed");
        return assistantResult;
    }

    /// <summary>What an in-flight ComfyUI launch has done to the machine, so a failed or cancelled caller can undo exactly that.</summary>
    private static readonly Uri StandardComfyVideoAddress = new("http://127.0.0.1:8188/");
    private OwnedComfyVideoLaunch? _ownedComfyVideoLaunch;

    private sealed class ComfyLaunchState
    {
        public volatile bool ProcessStarted;
        public ManagedProcessRecord? ExactProcess;
        public ComfyRuntimeStore.ActiveMediaOfferPackage? StandardVideoPackage;
    }

    private const int LaunchHealthPollMs = 500;

    public Task<RuntimeResult> StartMediaAsync(CancellationToken ct) => StartMediaAsync(ct, explicitOwnerStart: false);

    internal async Task<RuntimeResult> StartMediaAsync(CancellationToken ct, bool explicitOwnerStart,
        Action? attestedReplacement = null, StandardVideoPreflightLease? standardPreflight = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        ManagedProcessRecord? priorMedia = null;
        TextLaunchBinding? priorAssistant = null;
        DateTime? replacementDispatchUtc = null;
        try
        {
            if (GamingActive) return new RuntimeResult(false, "A game is currently active; local AI start is blocked.");
            if (!await HasHeavyGpuAsync(ct).ConfigureAwait(false))
                return new RuntimeResult(false, "No sufficiently powerful GPU detected; this feature needs one.");

            var total = Stopwatch.StartNew();
            // The assistant's model load and ComfyUI's cold start are independent and both slow. ComfyUI begins as soon as the
            // outgoing text resident has stopped (so the RAM admission that discounted it still holds) and runs beside the
            // assistant load. Neither touches the other's VRAM: the assistant is a small Vulkan model, ComfyUI loads no weights yet.
            using var overlapCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var comfyState = new ComfyLaunchState();
            Task<RuntimeResult>? comfy = null;
            long comfyStartedAtMs = -1;
            void BeginComfy()
            {
                if (comfy != null) return;
                comfyStartedAtMs = total.ElapsedMilliseconds;
                comfy = Task.Run(() => EnsureComfyRunningAsync(comfyState, overlapCts.Token,
                    standardPreflight: explicitOwnerStart ? null : standardPreflight), CancellationToken.None);
            }

            if (attestedReplacement != null && OperatingSystem.IsWindows())
            {
                priorMedia = ReadManagedProcessRecord(LocalAiPaths.MediaPidFile);
                priorAssistant = ReadTextLaunchBinding();
                replacementDispatchUtc = DateTime.UtcNow;
            }
            RuntimeResult assistant;
            try { assistant = await StartMediaAssistantAsync(ct, BeginComfy).ConfigureAwait(false); }
            catch
            {
                await AbandonOverlappedComfyAsync(comfy, comfyState, overlapCts).ConfigureAwait(false);
                throw;
            }
            if (!assistant.Success)
            {
                await AbandonOverlappedComfyAsync(comfy, comfyState, overlapCts).ConfigureAwait(false);
                return assistant;
            }

            bool overlapped = comfy != null;
            BeginComfy();
            RuntimeResult launched;
            try { launched = await comfy!.WaitAsync(ct).ConfigureAwait(false); }
            catch
            {
                await AbandonOverlappedComfyAsync(comfy, comfyState, overlapCts).ConfigureAwait(false);
                throw;
            }
            MediaSwapTimings.Record("media-runtime-start", total.Elapsed,
                (overlapped ? "comfy overlapped with assistant, began at +" + comfyStartedAtMs + " ms; " : "comfy after assistant; ")
                + (launched.Success ? "ready" : "failed"));
            if (!explicitOwnerStart && launched.Success && standardPreflight is not null)
                RecordStandardComfyVideoLaunch(comfyState, standardPreflight, ct);
            if (explicitOwnerStart && launched.Success)
            {
                AdoptExplicitlyStartedPrewarm(ct);
                launched = launched with { ExplicitMediaIdleStillOwned = CaptureExplicitMediaIdleOwnership(ct) };
            }
            return launched;
        }
        finally
        {
            try
            {
                if (replacementDispatchUtc is { } dispatch &&
                    (MediaIdleReleaseService.HasNewOwnedRuntime(priorAssistant, GetVerifiedCurrentTextLaunchBinding(),
                        launch => (launch.Identity.ProcessId, launch.Identity.StartTimeUtcTicks),
                        launch => HasMediaAssistantProfile && ManagedListenerOwnership.IsStrictlyOwnedBy(TextPort, launch.Identity.ProcessId)
                            && ReferenceEquals(launch, GetVerifiedCurrentTextLaunchBinding()), dispatch, () => DateTime.UtcNow) ||
                     MediaIdleReleaseService.HasNewOwnedRuntime(priorMedia, ReadOwnedMediaStartRecord(),
                        record => (record.ProcessId, record.StartTimeUtcTicks),
                        record => ManagedListenerOwnership.IsStrictlyOwnedBy(MediaPortForTests, record.ProcessId)
                            && record == ReadOwnedMediaStartRecord(), dispatch, () => DateTime.UtcNow)))
                    attestedReplacement!();
            }
            catch (Exception ex) when (MediaIdleReleaseService.IsObservationFailure(ex)) { }
            finally { _gate.Release(); }
        }
    }

    private static ManagedProcessRecord? ReadOwnedMediaStartRecord()
    {
        using Process? media = GetManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw");
        return media is null ? null : ReadExactPrewarmIdentity(media);
    }

    private Func<bool>? CaptureExplicitMediaIdleOwnership(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        int mediaPort = MediaPortForTests;
        int textPort = TextPort;
        long lifecycle = TextLifecycleVersion;
        return MediaIdleReleaseService.CaptureExplicitStartOwnership(
            () => !ct.IsCancellationRequested && !GamingActive && HasMediaAssistantProfile
                && mediaPort == MediaPortForTests && textPort == TextPort && lifecycle == TextLifecycleVersion,
            ReadOwnedMediaStartRecord,
            GetVerifiedCurrentTextLaunchBinding,
            peer => ManagedListenerOwnership.IsStrictlyOwnedBy(mediaPort, peer.ProcessId),
            peer => ManagedListenerOwnership.IsStrictlyOwnedBy(textPort, peer.Identity.ProcessId));
    }

    /// <summary>A start that failed or was cancelled after ComfyUI had already begun must not leave that ComfyUI behind: before
    /// the overlap, nothing started ComfyUI unless the assistant had come up first.</summary>
    private async Task AbandonOverlappedComfyAsync(Task<RuntimeResult>? comfy, ComfyLaunchState state, CancellationTokenSource overlapCts)
    {
        if (comfy == null) return;
        overlapCts.Cancel();
        try { await comfy.ConfigureAwait(false); } catch { /* cancelled or failed: the stop below is the cleanup */ }
        if (state.ProcessStarted && !StopMedia())
            Trace.TraceWarning("An overlapped ComfyUI start was abandoned, but its process did not stop and stays tracked.");
    }

    /// <summary>ComfyUI half of the media start: reuse a healthy one, replace a half-dead one, otherwise launch with the measured flags.</summary>
    private async Task<RuntimeResult> EnsureComfyRunningAsync(ComfyLaunchState state, CancellationToken ct,
        bool capturePrewarmIdentity = false, StandardVideoPreflightLease? standardPreflight = null)
    {
        if (await IsMediaHealthyAsync(ct).ConfigureAwait(false)) return new RuntimeResult(true, "Already running.");
        if (ManagedRuntimeMayBeRunning(LocalAiPaths.MediaPidFile, "python", "pythonw") && !StopMedia())
            return new RuntimeResult(false, "The media runtime did not stop, so it was not restarted.");
        if (!File.Exists(LocalAiPaths.ComfyPython) || !File.Exists(LocalAiPaths.ComfyMain))
            return new RuntimeResult(false, "ComfyUI is incomplete at " + LocalAiPaths.ComfyRoot);

        // Clearing the in-memory evidence neither stops nor starts anything. A
        // new child never inherits a previously admitted resident's witness.
        Volatile.Write(ref _ownedComfyVideoLaunch, null);
        if (!capturePrewarmIdentity && CanObserveStandardVideoLaunch(standardPreflight, ct))
            state.StandardVideoPackage = ReadMarkedMediaVideoPackage();
        bool recordExactProcess = capturePrewarmIdentity || state.StandardVideoPackage is not null;

        var comfyWatch = Stopwatch.StartNew();
        // Tuning flags: the ones measured faster AND output-equivalent on this PC for this exact ComfyUI + PyTorch (see
        // ComfyMediaOptimizer), otherwise the defaults PaRuX has always used. A launch failure with measured flags forgets them.
        ComfyLaunchArguments.Resolution tuning = ComfyLaunchArguments.ResolveForLaunch();
        // SEC-F01: loopback bind and port are pinned by ComfyLaunchArguments; tuning flags can never re-bind ComfyUI.
        List<string> BuildArgs(IEnumerable<string> flags) => ComfyLaunchArguments.ForManagedLaunch(LocalAiPaths.ComfyMain, MediaPort, flags);
        state.ProcessStarted = true;
        RuntimeResult launched = await LaunchAndWaitAsync(LocalAiPaths.ComfyPython, BuildArgs(tuning.Arguments), LocalAiPaths.ComfyApp, null,
            LocalAiPaths.MediaPidFile, null, () => IsMediaHealthyAsync(ct), () => StopMedia(), TimeSpan.FromMinutes(3), ct,
            onMediaProcessRecorded: recordExactProcess ? record => state.ExactProcess = record : null).ConfigureAwait(false);
        if (!launched.Success && tuning.Source != "default" && !ct.IsCancellationRequested)
        {
            if (tuning.Fingerprint is not null) new ComfyOptimizationStore().Invalidate(tuning.Fingerprint, launched.Message);
            state.ExactProcess = null;
            launched = await LaunchAndWaitAsync(LocalAiPaths.ComfyPython, BuildArgs(ComfyLaunchArguments.Legacy), LocalAiPaths.ComfyApp, null,
                LocalAiPaths.MediaPidFile, null, () => IsMediaHealthyAsync(ct), () => StopMedia(), TimeSpan.FromMinutes(3), ct,
                onMediaProcessRecorded: recordExactProcess ? record => state.ExactProcess = record : null).ConfigureAwait(false);
        }
        MediaSwapTimings.Record("comfyui-launch", comfyWatch.Elapsed, launched.Success ? "ready" : "failed");
        // A freshly adopted ComfyUI build is on probation: its first real launches decide whether it stays or is rolled back.
        ManagedRuntimeLaunchObserver.Report(LocalAiPaths.ComfyRoot, launched.Success, launched.Message);
        return launched;
    }

    private bool CanObserveStandardVideoLaunch(StandardVideoPreflightLease? standardPreflight, CancellationToken ct) =>
        OperatingSystem.IsWindows() && MediaPortForTests == MediaPort && !GamingActive && !ct.IsCancellationRequested
        && standardPreflight?.IsCurrent() == true && MediaContentLaneStore.Get() == MediaContentLanes.Standard;

    private static ComfyRuntimeStore.ActiveMediaOfferPackage? ReadMarkedMediaVideoPackage()
    {
        try
        {
            var package = new ComfyRuntimeStore().ObserveActiveMediaOfferPackage();
            return package is { HasManagedMarker: true, Identity: not null } ? package : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private void RecordStandardComfyVideoLaunch(ComfyLaunchState state, StandardVideoPreflightLease scope, CancellationToken ct)
    {
        if (!state.ProcessStarted || state.StandardVideoPackage is not { } package
            || state.ExactProcess is not { ImagePath: { Length: > 0 } path } record
            || !CanObserveStandardVideoLaunch(scope, ct)) return;
        var peer = new ExpectedPeerIdentity(record.ProcessId, record.StartTimeUtcTicks, path);
        var witnessed = new OwnedComfyVideoLaunch(peer, package, StandardComfyVideoAddress);
        if (MatchesOwnedComfyVideoLaunch(witnessed) && CanObserveStandardVideoLaunch(scope, ct))
            Volatile.Write(ref _ownedComfyVideoLaunch, witnessed);
    }

    private static bool MatchesOwnedComfyVideoLaunch(OwnedComfyVideoLaunch launch)
    {
        try
        {
            if (launch.Peer.ProcessId <= 0 || launch.Peer.StartTimeUtcTicks <= 0
                || !string.Equals(launch.Peer.ImagePath, LocalAiPaths.ComfyPython, StringComparison.OrdinalIgnoreCase)
                || ReadMarkedMediaVideoPackage() != launch.Package) return false;

            string pidFile = LocalAiPaths.MediaPidFile;
            bool SameRecord()
            {
                using var identity = File.Open(IdentityPathFor(pidFile), FileMode.Open, FileAccess.Read, FileShare.Read);
                using var pid = File.Open(pidFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                return OwnedComfyVideoPreflight.MatchesBoundedLaunchFiles(identity, pid, launch.Peer);
            }
            return SameRecord() && ConnectedPeerAttestation.TryCaptureIdentity(launch.Peer.ProcessId) is { } current
                && current.ProcessId == launch.Peer.ProcessId && current.StartTimeUtcTicks == launch.Peer.StartTimeUtcTicks
                && string.Equals(current.ImagePath, launch.Peer.ImagePath, StringComparison.OrdinalIgnoreCase)
                && SameRecord() && ReadMarkedMediaVideoPackage() == launch.Package;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException or System.Security.SecurityException
            or System.ComponentModel.Win32Exception) { return false; }
    }

    internal OwnedComfyVideoPreflight? TrySelectOwnedComfyVideoPreflight(StandardVideoPreflightLease? standardPreflight,
        Uri endpoint, Func<Uri> currentEndpoint, CancellationToken ct) =>
        OwnedComfyVideoPreflight.TrySelect(endpoint, currentEndpoint, () => Volatile.Read(ref _ownedComfyVideoLaunch),
            () => CanObserveStandardVideoLaunch(standardPreflight, ct), MatchesOwnedComfyVideoLaunch);

    /// <summary>
    /// Starts only ComfyUI, with no text swap, so the first image after text work does not pay ComfyUI's cold start. The caller's
    /// <paramref name="admit"/> returns a refusal reason (RAM/VRAM admission against the text model that stays resident) or null.
    /// Gaming Mode refuses. Honest results only: the returned message says warm, already warm, or why not.
    /// </summary>
    internal async Task<RuntimeResult> PrewarmMediaRuntimeAsync(Func<CancellationToken, Task<string?>> admit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(admit);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var state = new ComfyLaunchState();
        try
        {
            if (GamingActive) return new RuntimeResult(false, "A game is currently active; local AI start is blocked.");
            if (!await HasHeavyGpuAsync(ct).ConfigureAwait(false))
                return new RuntimeResult(false, "No sufficiently powerful GPU detected; this feature needs one.");
            if (await IsMediaHealthyAsync(ct).ConfigureAwait(false)) return new RuntimeResult(true, "Already warm.");
            string? refusal = await admit(ct).ConfigureAwait(false);
            if (refusal != null) return new RuntimeResult(false, refusal);
            if (GamingActive) return new RuntimeResult(false, "A game is currently active; local AI start is blocked.");

            RuntimeResult result = await EnsureComfyRunningAsync(state, ct, capturePrewarmIdentity: true).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.Success && state.ExactProcess is { } exact)
                _prewarmedMediaAdoption.RecordUnused(exact);
            return result.Success ? result with { PrewarmStartedProcess = state.ExactProcess } : result;
        }
        catch (OperationCanceledException)
        {
            // Cancellation during the probes or admission must not stop another
            // resident. Only this call's exact, recorded process may be cleaned up.
            if (state.ExactProcess is { } recorded) TryStopExactPrewarmedMedia(recorded);
            throw;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Stops a ComfyUI that was started only as a prewarm and was never needed. A ComfyUI that serves the media assistant profile is
    /// left alone (the shared media idle timer manages both residents). Returns whether something was stopped.
    /// </summary>
    internal async Task<bool> ReleaseUnusedPrewarmedMediaAsync(ManagedProcessRecord expected, CancellationToken ct)
    {
        // Passive cleanup must not queue behind a foreground runtime transition
        // while holding the maintenance lease.
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) return false;
        try
        {
            ct.ThrowIfCancellationRequested();
            return !GamingActive && !HasMediaAssistantProfile
                && _prewarmedMediaAdoption.AllowsUnusedExpiry(expected) && TryStopExactPrewarmedMedia(expected);
        }
        finally { _gate.Release(); }
    }

    private readonly PrewarmedMediaAdoption _prewarmedMediaAdoption = new();

    private void AdoptExplicitlyStartedPrewarm(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        int port = MediaPortForTests;
        try
        {
            _prewarmedMediaAdoption.TryAdopt(
                () => !ct.IsCancellationRequested && !GamingActive && port == MediaPortForTests,
                () =>
                {
                    using Process? process = GetManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw");
                    return process is null ? null : ReadExactPrewarmIdentity(process);
                },
                pid => ManagedListenerOwnership.IsStrictlyOwnedBy(port, pid));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Adopt only exact evidence. An inability to observe it does not change the existing start result.
        }
    }

    /// <summary>Called under the process gate; scoped only to unused-prewarm expiry, not generation idle release.</summary>
    internal sealed class PrewarmedMediaAdoption
    {
        private ManagedProcessRecord? _unused;

        internal void RecordUnused(ManagedProcessRecord exact) => _unused = exact;

        internal bool AllowsUnusedExpiry(ManagedProcessRecord expected) => _unused == expected;

        internal void TryAdopt(Func<bool> current, Func<ManagedProcessRecord?> capture, Func<int, bool> ownsListener)
        {
            if (_unused is not { } expected || !current() || capture() != expected
                || !ownsListener(expected.ProcessId) || capture() != expected || !current()) return;
            _unused = null;
        }
    }

    internal bool HasMediaAssistantProfile =>
        IsMediaAssistantProfile(ReadTrimmed(LocalAiPaths.ActiveProfileFile));

    // Called at the exact media writer drain under GPU admission. This is
    // a managed observation only; the delayed action still verifies native
    // ownership and quiescence through its existing scoped probes.
    internal Func<bool>? CapturePassiveAssistantDrain() =>
        MediaIdleReleaseService.CaptureManagedAssistantDrain(
            () => ReadTextLaunchBinding() is { IsOwnedMediaAssistantLaunch: true, Descriptor: not null } launch ? launch : null,
            () => TextLifecycleVersion, () => TextPort);

    internal MediaIdleReleaseService.AssistantRootIdentity? ObserveOwnedMediaAssistantRoot()
    {
        if (!OperatingSystem.IsWindows() || GamingActive || !HasMediaAssistantProfile) return null;
        int port = TextPort;
        long lifecycle = TextLifecycleVersion;
        TextLaunchBinding? launch = GetVerifiedCurrentTextLaunchBinding();
        return launch is { IsOwnedMediaAssistantLaunch: true } && ManagedListenerOwnership.IsStrictlyOwnedBy(port, launch.Identity.ProcessId)
            && !GamingActive && HasMediaAssistantProfile && TextPort == port && TextLifecycleVersion == lifecycle
            && ReferenceEquals(launch, GetVerifiedCurrentTextLaunchBinding())
            ? new(launch.Identity.ProcessId, launch.Identity.StartTimeUtcTicks) : null;
    }

    /// <summary>
    /// Called by the shared media idle timer under its exclusive GPU lease. Never unloads another
    /// profile or starts a replacement. A bounded slot probe protects out-of-band loopback work.
    /// Null means no eligible assistant stop was observed; false means release was not confirmed.
    /// </summary>
    internal async Task<bool?> TryReleaseIdleMediaAssistantAsync(CancellationToken ct, Func<bool>? explicitScope = null) =>
        (await AttemptIdleMediaAssistantReleaseAsync(ct, explicitScope).ConfigureAwait(false)).Confirmed;

    internal Task<MediaIdleReleaseService.AssistantReleaseAttempt> AttemptIdleMediaAssistantReleaseAsync(
        CancellationToken ct, Func<bool>? explicitScope)
    {
        // Pin only the launch already published before the first attempt, even
        // when the process gate is busy. A retry cannot pick a later resident.
        long lifecycle = TextLifecycleVersion;
        int port = TextPort;
        TextLaunchBinding? expected = ReadTextLaunchBinding();
        bool MatchesRecorded() => !GamingActive && HasMediaAssistantProfile && TextPort == port
            && TextLifecycleVersion == lifecycle && ReferenceEquals(expected, ReadTextLaunchBinding())
            && explicitScope?.Invoke() != false;
        bool pinned = expected is { IsOwnedMediaAssistantLaunch: true } && MatchesRecorded();
        return Attempt(ct, retry: false);

        async Task<MediaIdleReleaseService.AssistantReleaseAttempt> Attempt(CancellationToken caller, bool retry)
        {
            caller.ThrowIfCancellationRequested();
            if (retry && !MatchesRecorded()) return new(null);
            // Never queue behind a foreground transition while holding the GPU lease.
            if (!await _gate.WaitAsync(0, caller).ConfigureAwait(false))
                return MediaIdleReleaseService.AssistantReleaseAttempt.BusyBeforeProbe(
                    pinned && MatchesRecorded() ? token => Attempt(token, retry: true) : null);
            try
            {
                caller.ThrowIfCancellationRequested();
                if (GamingActive || !HasMediaAssistantProfile ||
                    !ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server")) return new(null);

                TextLaunchBinding? launch = GetVerifiedCurrentTextLaunchBinding();
                if (!pinned || launch is null || !ReferenceEquals(expected, launch) || !MatchesRecorded())
                    return new(false);
                bool IsCurrent() => MatchesRecorded() && ReferenceEquals(launch, GetVerifiedCurrentTextLaunchBinding())
                    && MatchesRecorded();
                bool StillOwned() => IsCurrent() && ManagedListenerOwnership.IsStrictlyOwnedBy(port, launch.Identity.ProcessId)
                    && IsCurrent();

                using var probeBudget = CancellationTokenSource.CreateLinkedTokenSource(caller);
                TimeSpan limit = TimeSpan.FromSeconds(5);
                probeBudget.CancelAfter(limit);
                var observed = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(
                    StillOwned, token => TextInferenceQuiescence.ObservePassiveAssistantAsync(launch, port, IsCurrent, token),
                    canCommit => TryStopObservedAssistant(launch, canCommit), caller, probeBudget.Token).ConfigureAwait(false);
                if (observed == PassiveMediaAssistantRelease.StopOutcome.DeferredBusy && MatchesRecorded())
                    return MediaIdleReleaseService.AssistantReleaseAttempt.BusySlotsBeforeStop(token => Attempt(token, retry: true));
                return observed == PassiveMediaAssistantRelease.StopOutcome.Exited
                    ? new(true, Exited: new(launch.Identity.ProcessId, launch.Identity.StartTimeUtcTicks))
                    : new(false);
            }
            finally { _gate.Release(); }
        }
    }

    private bool TryStopObservedAssistant(TextLaunchBinding launch, Func<bool> canCommit)
    {
        try
        {
            using Process process = Process.GetProcessById(launch.Identity.ProcessId);
            // Retain the exact selected process across the final identity check and
            // termination. Never use a fresh, possibly replacement PID-file target.
            var handle = process.SafeHandle;
            if (handle.IsClosed || handle.IsInvalid || process.HasExited ||
                ReadStartTimeUtc(process).Ticks != launch.Identity.StartTimeUtcTicks ||
                TryGetImagePath(process) is not { } image ||
                !ConnectedPeerAttestation.SameImage(launch.Identity.ImagePath, image))
                return false;
            // Do not commit using the earlier idle admission. The bound handle
            // and its checks may have taken long enough to retire this timer.
            if (!canCommit()) return false;
            Interlocked.Increment(ref _textLifecycleVersion);
            _lastTextLaunch = null;
            bool exited = PassiveMediaAssistantRelease.StopRetainedRoot(
                entireTree => TryTerminate(process, TimeSpan.FromSeconds(15), entireTree),
                () => process.HasExited);
            GC.KeepAlive(handle);
            if (!exited) return false;
            lock (TextLaunchProofGate)
                if (ReferenceEquals(launch, ReadTextLaunchBinding()))
                    ClearStoppedTextRuntime();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return false; }
    }

    internal async Task<bool> TryStopFailedScopedTextLaunchAsync(TextLaunchBinding expected)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)) return false;
        try
        {
            return ReferenceEquals(expected, ReadTextLaunchBinding())
                && TryStopObservedAssistant(expected, () => ReferenceEquals(expected, ReadTextLaunchBinding()));
        }
        finally { _gate.Release(); }
    }

    private static bool TryStopExactPrewarmedMedia(ManagedProcessRecord expected)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            string pidFile = LocalAiPaths.MediaPidFile;
            if (ReadManagedProcessRecord(pidFile) != expected
                || !int.TryParse(ReadTrimmed(pidFile), out int pid) || pid != expected.ProcessId)
                return false;
            using Process process = Process.GetProcessById(pid);
            // Bind the live Windows process object before checking identity and
            // keep its handle until the existing best-effort tree stop returns.
            // A PID/time sample alone does not retain the selected process.
            var handle = process.SafeHandle;
            if (handle.IsClosed || handle.IsInvalid || process.HasExited || ReadExactPrewarmIdentity(process) != expected)
                return false;
            bool terminated = TryTerminate(process, TimeSpan.FromSeconds(20));
            GC.KeepAlive(handle);
            // The common stop helper can report an already-exited race;
            // clear these records only after observing this retained root exited.
            if (!terminated || !process.HasExited) return false;
            if (ReadManagedProcessRecord(pidFile) == expected
                && int.TryParse(ReadTrimmed(pidFile), out int currentPid) && currentPid == expected.ProcessId)
                ForgetManagedProcess(pidFile);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return false; }
    }

    private static ManagedProcessRecord? ReadExactPrewarmIdentity(Process process)
    {
        try
        {
            string pidFile = LocalAiPaths.MediaPidFile;
            ManagedProcessRecord? record = ReadManagedProcessRecord(pidFile);
            if (record is not { ProcessId: > 0, StartTimeUtcTicks: > 0, ImagePath.Length: > 0 }
                || record.ProcessId != process.Id || !int.TryParse(ReadTrimmed(pidFile), out int pid)
                || pid != record.ProcessId || process.ProcessName is not ("python" or "pythonw")
                || ClassifyManagedIdentity(pidFile, process) != ManagedIdentity.Verified
                || ReadManagedProcessRecord(pidFile) != record)
                return null;
            return record;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return null; }
    }

    /// <summary>Stops ComfyUI and, if it was really running, waits (bounded) for the driver to hand its VRAM back before a text model sizes
    /// its GPU offload against the card. Returns false only when ComfyUI would not stop.</summary>
    private async Task<bool> StopMediaAwaitingVramReleaseAsync(CancellationToken ct)
    {
        bool wasRunning = ManagedRuntimeMayBeRunning(LocalAiPaths.MediaPidFile, "python", "pythonw");
        if (!StopMedia()) return false;
        if (!wasRunning) return true;
        GpuMemoryReleaseWaiter.Result released = await GpuMemoryReleaseWaiter.WaitForSettledAsync(ct).ConfigureAwait(false);
        MediaSwapTimings.Record("comfyui-vram-release-wait", released.Waited,
            released.Measured
                ? (released.Settled ? "settled" : "limit reached") + ", used " + released.FirstUsedMib + " -> " + released.LastUsedMib + " MiB"
                : "VRAM not measurable");
        return true;
    }

    public async Task<RuntimeResult> RestoreTextProfileAsync(CancellationToken ct)
    {
        if (!await HasHeavyGpuAsync(ct).ConfigureAwait(false)) return new RuntimeResult(true, "No capable GPU; nothing to restore.");
        // A text model that is already serving (for example a coding role model loaded after the media burst) must not be replaced
        // by the default profile: that killed a 30B coding model in the middle of its first request (HTTP 502 for the agent).
        if (await IsTextHealthyAsync(ct).ConfigureAwait(false)) return new RuntimeResult(true, "A text model is already running; nothing to restore.");
        var restoreWatch = Stopwatch.StartNew();
        RuntimeResult restored = await StartTextAsync(ct).ConfigureAwait(false);
        MediaSwapTimings.Record("text-restore", restoreWatch.Elapsed, restored.Success ? "ready" : "failed");
        if (restored.Success && !GamingActive) await WarmRestoredTextAsync(ct).ConfigureAwait(false);
        return restored;
    }

    /// <summary>Raised after a media burst ended and the flagship text model is back, with the GPU lease already released.
    /// MediaPrewarmService listens and may start an idle ComfyUI for the next image.</summary>
    internal event Action? TextRestoredAfterMedia;

    internal void RaiseTextRestoredAfterMedia()
    {
        try { TextRestoredAfterMedia?.Invoke(); }
        catch (Exception ex) { Trace.TraceWarning("Post-restore media prewarm request failed: " + ex.Message); }
    }

    /// <summary>Test seam: replaces the network step of the post-restore warm-up. Production code never sets it.</summary>
    internal Func<CancellationToken, Task>? TextWarmupForTests { get; set; }

    /// <summary>
    /// One short real completion right after a restore, so the first user message does not also pay the one-time cost of the first
    /// real request (kernel/graph set-up, chat template, sampler init) on a freshly loaded model. Bounded and best-effort: it cannot
    /// fail the restore, it is skipped in Gaming Mode, and cancellation still propagates to the caller.
    /// </summary>
    private async Task WarmRestoredTextAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        string outcome = "warmed";
        try
        {
            if (TextWarmupForTests is { } warmup) await warmup(limit.Token).ConfigureAwait(false);
            else
            {
                string payload = JsonSerializer.Serialize(new
                {
                    model = "local-coder",
                    messages = new[] { new { role = "user", content = "Hi" } },
                    max_tokens = 8,
                    stream = false,
                    cache_prompt = true
                });
                using var request = new HttpRequestMessage(HttpMethod.Post, TextEndpoint + "/v1/chat/completions")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using HttpResponseMessage response = await OutputSanityHttp.SendAsync(request, limit.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) outcome = "HTTP " + (int)response.StatusCode;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { outcome = "timed out"; }
        catch (Exception ex) { outcome = "failed: " + ex.GetType().Name; }
        MediaSwapTimings.Record("text-restore-warmup", watch.Elapsed, outcome);
    }

    public async Task WaitForIdleAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        _gate.Release();
    }

    public Task<RuntimeResult> StartArbitraryTextModelAsync(string modelPath, string label, CancellationToken ct) =>
        StartArbitraryTextModelAsync(modelPath, label, "Compare: ", ct);

    public Task<RuntimeResult> StartArbitraryTextModelAsync(string modelPath, string label, string profilePrefix, CancellationToken ct) =>
        StartArbitraryTextModelAsync(modelPath, label, profilePrefix, adapterPaths: null, ct);

    /// <summary>Explicit user Force only: never reuse a resident path or a hot-pool alias.</summary>
    internal Task<RuntimeResult> StartFreshExactTextModelAsync(string modelPath, string label, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? candidateAdmission = null) =>
        ExactTextModelProof.IsEligibleAbsolutePath(modelPath)
            ? StartArbitraryTextModelCoreAsync(modelPath, label, "Role: ", adapterPaths: null, freshExact: true, ct, candidateAdmission)
            : Task.FromResult(new RuntimeResult(false,
                "Exact Candidate routing requires one standalone GGUF, not a split part, projector or auxiliary model."));

    public Task<RuntimeResult> StartArbitraryTextModelAsync(
        string modelPath, string label, string profilePrefix, IReadOnlyList<string>? adapterPaths, CancellationToken ct) =>
        StartArbitraryTextModelCoreAsync(modelPath, label, profilePrefix, adapterPaths, freshExact: false, ct);

    private async Task<RuntimeResult> StartArbitraryTextModelCoreAsync(
        string modelPath, string label, string profilePrefix, IReadOnlyList<string>? adapterPaths,
        bool freshExact, CancellationToken ct, Func<CancellationToken, Task<bool>>? candidateAdmission = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (candidateAdmission is not null && !await candidateAdmission(ct).ConfigureAwait(false))
                return new RuntimeResult(false, ExactCandidateFileCustody.Changed);
            if (GamingActive) return new RuntimeResult(false, "A game is currently active; local AI start is blocked.");
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
                return new RuntimeResult(false, "File not found: " + modelPath);

            // Corporate routes from SmartRouter and role/Force selections must reach the
            // same bundled CPU engine as ordinary Corporate Chat. The generic arbitrary
            // launch below selects a GPU runtime and 32K launch profile; that violates the
            // offline CPU-only package contract even when AUTO picked a fitting GGUF.
            if (CorporateMode.IsActive)
            {
                if (candidateAdmission is not null)
                    return new RuntimeResult(false, ExactCandidateFileCustody.Changed);
                if (adapterPaths?.Any(path => !string.IsNullOrWhiteSpace(path)) == true)
                    return new RuntimeResult(false,
                        "Corporate CPU mode does not support LoRA adapter launches. No model was substituted.");
                if (freshExact && !StopText())
                    return new RuntimeResult(false,
                        "The previous Corporate CPU runtime could not be stopped for the exact fresh load.");
                return await StartCorporateCpuTextAsync(ct, modelPath).ConfigureAwait(false);
            }

            if (!await StopMediaAwaitingVramReleaseAsync(ct).ConfigureAwait(false)) return new RuntimeResult(false, "The media runtime did not stop, so the requested model was not started.");

            bool hasGpu = await HasHeavyGpuAsync(ct).ConfigureAwait(false);
            string runtime = LocalAiPaths.ResolveGpuTextRuntimePath(hasGpu);
            string profile = profilePrefix + label;
            string workload = RuntimeLaunchOptimizer.InferWorkload(label, profilePrefix);

            bool hasAdapters = adapterPaths?.Any(path => !string.IsNullOrWhiteSpace(path)) == true;
            if (CanReuseHotPoolForRequest(freshExact, hasGpu, hasAdapters)
                && HotModelPoolCatalog.TryGetActiveAlias(modelPath, out string existingAlias)
                && await IsTextHealthyAsync(ct).ConfigureAwait(false))
            {
                // A pool reuse serves a different file than the one recorded at pool launch, so the
                // active-model record has to move with it or prompt-cache scoping and reuse-vs-swap
                // decisions would keep comparing against the previously routed model.
                RecordActiveTextRuntime(new[] { "--model", modelPath });
                return new RuntimeResult(true, "Hot model pool reused without process swap (" + existingAlias + ").");
            }

            // A role/label-driven request (e.g. a skill's model-role assignment) for the exact model
            // already resident via the plain single-model path (StartTextAsync) previously restarted
            // anyway: this method's own label ("Role: <name>") never matches StartTextAsync's
            // "<Model> Standard/Uncensored GPU" label, so the two calls fought over active-profile.txt
            // on every poll even though both wanted the same file. See the matching guard and comment
            // in StartTextAsync for the live-reproduced evidence.
            if (CanReuseActiveTextModelForRequest(freshExact, hasAdapters,
                    PathsEqual(GetActiveTextModelPath(), modelPath))
                && await IsTextHealthyAsync(ct).ConfigureAwait(false)
                && !(workload is "coding" or "long-context"
                    && WindowTooSmallForWorkload(workload, await ReadResidentPerSlotContextAsync(ct).ConfigureAwait(false))))
                return new RuntimeResult(true, "Already running the requested model (" + label + ").");

            if (freshExact)
            {
                if (candidateAdmission is not null && !await candidateAdmission(ct).ConfigureAwait(false))
                    return new RuntimeResult(false, ExactCandidateFileCustody.Changed);
                if (!StopText() || await IsTextHealthyAsync(ct).ConfigureAwait(false))
                    return new RuntimeResult(false, "The resident text runtime could not be stopped for an exact fresh load.");
            }
            else if (ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server") && !StopText())
                return new RuntimeResult(false, "The resident text runtime did not stop, so the requested model was not started.");
            // Chosen after the stop above, and before the hot-pool router below, which reads the same port for its arguments.
            string? portRefusal = ChooseTextPortForLaunch();
            if (portRefusal != null) return new RuntimeResult(false, portRefusal);
            string exe = Path.Combine(runtime, LocalAiPaths.LlamaServerExecutable);
            if (!File.Exists(exe)) return new RuntimeResult(false, "File not found: " + exe);

            if (CanReuseHotPoolForRequest(freshExact, hasGpu, hasAdapters))
            {
                // SEC-F01: the router is launched through LaunchAndWaitAsync like every text runtime, so it gets the per-launch
                // LLAMA_API_KEY in its environment; real llama-server b12283 passes it on to the per-model children.
                RuntimeResult? hot = await TryStartHotModelPoolAsync(exe, runtime, modelPath, workload, ct).ConfigureAwait(false);
                if (hot != null) return hot;
                // A router capability/proxy/load failure is intentionally non-fatal: the exact
                // same requested model continues through the proven single-model loader below.
            }

            ArbitraryTextLaunchPlan plan;
            try
            {
                plan = await PlanArbitraryTextLaunchAsync(modelPath, label, profilePrefix, adapterPaths, hasGpu,
                    materializeUiConfig: true, inventoryProbe: InventoryProbe, ct: ct).ConfigureAwait(false);
            }
            catch (UnsafeLaunchProfileException ex) { return new RuntimeResult(false, "Saved performance profile is not safe to apply: " + ex.Message); }
            try
            {
                RuntimeResult launched = await LaunchAndWaitAsync(exe, plan.Arguments, runtime, profile, LocalAiPaths.TextPidFile,
                    plan.Profile, () => IsTextHealthyAsync(ct), () => StopText(), TimeSpan.FromMinutes(5), ct,
                    BuildSanityProbe(runtime, modelPath, backgroundOnEnsure: false).Probe,
                    exactCandidateAdmission: candidateAdmission).ConfigureAwait(false);
                if (launched.Success)
                {
                    _lastTextLaunch = new TextLaunchSnapshot(modelPath, exe, runtime, plan.Arguments, profile, plan.Profile);
                }
                return launched;
            }
            catch when (freshExact)
            {
                // The original failure is what the caller must see. A runtime that survives this cleanup keeps its PID
                // record, so the next start refuses to launch beside it (ManagedRuntimeMayBeRunning).
                if (!StopText()) Trace.TraceWarning("A fresh exact text load failed, and its text runtime did not stop.");
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>Only an unsafe saved profile maps to the "not safe to apply" result; any other
    /// planner failure keeps propagating exactly as before the planner was extracted.</summary>
    private sealed class UnsafeLaunchProfileException(string message, Exception inner)
        : Exception(message, inner);

    internal sealed record ArbitraryTextLaunchPlan(LlamaPerformanceProfileDto Profile, List<string> Arguments,
        IReadOnlyDictionary<string, string> EnvironmentOverrides, TextLaunchDescriptorResult Descriptor);

    /// <summary>A planned fresh-exact launch: executable, exact argv, explicit environment overrides and
    /// the descriptor (or refusal) derived from them. Planning starts nothing.</summary>
    internal sealed record FreshExactTextLaunchPlan(string? Executable, IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string> EnvironmentOverrides, TextLaunchDescriptorResult Descriptor);

    /// <summary>
    /// The one production planner for single-model arbitrary/exact text launches. The launch path
    /// and the planning-only API both call it, so the descriptor an evaluator or admission check
    /// compares against is generated by the same code that builds the real command line.
    /// </summary>
    private static async Task<ArbitraryTextLaunchPlan> PlanArbitraryTextLaunchAsync(string modelPath, string label,
        string profilePrefix, IReadOnlyList<string>? adapterPaths, bool hasGpu, bool materializeUiConfig,
        Func<GpuInventoryStatus> inventoryProbe, CancellationToken ct)
    {
        string runtime = LocalAiPaths.ResolveGpuTextRuntimePath(hasGpu);
        string workload = RuntimeLaunchOptimizer.InferWorkload(label, profilePrefix);
        // With no usable hardware adapter at all, launch CPU arguments directly instead of first
        // failing a Vulkan device launch; any real adapter keeps the unchanged GPU/Vulkan path.
        // The probe is injectable so a test fixes the adapter inventory; production reads DXGI through InventoryProbe.
        GpuInventoryStatus inventory = inventoryProbe();
        bool cpuOnly = RuntimeLaunchOptimizer.ResolveCpuOnly(hasGpu, () => inventory);
        (int arbitraryBatch, int arbitraryUbatch) = DefaultBatchSizes(hasGpu, hasGpu ? 512 : 256, hasGpu ? 128 : 64);
        RuntimeLaunchOptimization optimization = await RuntimeLaunchOptimizer.ResolveAsync(
            modelPath, workload, hasGpu, arbitraryBatch, arbitraryUbatch, "q8_0", ct, inventory).ConfigureAwait(false);
        List<string> performanceArgs;
        try { performanceArgs = RuntimeLaunchOptimizer.BuildLaunchArguments(optimization.Profile, hasGpu, cpuOnly); }
        catch (InvalidDataException ex) { throw new UnsafeLaunchProfileException(ex.Message, ex); }
        List<string> args = BuildArbitraryTextArguments(modelPath, hasGpu, performanceArgs, adapterPaths,
            materializeUiConfig);
        IReadOnlyDictionary<string, string> overrides = RuntimeLaunchOptimizer.LaunchEnvironment(optimization.Profile);
        TextLaunchDescriptorResult descriptor = TextLaunchDescriptor.Create(
            TextLaunchDescriptor.BackendForRuntimeDirectory(runtime), args,
            TextLaunchDescriptor.EffectiveEnvironment(overrides));
        return new ArbitraryTextLaunchPlan(optimization.Profile, args, overrides, descriptor);
    }

    /// <summary>
    /// Default batch/ubatch for a launch before any per-PC calibration. The small iGPU values (512/128, 256/64)
    /// stay for Vulkan/CPU; a dedicated NVIDIA CUDA launch uses 2048/1024, measured faster on an RTX 5080
    /// (prefill 4B: 4564 -> 9199 tok/s, 27B: 1679 -> 2128 tok/s vs ubatch 128). LaunchPlanner still shrinks it
    /// when less than 1 GiB of accelerator memory remains, and "Optimize for this PC" can override it.
    /// </summary>
    internal static (int Batch, int Ubatch) DefaultBatchSizes(bool heavyCuda, int fallbackBatch, int fallbackUbatch) =>
        heavyCuda ? (2048, 1024) : (fallbackBatch, fallbackUbatch);

    internal static List<string> BuildArbitraryTextArguments(string modelPath, bool hasGpu,
        IReadOnlyList<string> performanceArgs, IReadOnlyList<string>? adapterPaths, bool materializeUiConfig = true)
    {
        var args = new List<string>
        {
            "--model", modelPath, "--alias", "local-compare", "--host", "127.0.0.1", "--port", TextPort.ToString(),
            "--jinja", "--reasoning", "auto",
            "--sleep-idle-seconds", hasGpu ? "600" : "-1",
            "--reasoning-effort", "low", "--reasoning-budget", "512",
            "--temp", "0.8", "--top-p", "0.95", "--top-k", "40", "--min-p", "0.02"
        };
        // Planning must not write files; the UI config path is ephemeral and excluded from identity.
        args.AddRange(materializeUiConfig ? WebUiArguments() : new[] { "--ui" });
        args.AddRange(performanceArgs);
        args.AddRange(BuildLoraArguments(adapterPaths));
        KeepLastValueFor(args, "--reasoning-effort");
        KeepLastValueFor(args, "--reasoning-budget");
        LlamaLoadLogParser.EnsureLoadLogVerbosity(args);
        return args;
    }

    /// <summary>
    /// Planning only: the descriptor of the fresh exact launch this manager would perform right now
    /// for <paramref name="modelPath"/> under <paramref name="label"/> (the same label the exact
    /// Candidate load passes). Launches nothing and changes no runtime state. Any reason the launch
    /// cannot be described exactly is returned as a refusal, never as an approximate descriptor.
    /// </summary>
    internal async Task<TextLaunchDescriptorResult> PlanFreshExactTextLaunchAsync(string modelPath, string label,
        CancellationToken ct) =>
        (await PlanFreshExactTextLaunchDetailsAsync(modelPath, label, ct).ConfigureAwait(false)).Descriptor;

    /// <summary>Planning only, with the executable, argv and overrides an evaluator must reproduce exactly.</summary>
    internal async Task<FreshExactTextLaunchPlan> PlanFreshExactTextLaunchDetailsAsync(string modelPath, string label,
        CancellationToken ct)
    {
        static FreshExactTextLaunchPlan Refuse(string reason) => new(null, Array.Empty<string>(),
            new Dictionary<string, string>(), new TextLaunchDescriptorResult(null, reason));
        if (!ExactTextModelProof.IsEligibleAbsolutePath(modelPath)) return Refuse("model_not_single_gguf");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath)) return Refuse("model_unavailable");
        bool hasGpu = await HasHeavyGpuAsync(ct).ConfigureAwait(false);
        string runtime = LocalAiPaths.ResolveGpuTextRuntimePath(hasGpu);
        string executable = Path.Combine(runtime, LocalAiPaths.LlamaServerExecutable);
        if (!File.Exists(executable)) return Refuse("runtime_unavailable");
        try
        {
            ArbitraryTextLaunchPlan plan = await PlanArbitraryTextLaunchAsync(modelPath, label, "Role: ",
                adapterPaths: null, hasGpu, materializeUiConfig: false, inventoryProbe: InventoryProbe, ct: ct).ConfigureAwait(false);
            return new FreshExactTextLaunchPlan(executable, plan.Arguments, plan.EnvironmentOverrides, plan.Descriptor);
        }
        catch (UnsafeLaunchProfileException) { return Refuse("launch_profile_unsafe"); }
    }

    internal static bool CanReuseHotPoolForRequest(bool freshExact, bool hasGpu, bool hasAdapters) =>
        !freshExact && hasGpu && !hasAdapters;

    /// <summary>Smallest per-request window a coding or long-context turn needs. A coding agent's own system prompt and tool
    /// list are about 13k tokens (measured with opencode on the local server: 13,098 tokens against an 8,192 window).</summary>
    internal const int MinimumAgentPerSlotContext = 16384;

    internal static bool WindowTooSmallForWorkload(string workload, int perSlotContext) =>
        workload is "coding" or "long-context" && perSlotContext > 0 && perSlotContext < MinimumAgentPerSlotContext;

    /// <summary>The window one request can use on the resident server (llama-server reports it per slot), or 0 when unknown.</summary>
    private async Task<int> ReadResidentPerSlotContextAsync(CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage response = await TextHttp.GetAsync(TextEndpoint + "/props", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("default_generation_settings", out JsonElement settings)
                && settings.TryGetProperty("n_ctx", out JsonElement n) && n.TryGetInt32(out int value) ? value : 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { return 0; }
    }

    internal static bool CanReuseActiveTextModelForRequest(bool freshExact, bool hasAdapters, bool exactPathMatches) =>
        !freshExact && !hasAdapters && exactPathMatches;

    /// <summary>llama-server's built-in web UI arguments.
    ///
    /// <c>--ui-config-file</c> is only supplied once the file is actually there, because llama.cpp
    /// treats an unopenable path as a usage error and exits instead of starting: passing it
    /// unconditionally turned a missing cosmetic config into "no model will load on this machine",
    /// which is exactly what happened when a LocalAI root was tidied up and its config folder went
    /// with it. ConfigAssets restores the file from the copy embedded in this binary, so the normal
    /// path is that it exists; when it genuinely cannot be written we still start, just without the
    /// UI defaults.
    ///
    /// SEC-F01: the runtime now requires a per-launch key (<c>LLAMA_API_KEY</c>) on every API route, and only Core knows
    /// it. llama-server still serves the static page, but a browser opened on this port cannot call the API behind it.
    /// PaRuX never links to that page; the product surfaces are PaRuX Chat and the Local AI Gateway. This is a documented
    /// consequence of the boundary, not something to relax by publishing the key.</summary>
    private static IEnumerable<string> WebUiArguments()
    {
        string? uiConfig = ConfigAssets.EnsureUiConfig();
        return uiConfig == null
            ? new[] { "--ui" }
            : new[] { "--ui", "--ui-config-file", uiConfig };
    }

    internal static void KeepLastValueFor(List<string> args, string option)
    {
        int last = args.FindLastIndex(value => string.Equals(value, option, StringComparison.Ordinal));
        if (last < 0) return;

        for (int index = last - 1; index >= 0; index--)
        {
            if (!string.Equals(args[index], option, StringComparison.Ordinal)) continue;
            args.RemoveAt(index);
            if (index < args.Count) args.RemoveAt(index);
            last -= 2;
        }
    }

    private async Task<RuntimeResult?> TryStartHotModelPoolAsync(
        string exe, string runtime, string targetModelPath, string workload, CancellationToken ct)
    {
        if (!await SupportsRouterAsync(exe, runtime, ct).ConfigureAwait(false)) return null;

        int vramMib = await GetVramMibAsync(ct).ConfigureAwait(false);
        HotModelPoolCatalog.Plan plan;
        try { plan = HotModelPoolCatalog.Build(targetModelPath, (long)vramMib * 1024L * 1024L); }
        catch { return null; }
        if (!plan.IsUsefulPool) return null;

        var runtimeArguments = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (HotModelPoolCatalog.Entry entry in plan.Entries)
        {
            RuntimeLaunchOptimization optimization = await RuntimeLaunchOptimizer.ResolveAsync(
                entry.ModelPath, workload, hasCuda: true, 512, 128, "q8_0", ct,
                planLaunch: false /* pool children share one GPU; a per-model plan would assume it owns all of it */).ConfigureAwait(false);
            // Per-process P2P environment cannot vary across router children. A profile whose win
            // depends on that environment stays on the single-model path rather than being changed.
            if (optimization.Profile.EnableCudaP2P) return null;
            List<string> args;
            try { args = RuntimeLaunchOptimizer.BuildRuntimeArguments(optimization.Profile, hasCuda: true); }
            catch (InvalidDataException) { return null; }
            runtimeArguments[entry.ModelPath] = args;
        }

        try { HotModelPoolCatalog.WritePreset(plan, runtimeArguments); }
        catch { return null; }

        var routerArgs = new List<string>
        {
            "--models-preset", HotModelPoolCatalog.PresetPath,
            "--models-max", plan.MaxResidentModels.ToString(),
            "--models-autoload",
            "--host", "127.0.0.1", "--port", TextPort.ToString(),
            "--jinja", "--reasoning", "auto", "--sleep-idle-seconds", WarmTextKeepAliveSeconds.ToString(),
            "--temp", "0.8", "--top-p", "0.95", "--top-k", "40", "--min-p", "0.02"
        };
        routerArgs.AddRange(WebUiArguments());
        string label = "PaRuX Hot Model Pool (" + plan.Entries.Count + ")";
        RuntimeResult launch = await LaunchAndWaitAsync(
            exe, routerArgs, runtime, label, LocalAiPaths.TextPidFile, null,
            () => IsTextHealthyAsync(ct), () => StopText(), TimeSpan.FromMinutes(5), ct,
            ProbeTextOutputSanityAsync, launchedPoolEntries: plan.Entries).ConfigureAwait(false);
        if (!launch.Success)
        {
            HotModelPoolCatalog.ClearActive();
            return null;
        }

        string alias = HotModelPoolCatalog.AliasForPath(targetModelPath);
        if (!await ValidateHotModelRouteAsync(alias, ct).ConfigureAwait(false))
        {
            // Null reports the failure. A router that survives the stop keeps its PID record, so the next start refuses beside it.
            if (!StopText()) Trace.TraceWarning("The hot model pool failed validation, and its router did not stop.");
            return null;
        }

        string runtimeTag = LocalAiPaths.EffectiveCudaBuildTag();
        HotModelPoolCatalog.MarkActive(plan, runtimeTag);
        // The router is launched with --models-preset and no --model, so LaunchAndWaitAsync could
        // not infer what it is serving. It is now proven (self-test above) to be routing to this
        // exact file, text-only, so record that rather than leaving "nothing loaded" behind.
        RecordActiveTextRuntime(new[] { "--model", targetModelPath });
        return new RuntimeResult(true,
            "Started VRAM-aware hot model pool with " + plan.Entries.Count + " resident model(s); router self-test passed for " + alias + ".");
    }

    private async Task<bool> SupportsRouterAsync(string exe, string workingDirectory, CancellationToken ct)
    {
        if (HotModelRouterSupportProbeForTests is { } supportProbe)
            return await supportProbe(exe, workingDirectory, ct).ConfigureAwait(false);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("--help");
            ApplyAppLocalNativeRuntime(psi);
            using var process = new Process { StartInfo = psi };
            process.Start();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            string help = (await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false));
            return help.Contains("--models-preset", StringComparison.Ordinal)
                && help.Contains("--models-max", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private async Task<bool> ValidateHotModelRouteAsync(string alias, CancellationToken ct)
    {
        if (HotModelRouteValidationProbeForTests is { } validationProbe)
            return await validationProbe(alias, ct).ConfigureAwait(false);

        try
        {
            using var client = new HttpClient(ManagedRuntimePeers.CreateHandler()) { Timeout = TimeSpan.FromMinutes(3) };
            string payload = JsonSerializer.Serialize(new
            {
                model = alias,
                messages = new[] { new { role = "user", content = "Reply with OK." } },
                max_tokens = 1,
                stream = false,
                cache_prompt = false
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, TextEndpoint + "/v1/chat/completions")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("choices", out JsonElement choices)
                && choices.ValueKind == JsonValueKind.Array;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    /// <summary>
    /// Portable editions carry the Microsoft Visual C++ runtime beside PaRuX.Server.exe so that
    /// no redistributable has to be installed on the target PC. Native engines started from
    /// another folder (llama.cpp CPU/Vulkan builds) resolve it through PATH; a machine that
    /// already has the runtime in System32 keeps using that copy, which is searched first.
    /// </summary>
    internal static void ApplyAppLocalNativeRuntime(ProcessStartInfo psi) =>
        ApplyAppLocalNativeRuntime(psi, AppContext.BaseDirectory);

    internal static void ApplyAppLocalNativeRuntime(ProcessStartInfo psi, string coreDirectory)
    {
        if (!OperatingSystem.IsWindows()) return;
        string directory = coreDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!File.Exists(Path.Combine(directory, "vcruntime140.dll"))) return;
        psi.Environment.TryGetValue("PATH", out string? current);
        if (string.IsNullOrEmpty(current)) { psi.Environment["PATH"] = directory; return; }
        foreach (string part in current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            if (string.Equals(part.TrimEnd('\\', '/'), directory, StringComparison.OrdinalIgnoreCase)) return;
        psi.Environment["PATH"] = directory + Path.PathSeparator + current;
    }

    internal static List<string> BuildLoraArguments(IReadOnlyList<string>? adapterPaths)
    {
        var args = new List<string>();
        if (adapterPaths == null) return args;
        foreach (string path in adapterPaths)
        {
            args.Add("--lora");
            args.Add(path);
        }
        return args;
    }

    internal async Task<RuntimeResult> LaunchAndWaitAsync(
        string exe, List<string> args, string workingDirectory, string? profileToRecord,
        string pidFile, LlamaPerformanceProfileDto? launchProfile, Func<Task<bool>> isHealthy,
        Action stopOnFailure, TimeSpan timeout, CancellationToken ct,
        Func<CancellationToken, Task<RuntimeOutputSanity.Verdict>>? outputSanity = null,
        Action<ManagedProcessRecord>? onMediaProcessRecorded = null,
        IReadOnlyList<HotModelPoolCatalog.Entry>? launchedPoolEntries = null,
        Func<CancellationToken, Task<bool>>? exactCandidateAdmission = null, bool mediaAssistantLaunch = false)
    {
        RuntimeResult result = await LaunchAndWaitCoreAsync(exe, args, workingDirectory, profileToRecord, pidFile,
            launchProfile, isHealthy, stopOnFailure, timeout, ct, outputSanity, onMediaProcessRecorded, launchedPoolEntries, exactCandidateAdmission, mediaAssistantLaunch).ConfigureAwait(false);
        // Tell the managed-runtime updater how a real text launch went (probation of a freshly adopted build).
        // Cancellation and a game start are not build faults.
        if (pidFile == LocalAiPaths.TextPidFile && LaunchInterceptForTests is null && !ct.IsCancellationRequested
            && result.Message != ExactCandidateFileCustody.Changed
            && (result.Success || !result.Message.Contains("A game", StringComparison.Ordinal)))
            ManagedRuntimeLaunchObserver.Report(workingDirectory, result.Success, result.Success ? null : result.Message);
        return result;
    }

    private async Task<RuntimeResult> LaunchAndWaitCoreAsync(
        string exe, List<string> args, string workingDirectory, string? profileToRecord,
        string pidFile, LlamaPerformanceProfileDto? launchProfile, Func<Task<bool>> isHealthy,
        Action stopOnFailure, TimeSpan timeout, CancellationToken ct,
        Func<CancellationToken, Task<RuntimeOutputSanity.Verdict>>? outputSanity,
        Action<ManagedProcessRecord>? onMediaProcessRecorded,
        IReadOnlyList<HotModelPoolCatalog.Entry>? launchedPoolEntries,
        Func<CancellationToken, Task<bool>>? exactCandidateAdmission, bool mediaAssistantLaunch)
    {
        if (LaunchInterceptForTests is { } intercept)
        {
            if (exactCandidateAdmission is not null && !await exactCandidateAdmission(ct).ConfigureAwait(false))
                return new RuntimeResult(false, ExactCandidateFileCustody.Changed);
            return intercept(exe, args);
        }
        Directory.CreateDirectory(LocalAiPaths.LogsPath);
        string baseName = Path.GetFileNameWithoutExtension(exe) == "python" ? "comfyui" : "llama-server";
        string outLog = Path.Combine(LocalAiPaths.LogsPath, baseName + ".stdout.log");
        string errLog = Path.Combine(LocalAiPaths.LogsPath, baseName + ".stderr.log");
        TryDelete(outLog); TryDelete(errLog);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        ApplyAppLocalNativeRuntime(psi);
        if (launchProfile != null) RuntimeLaunchOptimizer.ApplyEnvironment(psi, launchProfile);
        if (baseName == "comfyui") ComfyLaunchEnvironment.Apply(psi);
        // The actual-launch fence: derived from the very argv/environment given to this process
        // (after every override), not from what a caller intended to launch.
        TextLaunchDescriptor? launchDescriptor = null;
        VisionTextLaunchProof? visionLaunch = null;
        string? descriptorRefusal = null;
        if (pidFile == LocalAiPaths.TextPidFile)
        {
            string? backend = TextLaunchDescriptor.BackendForRuntimeDirectory(workingDirectory);
            string[] actualArguments = psi.ArgumentList.ToArray();
            IReadOnlyDictionary<string, string> actualEnvironment = TextLaunchDescriptor.RelevantEnvironment(psi.Environment);
            TextLaunchDescriptorResult described = TextLaunchDescriptor.Create(backend, actualArguments, actualEnvironment);
            if (actualArguments.Contains("--mmproj", StringComparer.Ordinal))
                visionLaunch = VisionTextLaunchProof.Capture(backend, actualArguments, actualEnvironment);
            launchDescriptor = described.Descriptor;
            // Publish the reason (never values) with the tracked process, not ahead of Process.Start.
            descriptorRefusal = described.Reason;
            if (descriptorRefusal is not null)
                Trace.TraceWarning("Text launch has no exact launch descriptor: " + descriptorRefusal);
        }

        // Reobserve the exact reviewed file and admission after preparing the real argv,
        // before any new credential/child is created. This does not inspect the child's handles.
        if (exactCandidateAdmission is not null && !await exactCandidateAdmission(ct).ConfigureAwait(false))
            return new RuntimeResult(false, ExactCandidateFileCustody.Changed);

        // SEC-F01: a fresh per-launch key, in the child's environment only. Added after the descriptor was derived;
        // the descriptor drops credential variables by design, so identity is the same with any key.
        int contextProbePort = 0;
        object? contextProbeWitness = null;
        if (pidFile == LocalAiPaths.TextPidFile)
        {
            contextProbePort = LaunchPort(args);
            contextProbeWitness = ManagedRuntimeCredentials.BeginTextLaunch(psi, contextProbePort);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = false };
        Task? stderrDrain = null;
        try
        {
            process.Start();
            ChildProcessJob.Assign(process); // result is logged inside; ownership does not depend on it
            _ = DrainToFileAsync(process.StandardOutput, outLog);
            // Keep the task so the final diagnostics include the last stderr lines after an early exit.
            stderrDrain = DrainToFileAsync(process.StandardError, errLog);
        }
        catch (Exception ex)
        {
            if (pidFile == LocalAiPaths.TextPidFile) ClearTextLaunchIdentity();
            return new RuntimeResult(false, "Failed to start " + Path.GetFileName(exe) + ": " + ex.Message);
        }

        if (!RecordManagedProcess(pidFile, process, out string? recordFailure))
        {
            if (pidFile == LocalAiPaths.TextPidFile) ClearTextLaunchIdentity();
            if (recordFailure is not null)
                return new RuntimeResult(false, Path.GetFileName(exe) + " started, but PaRuX could not write its process record (" + recordFailure + ")"
                    + (process.HasExited
                        ? ", so it was stopped rather than left running untracked."
                        : ", and it did not stop. Close it from Task Manager (PID " + process.Id + ") and check that the PaRuX data folder is writable."));
            return new RuntimeResult(false, Path.GetFileName(exe) + (process.HasExited
                ? " started, but Windows did not report its start time, so it was stopped rather than tracked unverified."
                : " started, but Windows did not report its start time, and it did not stop. It stays recorded so no runtime starts beside it."));
        }
        if (onMediaProcessRecorded is not null && pidFile == LocalAiPaths.MediaPidFile
            && ReadExactPrewarmIdentity(process) is { } mediaRecord)
            onMediaProcessRecorded(mediaRecord);
        // Bound to the verified PID record above, so the launch fence never describes a process PaRuX did not track.
        TextLaunchBinding? ownedTextLaunch = pidFile == LocalAiPaths.TextPidFile
            ? RecordTextLaunchIdentity(process.Id, launchDescriptor, launchedPoolEntries, descriptorRefusal,
                contextProbePort, contextProbeWitness, visionLaunch,
                mediaAssistantLaunch && profileToRecord == MediaAssistantProfileLabel) : null;
        if (profileToRecord != null)
        {
            try { WriteStateFile(LocalAiPaths.ActiveProfileFile, profileToRecord); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The runtime is tracked but its profile cannot be recorded: stop it instead of leaving a runtime the
                // rest of PaRuX cannot describe. If it will not stop, its PID record stays so a later stop can retry.
                bool stopped = TryTerminate(process, TimeSpan.FromSeconds(15));
                if (stopped) ForgetManagedProcess(pidFile);
                if (pidFile == LocalAiPaths.TextPidFile) ClearTextLaunchIdentity();
                return new RuntimeResult(false, Path.GetFileName(exe) + " started, but PaRuX could not record its active profile (" + ex.Message + ")"
                    + (stopped ? ", so it was stopped. Check that the PaRuX data folder is writable." : ", and it did not stop. It stays recorded so no runtime starts beside it."));
            }
        }
        if (pidFile == LocalAiPaths.TextPidFile)
        {
            RecordActiveTextRuntime(args);
            Volatile.Write(ref _lastTextRequestedGpuLayers, LlamaLoadLogParser.RequestedGpuLayers(args));
        }

        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await isHealthy().ConfigureAwait(false))
            {
                // Health proves only that the listener is alive. A build that computes garbage still answers "ok", so the
                // launch is accepted only after one fixed question gets a plausible reply. A failed probe stops the process.
                if (!GamingActive && outputSanity is not null)
                {
                    RuntimeOutputSanity.Verdict verdict = await outputSanity(ct).ConfigureAwait(false);
                    if (!verdict.Plausible)
                    {
                        stopOnFailure();
                        return new RuntimeResult(false, Path.GetFileName(exe) + " reported healthy, but its output sanity check failed: "
                            + verdict.Reason + ". It was stopped.");
                    }
                }
                // A game can start while the model is still loading. GameStart writes its marker before it stops the
                // runtimes, and the PID record above already exists, so a launch that began before the marker is caught
                // here instead of staying resident through the game.
                if (!GamingActive)
                {
                    if (pidFile == LocalAiPaths.TextPidFile) ScheduleStartupCachePrewarm();
                    return new RuntimeResult(true, "Started: " + (profileToRecord ?? Path.GetFileName(exe)))
                    { OwnedTextLaunch = ownedTextLaunch };
                }
                if (!TryTerminate(process, TimeSpan.FromSeconds(15)))
                    return new RuntimeResult(false, "A game started while " + Path.GetFileName(exe)
                        + " was loading, and it did not stop. It is still running and remains tracked for a later stop.");
                ForgetManagedProcess(pidFile);
                if (profileToRecord != null) TryDelete(LocalAiPaths.ActiveProfileFile);
                if (pidFile == LocalAiPaths.TextPidFile) ClearActiveTextRuntime();
                return new RuntimeResult(false, "A game started while " + Path.GetFileName(exe) + " was loading, so it was stopped.");
            }
            if (process.HasExited)
            {
                // Stderr is drained asynchronously. Reading the file immediately after HasExited can
                // capture only startup chatter and lose the actual allocation/loader failure at EOF.
                // Keep this wait bounded if a grandchild inherited the pipe.
                if (stderrDrain is not null)
                {
                    try { await stderrDrain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                    catch (TimeoutException) { /* Preserve the available tail, never hang a failed launch. */ }
                }
                string tail = TailSafe(errLog, 40);
                ForgetManagedProcess(pidFile);
                if (profileToRecord != null) TryDelete(LocalAiPaths.ActiveProfileFile);
                if (pidFile == LocalAiPaths.TextPidFile) ClearActiveTextRuntime();
                if (pidFile == LocalAiPaths.TextPidFile) ClearTextLaunchIdentity();
                // The exit code and stderr name the cause when they can, so the user gets a CPU-specific reason and build instead of a bare exit.
                RuntimeLaunchFailureDiagnosis.Diagnosis? diagnosis = RuntimeLaunchFailureDiagnosis.Diagnose(process.ExitCode, tail);
                string cause = diagnosis is null ? string.Empty : " " + diagnosis.Cause + " " + diagnosis.SuggestedBuildVariant;
                string exitCode = "0x" + unchecked((uint)process.ExitCode).ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
                return new RuntimeResult(false, Path.GetFileName(exe) + " exited unexpectedly (exit code " + exitCode + ")." + cause + "\n" + tail);
            }
            await Task.Delay(LaunchHealthPollMs, ct).ConfigureAwait(false);
        }
        stopOnFailure();
        return new RuntimeResult(false, "Timed out waiting for " + Path.GetFileName(exe) + " to become healthy.");
    }

    /// <summary>The loopback port a launch argument list binds; the configured text port when it names none.</summary>
    internal static int LaunchPort(IReadOnlyList<string> args)
    {
        for (int i = 0; i + 1 < args.Count; i++)
            if (args[i] == "--port" && int.TryParse(args[i + 1], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535)
                return port;
        return TextPort;
    }

    /// <summary>
    /// The post-health output check for the text runtime on this instance's endpoint. The test seam replaces the network step only,
    /// so the decision and the launch behaviour around it stay the production code path.
    /// </summary>
    internal Task<RuntimeOutputSanity.Verdict> ProbeTextOutputSanityAsync(CancellationToken ct) =>
        TextOutputSanityProbeForTests is { } probe
            ? probe(ct)
            : RuntimeOutputSanity.ProbeAsync(TextEndpoint, OutputSanityHttp, ct);

    /// <summary>
    /// Resolves whether a text launch needs a blocking sanity probe. Already-verified
    /// (runtimeTag, modelPath, size, mtime, backend) pairs skip the probe completely;
    /// interactive Warmup/Ensure launches defer unverified probes to the background after /health.
    /// </summary>
    private (Func<CancellationToken, Task<RuntimeOutputSanity.Verdict>>? Probe, bool HasKey, RuntimeSanityCache.Key Key)
        BuildSanityProbe(string runtimeDirectory, string? modelPath, bool backgroundOnEnsure)
    {
        bool hasKey = RuntimeSanityCache.TryCreateKey(runtimeDirectory, modelPath, out RuntimeSanityCache.Key key);
        if (hasKey && RuntimeSanityCache.IsVerified(key))
            return (null, true, key);

        if (backgroundOnEnsure)
            return (null, hasKey, key);

        return (async token =>
        {
            RuntimeOutputSanity.Verdict verdict = await ProbeTextOutputSanityAsync(token).ConfigureAwait(false);
            if (verdict.Plausible && hasKey)
                RuntimeSanityCache.MarkVerified(key);
            return verdict;
        }, hasKey, key);
    }

    private void ScheduleBackgroundSanityProbe(RuntimeSanityCache.Key key, bool hasKey, int? launchedPid)
    {
        if (LaunchInterceptForTests is not null || GamingActive) return;
        CancellationToken offToken = Volatile.Read(ref _offCts).Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (GamingActive || offToken.IsCancellationRequested) return;
                if (launchedPid is int pid && GetTextProcessId() != pid) return;
                RuntimeOutputSanity.Verdict verdict = await ProbeTextOutputSanityAsync(offToken).ConfigureAwait(false);
                if (verdict.Plausible)
                {
                    if (hasKey) RuntimeSanityCache.MarkVerified(key);
                    return;
                }
                if (!GamingActive && !offToken.IsCancellationRequested
                    && (launchedPid is null || GetTextProcessId() == launchedPid))
                {
                    Trace.TraceWarning("Background output sanity check failed after /health (" + verdict.Reason + "); stopping text runtime.");
                    StopText();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Trace.TraceWarning("Background output sanity probe error: " + ex.Message); }
        });
    }

    /// <summary>
    /// Fire-and-forget pre-warming of /props template compatibility, VRAM telemetry, and GGUF
    /// header metadata right after llama-server becomes healthy so Turn 1 stays off disk/subprocess/HTTP paths.
    /// </summary>
    internal void ScheduleStartupCachePrewarm()
    {
        if (LaunchInterceptForTests is not null || GamingActive) return;
        _ = Task.Run(async () =>
        {
            try
            {
                Task propsTask = ReasoningEffortCompatibility.GetSupportedAsync(
                    OutputSanityHttp, TextEndpoint, CancellationToken.None);
                Task vramTask = GetVramMibAsync(CancellationToken.None);
                Task ggufTask = Task.Run(() => SmartRouterService.PrewarmCandidateMetadata());
                await Task.WhenAll(propsTask, vramTask, ggufTask).ConfigureAwait(false);
            }
            catch { /* best-effort background cache warmup */ }
        });
    }

    /// <summary>The first line of a runtime message, so a ladder trace stays one line per rung even when stderr is attached.</summary>
    private static string FirstLine(string message)
    {
        int newline = message.IndexOf('\n');
        return (newline < 0 ? message : message[..newline]).Trim();
    }

    private static async Task DrainToFileAsync(StreamReader reader, string path)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            await using var writer = new StreamWriter(stream) { AutoFlush = true };
            // SEC-F01: the runtime key must never reach a log. It is redacted per line, so a read boundary cannot split it.
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                await writer.WriteLineAsync(ManagedRuntimeCredentials.Redact(line)).ConfigureAwait(false);
        }
        catch { }
    }

    private static string TailSafe(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            string[] all = File.ReadAllLines(path);
            return ManagedRuntimeCredentials.Redact(string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)))) ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    /// <param name="forceRestart">Standard/Uncensored only: stop and relaunch even when the identical runtime is already healthy.</param>
    public Task<RuntimeResult> RunActionAsync(
        string action, CancellationToken ct, string? modelPathOverride = null, bool forceRestart = false) =>
        RunActionAsync(action, ct, modelPathOverride, forceRestart, null);

    internal async Task<RuntimeResult> RunActionAsync(
        string action, CancellationToken ct, string? modelPathOverride, bool forceRestart, Action? attestedReplacement)
    {
        TextStartIntent profileIntent = forceRestart ? TextStartIntent.ForcedRestart : TextStartIntent.ProfileRequest;
        switch (action)
        {
            case "On": SetMode("ON"); return await StartTextAsync(ct).ConfigureAwait(false);
            case "Off":
            {
                SetMode("OFF");
                // End any start in flight (queued for the gate or loading), then take the gate so that start has fully unwound before
                // everything is stopped. Without this a start that finished after Off left a runtime running behind a "Stopped." answer.
                CancellationTokenSource previousStarts = Interlocked.Exchange(ref _offCts, new CancellationTokenSource());
                try { previousStarts.Cancel(); } catch (AggregateException) { }
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return StopAll()
                        ? new RuntimeResult(true, "Stopped.")
                        : new RuntimeResult(false, "Local AI is set to OFF, but a process did not stop and is still running.");
                }
                finally { _gate.Release(); }
            }
            case "Auto":
                // AUTO is the normal serving mode, not an OFF-like reset. Stopping the warmed
                // model here made the next user message pay the entire model-load latency again.
                // Keep a healthy process hot; StartTextAsync remains idempotent and will repair a
                // missing or mismatched profile when the tray action is used after a cold start.
                SetMode("AUTO");
                return await StartTextAsync(ct).ConfigureAwait(false);
            case "Ensure":
                if (GetMode() == "OFF") return new RuntimeResult(false, "Local AI is in OFF mode.");
                return await StartTextAsync(ct).ConfigureAwait(false);
            case "Standard":
                SetTextProfile("STANDARD"); if (GetMode() == "OFF") SetMode("AUTO");
                // No unconditional stop: StartTextAsync keeps an identical healthy runtime warm and otherwise stops it itself.
                return await StartTextAsync(ct, modelPathOverride, profileIntent).ConfigureAwait(false);
            case "Uncensored":
                if (GamingActive) return new RuntimeResult(false, "A game is currently active; local AI start is blocked.");
                SetTextProfile("UNCENSORED"); if (GetMode() == "OFF") SetMode("AUTO");
                return await StartTextAsync(ct, modelPathOverride, profileIntent).ConfigureAwait(false);
            case "MediaStart":
                if (GetMode() == "OFF") return new RuntimeResult(false, "Local AI is in OFF mode.");
                return await StartMediaAsync(ct, explicitOwnerStart: true, attestedReplacement).ConfigureAwait(false);
            case "MediaStop":
                bool mediaStopped = StopMedia();
                bool textStopped = StopText();
                return mediaStopped && textStopped
                    ? new RuntimeResult(true, "Stopped.")
                    : new RuntimeResult(false, "A local AI process did not stop and is still running.");
            case "GameStart":
                return GamingMarker.Enter(() =>
                {
                    RememberTextForGaming();
                    Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.GameMarkerFile)!);
                    File.WriteAllText(LocalAiPaths.GameMarkerFile, JsonSerializer.Serialize(new { started = DateTime.UtcNow, source = "Playnite" }));
                }, StopAll, ct)
                    ? new RuntimeResult(true, "Game mode on.")
                    : new RuntimeResult(false,
                        "Game mode is on and no new AI work can start, but a local AI process did not stop and is still holding resources.");
            case "GameStop":
                return GamingMarker.TryLeave(LocalAiPaths.GameMarkerFile, StopAll, ct) switch
                {
                    GamingMarkerTransition.ReleaseResult.Released => new RuntimeResult(true, "Game mode off."),
                    GamingMarkerTransition.ReleaseResult.StopUnconfirmed => new RuntimeResult(false,
                        "A local AI process did not confirm exit. The Gaming hard-off marker was not cleared."),
                    GamingMarkerTransition.ReleaseResult.MarkerChanged => new RuntimeResult(false,
                        "The Gaming state changed while children stopped. The current hard-off marker was not cleared."),
                    _ => new RuntimeResult(false, "Could not confirm Gaming marker release. Retry Return to AI.")
                };
            default: return new RuntimeResult(false, "Unsupported runtime action.");
        }
    }

    public async Task<string> GetStatusTextAsync(CancellationToken ct)
    {
        bool hasGpu = await HasHeavyGpuAsync(ct).ConfigureAwait(false);
        string gpu = hasGpu ? "capable GPU available" : "no capable GPU detected";
        string game = GamingActive ? "game active" : "no game reported";
        Process? textProcess = GetManagedProcess(LocalAiPaths.TextPidFile, "llama-server");
        string text;
        if (textProcess != null)
        {
            string profile = ReadTrimmed(LocalAiPaths.ActiveProfileFile);
            text = await IsTextHealthyAsync(ct).ConfigureAwait(false)
                ? $"text ready ({profile}, PID {textProcess.Id})" : $"text loading ({profile}, PID {textProcess.Id})";
        }
        else if (ManagedRuntimeMayBeRunning(LocalAiPaths.TextPidFile, "llama-server"))
            text = "text unverified (a recorded runtime cannot be proven stopped)";
        else if (GetRememberedGamingUnload() is { } unloaded)
            text = "text " + GamingRestorePolicy.Describe(unloaded, GamingActive, GetMode());
        else text = "text off";
        Process? mediaProcess = GetManagedProcess(LocalAiPaths.MediaPidFile, "python", "pythonw");
        string media = mediaProcess != null
            ? (await IsMediaHealthyAsync(ct).ConfigureAwait(false) ? $"media ready (PID {mediaProcess.Id})" : $"media loading (PID {mediaProcess.Id})")
            : ManagedRuntimeMayBeRunning(LocalAiPaths.MediaPidFile, "python", "pythonw")
                ? "media unverified (a recorded runtime cannot be proven stopped)" : "media off";
        string pool = HotModelPoolCatalog.IsActive ? "; hot model pool active" : string.Empty;
        // A multi-rung trace is shown only when the last start needed recovery, so a plain start keeps the status line unchanged.
        string ladder = _lastTextLaunchTrace.Count > 1 ? "; launch ladder: " + string.Join(" -> ", _lastTextLaunchTrace) : string.Empty;
        return $"Mode {GetMode()}; text profile {GetTextProfile()}; {gpu}; {game}; {text}; {media}{pool}{ladder}.";
    }
}
