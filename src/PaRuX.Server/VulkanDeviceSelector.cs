using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Picks the llama.cpp Vulkan device for the text runtime. Vulkan enumerates every adapter, and the
/// integrated GPU is often <c>Vulkan0</c> (measured: Radeon 780M as Vulkan0, RTX 5080 as Vulkan1,
/// about 30 vs about 190 tokens/s on the same model), so a hard-coded index silently runs on the
/// slow device. The choice prefers a discrete adapter over an integrated one, then the most dedicated
/// video memory, and only considers devices that fit the model and pass the health probe. An explicit
/// user device always wins. Without a usable listing the previous behaviour (Vulkan0) is kept, with the
/// reason surfaced.
/// </summary>
internal static partial class VulkanDeviceSelector
{
    internal const string DefaultDevice = "Vulkan0";
    internal const string UserDeviceEnvironmentVariable = "PARUX_LLAMA_DEVICE";
    private const long IntegratedDedicatedCeilingBytes = 2L * 1024 * 1024 * 1024;
    /// <summary>A discrete card below this is not assumed to beat an integrated GPU with a large shared pool.</summary>
    internal const long MinimumUsefulDiscreteMib = 4096;
    /// <summary>How long a device listing (names, indices and the free memory it reports) is trusted.</summary>
    internal static TimeSpan ListingFreshness { get; set; } = TimeSpan.FromSeconds(20);
    internal static Func<GpuInventoryStatus>? InventoryOverrideForTests;

    /// <param name="FreeMib">Free memory the driver reported, or -1 when the listing did not carry it.</param>
    internal readonly record struct VulkanDevice(int Index, string Name, long TotalMib, long FreeMib = -1)
    {
        internal string Id => "Vulkan" + Index.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The outcome of a device choice. <see cref="Device"/> is null only when <see cref="CpuFallback"/> is true
    /// (every candidate failed its health probe), in which case the launch must use CPU arguments.</summary>
    internal sealed record DeviceChoice(string? Device, string Reason, bool UsedFallback = false, bool CpuFallback = false, bool Discrete = false)
    {
        internal VulkanDedicatedPlanningObservation? DedicatedPlanningObservation { get; init; }
    }

    [GeneratedRegex(@"^\s*Vulkan(?<i>\d+):\s*(?<name>.+?)\s*\((?<total>\d+)\s*MiB(?:,\s*(?<free>\d+)\s*MiB free)?", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceLine();

    /// <summary>Parses <c>llama-server --list-devices</c> output; non-Vulkan and malformed lines are ignored.</summary>
    internal static List<VulkanDevice> ParseDevices(string? output)
    {
        var devices = new List<VulkanDevice>();
        if (string.IsNullOrWhiteSpace(output)) return devices;
        foreach (string line in output.Split('\n'))
        {
            Match m = DeviceLine().Match(line.TrimEnd('\r'));
            if (!m.Success) continue;
            if (!int.TryParse(m.Groups["i"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) continue;
            long.TryParse(m.Groups["total"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long total);
            long free = m.Groups["free"].Success
                && long.TryParse(m.Groups["free"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long f) ? f : -1;
            devices.Add(new VulkanDevice(index, m.Groups["name"].Value.Trim(), total, free));
        }
        return devices;
    }

    private static bool TryParseCompleteListing(string? output, out List<VulkanDevice> devices)
    {
        devices = [];
        const int maxListingChars = 256 * 1024;
        const int maxDeviceRows = 64;
        if (string.IsNullOrWhiteSpace(output) || output.Length > maxListingChars) return false;
        var seen = new HashSet<int>();
        foreach (string input in output.Split('\n'))
        {
            string line = input.Trim();
            // The installed tool writes logs and headers around the rows. A line
            // starting with a Vulkan adapter ordinal must be a complete row.
            if (line.Length <= 6 || !line.StartsWith("Vulkan", StringComparison.Ordinal)
                || !char.IsAsciiDigit(line[6])) continue;
            Match match = DeviceLine().Match(line);
            if (!match.Success || !line.AsSpan(match.Length).SequenceEqual(")")
                || !int.TryParse(match.Groups["i"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                || !long.TryParse(match.Groups["total"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long total)
                || total <= 0 || !seen.Add(index) || devices.Count >= maxDeviceRows)
                return false;

            long free = -1;
            Group freeGroup = match.Groups["free"];
            if (freeGroup.Success && (!long.TryParse(freeGroup.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out free)
                || free > total))
                return false;
            devices.Add(new VulkanDevice(index, match.Groups["name"].Value.Trim(), total, free));
        }
        return devices.Count > 0;
    }

    private static DeviceChoice CorporateListingUnavailable() =>
        new(null, "A complete Vulkan device listing could not be verified for the memory-checked GPU.",
            UsedFallback: true, CpuFallback: true);

    /// <summary>Compatibility wrapper: the chosen device id, with no memory requirement and no override.</summary>
    internal static string Choose(IReadOnlyList<VulkanDevice> devices, GpuInventoryStatus? inventory) =>
        Select(devices, inventory).Device ?? DefaultDevice;

    private sealed record Ranked(VulkanDevice Device, bool Integrated, long DedicatedMib, bool Matched);

    /// <summary>
    /// Chooses the llama.cpp device. Precedence: an explicit user device; then, among devices that pass the health probe and
    /// (when a requirement is known) have enough free memory for the model and KV cache: discrete before integrated, then the
    /// most dedicated memory, then the most free memory. A single device is used as is, with no probe. An unusable device list
    /// keeps the previous default. When every candidate fails its probe the result is a CPU fallback, never a failed device.
    /// </summary>
    /// <param name="requiredMib">Model plus KV estimate in MiB; 0 when unknown (fit is then not considered).</param>
    /// <param name="userDevice">An explicit user choice such as "Vulkan1"; always honoured.</param>
    /// <param name="isHealthy">Null means every device is considered healthy.</param>
    internal static DeviceChoice Select(IReadOnlyList<VulkanDevice> devices, GpuInventoryStatus? inventory,
        long requiredMib = 0, string? userDevice = null, Func<VulkanDevice, bool>? isHealthy = null)
    {
        if (!string.IsNullOrWhiteSpace(userDevice))
            return new DeviceChoice(userDevice.Trim(), "Device set explicitly by the user (" + userDevice.Trim() + ").");
        if (devices.Count == 0)
            return new DeviceChoice(DefaultDevice, "llama.cpp device list unavailable; kept " + DefaultDevice + ".", UsedFallback: true);
        if (devices.Count == 1)
            return new DeviceChoice(devices[0].Id, "Single GPU device (" + devices[0].Name + ").",
                Discrete: inventory is { Available: true } && Rank(devices, inventory) is [{ Integrated: false, DedicatedMib: >= MinimumUsefulDiscreteMib }]);
        if (inventory is not { Available: true })
            return new DeviceChoice(DefaultDevice, "GPU inventory unavailable; kept " + DefaultDevice + ".", UsedFallback: true);

        List<Ranked> ranked = Rank(devices, inventory);
        List<Ranked> healthy = isHealthy == null ? ranked : ranked.Where(r => isHealthy(r.Device)).ToList();
        if (healthy.Count == 0)
            return new DeviceChoice(null, "Every GPU device failed its health probe; using the CPU.", UsedFallback: true, CpuFallback: true);

        // A discrete card of useful size always stays in the pool, even when the model does not fit it entirely: partial offload to the
        // card beats running on the integrated GPU alone. Fit only chooses among devices of the same class, or decides when there is no
        // useful discrete card (an iGPU-only machine, or a tiny dGPU that competes with the iGPU).
        List<Ranked> pool = healthy.Where(r => !r.Integrated && r.DedicatedMib >= MinimumUsefulDiscreteMib).ToList();
        if (pool.Count == 0) pool = healthy;
        bool noneFits = false;
        if (requiredMib > 0)
        {
            List<Ranked> fitting = pool.Where(r => FreeOrTotal(r.Device) >= requiredMib).ToList();
            if (fitting.Count > 0) pool = fitting; else noneFits = true;
        }
        Ranked best = pool
            .OrderBy(r => r.Integrated ? 1 : 0)
            .ThenByDescending(r => r.DedicatedMib)
            .ThenByDescending(r => FreeOrTotal(r.Device))
            .ThenBy(r => r.Device.Index)
            .First();
        string memoryClass = !best.Matched ? "adapter memory class unconfirmed" : best.Integrated ? "integrated" : "discrete";
        string reason = best.Device.Id + " (" + best.Device.Name + ", " + memoryClass + ") chosen from "
            + string.Join(", ", ranked.Select(r => r.Device.Id + " " + r.Device.Name))
            + (noneFits ? "; no device reports enough free memory for the model, so the best device is used and layers are fitted" : "")
            + (healthy.Count < ranked.Count ? "; devices that failed the health probe were skipped" : "") + ".";
        // Not a fallback when the best device is not Vulkan0 or when more than one device competed: it is a decision, and it is surfaced.
        return new DeviceChoice(best.Device.Id, reason, Discrete: !best.Integrated && best.DedicatedMib >= MinimumUsefulDiscreteMib);
    }

    // Corporate launches all layers, so the permissive standard selector is inappropriate:
    // it may pick a different adapter or keep one that cannot fit. A name match is not a
    // persistent hardware ID: accept only a unique exact normalized label in both views.
    internal static DeviceChoice SelectForPlannedAdapter(IReadOnlyList<VulkanDevice> devices,
        GpuInventoryStatus? inventory, GpuAdapterStatus planned, long requiredMib, string? userDevice,
        Func<VulkanDevice, bool>? isHealthy)
    {
        static DeviceChoice Refuse(string reason) => new(null, reason, UsedFallback: true, CpuFallback: true);
        string name = Plain(planned.Name);
        if (inventory is not { Available: true } || planned.IsSoftware || name.Length == 0
            || !inventory.Adapters.Any(a => ReferenceEquals(a, planned))
            || inventory.Adapters.Count(a => Plain(a.Name) == name) != 1)
            return Refuse("The memory-checked GPU could not be matched uniquely in the Windows inventory.");

        var matches = devices.Where(d => Plain(d.Name) == name).ToArray();
        if (matches.Length != 1 || devices.Count(d => d.Index == matches[0].Index) != 1)
            return Refuse("The memory-checked GPU could not be matched uniquely to a Vulkan device.");
        VulkanDevice device = matches[0];
        if (!string.IsNullOrWhiteSpace(userDevice) && !string.Equals(userDevice.Trim(), device.Id, StringComparison.OrdinalIgnoreCase))
            return Refuse("The requested Vulkan device is not the memory-checked GPU.");
        if (requiredMib <= 0 || device.FreeMib < requiredMib || device.FreeMib > device.TotalMib)
            return Refuse("The memory-checked GPU does not report enough available Vulkan memory for full offload.");
        if (isHealthy is not null && !isHealthy(device))
            return Refuse("The memory-checked Vulkan device is temporarily unavailable.");
        return new DeviceChoice(device.Id, "The memory-checked adapter matched " + device.Id + ".",
            Discrete: !CorporateGpuBackendPolicy.IsIntegrated(planned));
    }

    private static long FreeOrTotal(VulkanDevice d) => d.FreeMib >= 0 ? d.FreeMib : d.TotalMib;

    private static List<Ranked> Rank(IReadOnlyList<VulkanDevice> devices, GpuInventoryStatus inventory)
    {
        const int maxRows = 64;
        if (devices.Count > maxRows || inventory.Adapters.Count > maxRows)
            return devices.Select(d => new Ranked(d, Integrated: true, DedicatedMib: 0, Matched: false)).ToList();

        var allDeviceRows = devices.Select(d => (Device: d, Label: Plain(d.Name))).ToArray();
        var deviceRows = allDeviceRows.GroupBy(row => row.Device.Index)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single()).ToArray();
        var adapterRows = inventory.Adapters
            .Where(a => a is { IsSoftware: false } && !string.IsNullOrWhiteSpace(a.Name))
            .Select(a => (Adapter: a, Label: Plain(a.Name))).ToArray();
        var deviceLabels = allDeviceRows.Select(row => row.Label).ToHashSet(StringComparer.Ordinal);
        var adapterLabels = adapterRows.Select(row => row.Label).ToHashSet(StringComparer.Ordinal);
        var unconfirmedDedicatedLabels = adapterRows.Where(row => !HasDedicatedObservation(row.Adapter))
            .Select(row => row.Label).ToHashSet(StringComparer.Ordinal);
        var mixedVendorLabels = adapterRows.Where(row => row.Adapter.VendorId != 0)
            .GroupBy(row => row.Label, StringComparer.Ordinal)
            .Where(group => group.Select(row => row.Adapter.VendorId).Distinct().Skip(1).Any())
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var matched = new Dictionary<int, GpuAdapterStatus>();
        var used = new HashSet<GpuAdapterStatus>();

        static bool ExactName(string first, string second) => first.Length > 0 && first == second;
        static uint VendorHint(string label) => label switch
        {
            _ when label.StartsWith("amd", StringComparison.Ordinal) || label.StartsWith("radeon", StringComparison.Ordinal) => 0x1002,
            _ when label.StartsWith("intel", StringComparison.Ordinal) => 0x8086,
            _ when label.StartsWith("nvidia", StringComparison.Ordinal) || label.StartsWith("geforce", StringComparison.Ordinal) => 0x10DE,
            _ => 0
        };
        static bool HasDedicatedObservation(GpuAdapterStatus adapter) =>
            adapter.DedicatedVideoMemoryBytes > IntegratedDedicatedCeilingBytes && !GpuMemoryTopology.IsSharedMemoryPrimary(adapter);
        static bool ExactDedicatedMib(VulkanDevice device, GpuAdapterStatus adapter) =>
            device.TotalMib > 0 && device.TotalMib == adapter.DedicatedVideoMemoryBytes / (1024L * 1024L);

        // Reserve exact names before considering aliases. A bare "RX 7600"
        // must not take the "RX 7600 XT" device just because it was listed first.
        MatchMutuallyUnique((d, a) => ExactName(d.Label, a.Label));

        // Identical labels can describe different VRAM variants. Only an exact
        // dedicated-memory observation from both views can disambiguate them.
        // A shared aperture may equal a different GPU's dedicated capacity;
        // never infer that equality within a mixed or unconfirmed memory group.
        MatchMutuallyUnique((d, a) => ExactName(d.Label, a.Label) && !mixedVendorLabels.Contains(d.Label)
            && !unconfirmedDedicatedLabels.Contains(d.Label) && ExactDedicatedMib(d.Device, a.Adapter));

        // Unresolved exact labels must not fall through to a weaker, different
        // match. Preserve unambiguous aliases when neither side has an exact label.
        MatchMutuallyUnique((d, a) => NamesMatch(d.Label, a.Label)
            && !adapterLabels.Contains(d.Label) && !deviceLabels.Contains(a.Label));

        // Unrelated labels are never paired by capacity alone. The fallback can
        // still rank Vulkan's own memory observations without claiming discrete VRAM.

        return devices.Select(d =>
        {
            if (!matched.TryGetValue(d.Index, out GpuAdapterStatus? a))
                return new Ranked(d, Integrated: true, DedicatedMib: 0, Matched: false);
            bool sharedMemory = GpuMemoryTopology.IsSharedMemoryPrimary(a);
            if (a.DedicatedVideoMemoryBytes <= 0 && !sharedMemory)
                return new Ranked(d, Integrated: true, DedicatedMib: 0, Matched: false);
            bool integrated = a.DedicatedVideoMemoryBytes < IntegratedDedicatedCeilingBytes || sharedMemory;
            return new Ranked(d, integrated, integrated ? 0 : a.DedicatedVideoMemoryBytes / (1024L * 1024L), Matched: true);
        }).ToList();

        void MatchMutuallyUnique(Func<(VulkanDevice Device, string Label), (GpuAdapterStatus Adapter, string Label), bool> matches)
        {
            var possible = new Dictionary<int, GpuAdapterStatus>();
            var observations = new Dictionary<GpuAdapterStatus, int>();
            foreach (var device in deviceRows)
            {
                if (matched.ContainsKey(device.Device.Index)) continue;
                GpuAdapterStatus? candidate = null;
                int count = 0;
                uint vendorHint = VendorHint(device.Label);
                foreach (var adapter in adapterRows)
                {
                    if (used.Contains(adapter.Adapter) || (vendorHint != 0 && adapter.Adapter.VendorId != 0
                        && vendorHint != adapter.Adapter.VendorId) || !matches(device, adapter)) continue;
                    observations[adapter.Adapter] = observations.GetValueOrDefault(adapter.Adapter) + 1;
                    candidate = adapter.Adapter;
                    count++;
                }
                if (count == 1) possible.Add(device.Device.Index, candidate!);
            }
            foreach (var (index, adapter) in possible)
            {
                if (observations[adapter] != 1) continue;
                matched.Add(index, adapter);
                used.Add(adapter);
            }
        }
    }

    /// <summary>Windows names carry trademark marks the Vulkan driver omits ("Radeon(TM) RX 7900" vs "Radeon RX 7900"), so both are
    /// compared as plain letters and digits.</summary>
    internal static string Plain(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char c in name.Replace("(TM)", "").Replace("(R)", "").Replace("™", "").Replace("®", ""))
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static bool NamesMatch(string a, string b) =>
        a.Length > 0 && b.Length > 0 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal));

    // The listing (names, indices and the free memory the driver reports) is trusted for a short time only: free memory changes with every
    // game or app, and a removed eGPU or an upgraded runtime must not leave a stale --device VulkanN. The key includes the runtime file's
    // timestamp. An empty listing (timeout, antivirus scan) is retried after two minutes.
    private static readonly Dictionary<string, (List<VulkanDevice> Devices, CacheObservation Observed)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DateTime> FailedUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();
    private static (GpuInventoryStatus Inventory, CacheObservation Observed)? _inventoryCache;
    internal static Func<string, CancellationToken, Task<string>>? ListDevicesOverrideForTests;
    internal static TimeProvider CacheClock { get; set; } = TimeProvider.System;
    private readonly record struct CacheObservation(DateTime Utc, long Timestamp);

    /// <summary>Records that a launch failed fast on this device (load error or out of memory), so it is skipped for ten minutes.
    /// Never call it for a timeout, a stop, a cancellation or a model that is simply too large.</summary>
    internal static void MarkFailed(string? device)
    {
        if (string.IsNullOrWhiteSpace(device)) return;
        lock (CacheLock) FailedUntilUtc[device.Trim()] = DateTime.UtcNow.AddMinutes(10);
    }

    /// <summary>Any healthy launch proves the devices work again.</summary>
    internal static void ClearFailed()
    {
        lock (CacheLock) FailedUntilUtc.Clear();
    }

    /// <summary>True when a failed launch message describes a device or driver problem rather than a timeout, stop or oversized model.</summary>
    internal static bool IsDeviceFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string m = message.ToLowerInvariant();
        if (m.Contains("timed out") || m.Contains("timeout") || m.Contains("cancel") || m.Contains("stopped") || m.Contains("game")
            || m.Contains("too large") || m.Contains("does not fit")) return false;
        return m.Contains("out of memory") || m.Contains("vk_error") || m.Contains("failed to load") || m.Contains("device lost")
            || m.Contains("failed to create") || m.Contains("exited");
    }

    internal static void ResetForTests()
    {
        lock (CacheLock) { Cache.Clear(); FailedUntilUtc.Clear(); _inventoryCache = null; }
        ListingFreshness = TimeSpan.FromSeconds(20);
        InventoryOverrideForTests = null;
        ListDevicesOverrideForTests = null;
        CacheClock = TimeProvider.System;
    }

    private static bool IsMarkedFailed(VulkanDevice d)
    {
        lock (CacheLock) return FailedUntilUtc.TryGetValue(d.Id, out DateTime until) && until > DateTime.UtcNow;
    }

    internal static string? UserDevice() =>
        Environment.GetEnvironmentVariable(UserDeviceEnvironmentVariable) is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    /// <summary>Resolves the device for the installed Vulkan runtime; never throws and never blocks longer than a few seconds.
    /// When every device failed its probe the result is the default, so callers that must honour CPU fallback use <see cref="ChooseAsync"/>.</summary>
    internal static async Task<string> ResolveAsync(GpuInventoryStatus? inventory, CancellationToken ct) =>
        (await ChooseAsync(inventory, 0, null, ct).ConfigureAwait(false)).Device ?? DefaultDevice;

    private static CacheObservation ObserveCacheClock() =>
        new(CacheClock.GetUtcNow().UtcDateTime, CacheClock.GetTimestamp());

    // Wall clocks can reject a future observation; only elapsed monotonic
    // time can prove that a tolerated correction did not extend its lifetime.
    private static bool IsFreshCacheObservation(CacheObservation fetched, CacheObservation now, TimeSpan lifetime)
    {
        if (fetched.Utc > now.Utc || now.Utc - fetched.Utc > lifetime || now.Timestamp < fetched.Timestamp)
            return false;
        TimeSpan elapsed = CacheClock.GetElapsedTime(fetched.Timestamp, now.Timestamp);
        return elapsed >= TimeSpan.Zero && elapsed <= lifetime;
    }

    private static string RuntimeKey(string exe)
    {
        try { return exe + "|" + File.GetLastWriteTimeUtc(exe).Ticks; } catch { return exe; }
    }

    /// <summary>The full decision with its surfaced reason. A user device (argument, else the environment variable) wins.</summary>
    internal static async Task<DeviceChoice> ChooseAsync(GpuInventoryStatus? inventory, long requiredMib, string? userDevice,
        CancellationToken ct, GpuAdapterStatus? plannedAdapter = null)
    {
        ct.ThrowIfCancellationRequested();
        userDevice = string.IsNullOrWhiteSpace(userDevice) ? UserDevice() : userDevice;
        if (plannedAdapter is null && !string.IsNullOrWhiteSpace(userDevice)) return Select([], inventory, requiredMib, userDevice);
        try
        {
            string exe = Path.Combine(LocalAiPaths.RuntimeVulkanPath, LocalAiPaths.LlamaServerExecutable);
            if (ListDevicesOverrideForTests == null && !File.Exists(exe))
                return plannedAdapter is null
                    ? new DeviceChoice(DefaultDevice, "Vulkan runtime not installed; kept " + DefaultDevice + ".", UsedFallback: true)
                    : CorporateListingUnavailable();
            string key = RuntimeKey(exe);
            List<VulkanDevice>? devices = null;
            List<VulkanDevice>? freshComplete = null;
            DateTime freshStarted = default;
            lock (CacheLock)
                if (plannedAdapter is null && Cache.TryGetValue(key, out var cached)
                    && IsFreshCacheObservation(cached.Observed, ObserveCacheClock(),
                        cached.Devices.Count > 0 ? ListingFreshness : TimeSpan.FromMinutes(2)))
                    devices = cached.Devices;
            if (devices == null)
            {
                try
                {
                    freshStarted = DateTime.UtcNow;
                    (string output, bool succeeded) = ListDevicesOverrideForTests != null
                        ? (await ListDevicesOverrideForTests(exe, ct).ConfigureAwait(false), true)
                        : await ListDevicesAsync(exe, ct).ConfigureAwait(false);
                    if (plannedAdapter is not null)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!succeeded || !TryParseCompleteListing(output, out devices)) return CorporateListingUnavailable();
                    }
                    else
                    {
                        devices = ParseDevices(output);
                        if (succeeded && TryParseCompleteListing(output, out var complete)) freshComplete = complete;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { devices = []; }
                catch (Exception) when (!ct.IsCancellationRequested) { devices = []; }
                if (plannedAdapter is null)
                    lock (CacheLock) { Cache.Clear(); Cache[key] = (devices, ObserveCacheClock()); }
            }
            ct.ThrowIfCancellationRequested();
            // A Vulkan ordinal belongs to this listing, not to a physical
            // adapter. Corporate admission already uses its per-model DXGI
            // adapter cooldown; an ordinary failure must not block a
            // separately memory-checked adapter now reusing that ordinal.
            if (plannedAdapter is not null)
                return SelectForPlannedAdapter(devices, inventory, plannedAdapter, requiredMib, userDevice, isHealthy: null);
            DeviceChoice choice = Select(devices, inventory, requiredMib, null, d => !IsMarkedFailed(d));
            return freshComplete is not null && !choice.UsedFallback && !choice.CpuFallback
                ? choice with { DedicatedPlanningObservation = VulkanDedicatedPlanningObservation.Capture(
                    inventory, freshComplete, choice.Device, freshStarted) }
                : choice;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            ct.ThrowIfCancellationRequested();
            return plannedAdapter is null
                ? new DeviceChoice(DefaultDevice, "Device selection failed; kept " + DefaultDevice + ".", UsedFallback: true)
                : CorporateListingUnavailable();
        }
    }

    /// <summary>Synchronous form for launch builders that have no async context. The DXGI inventory is cached briefly and the device
    /// listing shares the same short cache, so repeated argument building does not re-probe.</summary>
    internal static DeviceChoice ResolveBlockingChoice(GpuInventoryStatus? inventory = null)
    {
        try
        {
            return Task.Run(async () =>
            {
                GpuInventoryStatus inv;
                if (inventory != null) inv = inventory;
                else if (InventoryOverrideForTests != null) inv = InventoryOverrideForTests();
                else
                {
                    (GpuInventoryStatus Inventory, CacheObservation Observed)? cached;
                    lock (CacheLock) cached = _inventoryCache;
                    if (cached is { } c && IsFreshCacheObservation(c.Observed, ObserveCacheClock(), ListingFreshness)) inv = c.Inventory;
                    else
                    {
                        inv = new GpuInventoryService().GetStatus();
                        lock (CacheLock) _inventoryCache = (inv, ObserveCacheClock());
                    }
                }
                return await ChooseAsync(inv, 0, null, CancellationToken.None).ConfigureAwait(false);
            }).GetAwaiter().GetResult();
        }
        catch { return new DeviceChoice(DefaultDevice, "Device selection failed; kept " + DefaultDevice + ".", UsedFallback: true); }
    }

    /// <summary>The value to pass to --device / -dev for a choice: the device, or "none" (no offload) when every device failed.</summary>
    internal static string ArgumentFor(DeviceChoice choice) => choice.Device ?? "none";

    private static async Task<(string Output, bool Succeeded)> ListDevicesAsync(string exe, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe, "--list-devices")
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string output = await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false);
            return (output, process.ExitCode == 0);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
}
