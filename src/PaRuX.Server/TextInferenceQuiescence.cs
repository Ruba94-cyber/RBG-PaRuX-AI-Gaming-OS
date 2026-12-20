using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>
/// Proves that the managed llama-server has no request currently processing before media takes the
/// GPU away from it. A media writer has already blocked new PaRuX text inference through
/// MediaExecutionCoordinator when this runs, so the slot count can only drain for PaRuX-owned
/// callers. The slot probe additionally catches loopback tools talking directly to llama-server.
///
/// llama.cpp router mode does not reliably expose /slots on the router itself. When PaRuX's hot
/// model pool is active, the router's /v1/models metadata is therefore used to discover each loaded
/// child port and the child /slots endpoints are probed directly. If trustworthy state cannot be
/// obtained, the swap fails closed instead of truncating an unknown request.
/// </summary>
public static class TextInferenceQuiescence
{
    private static int TextPort => LocalAiPaths.TextPort;
    private static string ProviderEndpoint => LocalRuntimeService.CurrentManagedProviderEndpoint;
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    // SEC-F01: /slots of a keyed managed runtime needs the runtime key. That probe goes through the attested, key-carrying
    // handler, so the key is written only to a connection proven to belong to the launched process. Router child ports and
    // runtimes without a key keep using the plain client above, which never carries the key.
    private static readonly HttpClient KeyedHttp = new(ManagedRuntimePeers.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    public static Task WaitForIdleAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        WaitForObservedIdleAsync(timeout, ProbeAsync, HasPositiveBusyEvidenceAsync,
            static () => MediaExecutionCoordinator.Current.Snapshot().ActiveTextReaders > 0, cancellationToken);

    // A background retirement should not treat an unsupported probe or missing listener
    // as proof that a resident was idle. Explicit media swaps retain their own fallback.
    internal static async Task<PassiveMediaAssistantRelease.Observation> ObservePassiveAssistantAsync(TextLaunchBinding launch, int port,
        Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        string endpoint = "http://127.0.0.1:" + port;
        using var client = new HttpClient(new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
            server => server.Address.Equals(IPAddress.Loopback) && server.Port == port && isCurrent()
                ? [launch.Identity] : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false,
            connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy)))
            { Timeout = Timeout.InfiniteTimeSpan };

        // This path is deliberately not allowed to use the generic probe's
        // unkeyed fallback or router-child discovery.
        Task<HttpResponseMessage> ReadAsync(string path, CancellationToken token) =>
            client.GetAsync(endpoint + path, HttpCompletionOption.ResponseHeadersRead, token);

        return await ConfirmPassiveAssistantIdleAsync(port, launch.Descriptor?.ReadExplicitParallelSlots(), ReadAsync, isCurrent,
            static () => MediaExecutionCoordinator.Current.Snapshot().ActiveTextReaders > 0,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<PassiveMediaAssistantRelease.Observation> ConfirmPassiveAssistantIdleAsync(
        int port, int? expectedParallelSlots, Func<string, CancellationToken, Task<HttpResponseMessage>> exactRead, Func<bool> isCurrent,
        Func<bool> hasCoreReaders, CancellationToken ct)
    {
        Task<PassiveMediaAssistantRelease.Observation> ObserveAsync() =>
            ObservePassiveAssistantSlotsAsync(async token =>
            {
                if (await IsSleepingAsync(token, exactRead, requireUnambiguous: true).ConfigureAwait(false))
                    return new SlotProbe(SlotState.Idle, 0, 0, ServerResponded: true);
                // Quiet rows cannot prove the whole awake assistant is idle
                // without the exact launch's explicit slot coverage.
                if (expectedParallelSlots is not (>= 1 and <= MaximumObservedSlots))
                    return new SlotProbe(SlotState.Unsupported, 0, 0);
                return await ProbeSlotsEndpointAsync("http://127.0.0.1:" + port + "/slots", port, token, exactRead,
                        expectedParallelSlots)
                    .ConfigureAwait(false);
            }, isCurrent, hasCoreReaders, ct);

        var first = await ObserveAsync().ConfigureAwait(false);
        if (first != PassiveMediaAssistantRelease.Observation.Idle) return first;

        // Loopback clients outside Core's reader lease can arrive after the first
        // quiet reply. Confirm this exact listener again within the same probe
        // budget. The stop still needs its retained process check; two responses
        // are observations, not an atomic runtime admission lock.
        return await ObserveAsync().ConfigureAwait(false);
    }

    internal static async Task<PassiveMediaAssistantRelease.Observation> ObservePassiveAssistantSlotsAsync(
        Func<CancellationToken, Task<SlotProbe>> readSlots, Func<bool> isCurrent, Func<bool> hasCoreReaders,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!isCurrent()) return PassiveMediaAssistantRelease.Observation.Unavailable;
        SlotProbe probe = await readSlots(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!isCurrent()) return PassiveMediaAssistantRelease.Observation.Unavailable;

        // Only a fresh, valid Busy slot table on the authenticated listener
        // may defer. Unknown/read failure/foreign listener cannot schedule a retry.
        return probe switch
        {
            { State: SlotState.Busy, Processing: > 0 } when probe.Processing <= probe.Slots =>
                PassiveMediaAssistantRelease.Observation.Busy,
            { State: SlotState.Idle, Slots: >= 0, Processing: 0 } when !hasCoreReaders() =>
                PassiveMediaAssistantRelease.Observation.Idle,
            _ => PassiveMediaAssistantRelease.Observation.Unavailable
        };
    }

    internal static async Task WaitForObservedIdleAsync(TimeSpan timeout,
        Func<CancellationToken, Task<SlotProbe>> readSlots,
        Func<CancellationToken, Task<bool>> hasPositiveBusyEvidence,
        Func<bool> hasActiveCoreReaders, CancellationToken cancellationToken, bool requirePositiveIdle = false)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        DateTime deadline = DateTime.UtcNow + timeout;
        bool observedBusy = false;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SlotProbe probe = await readSlots(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            switch (probe.State)
            {
                case SlotState.TextServerAbsent or SlotState.Unsupported when requirePositiveIdle:
                    throw new TextRuntimeStateUnavailableException(
                        "The managed text runtime did not provide an idle observation for passive retirement.");
                case SlotState.TextServerAbsent:
                    return;
                case SlotState.Malformed:
                    // An explicit but contradictory slot table is not an
                    // unsupported endpoint, and a quiet CPU cannot corroborate it.
                    throw new TextRuntimeStateUnavailableException(
                        "The managed text runtime returned malformed slot processing state; no idle observation was established.");
                case SlotState.Unsupported when probe.ServerResponded:
                    // The server answered but exposes no trustworthy slot table (endpoint disabled,
                    // older/optimised launch profile, router without /slots). PaRuX's own request
                    // leases are the authoritative record of PaRuX-originated work, so absence of
                    // slot data alone is not a reason to refuse. Wait for those leases to drain and
                    // refuse only on positive evidence that something else is generating.
                    if (hasActiveCoreReaders())
                    {
                        observedBusy = true;
                        break;
                    }
                    if (await hasPositiveBusyEvidence(cancellationToken).ConfigureAwait(false))
                    {
                        observedBusy = true;
                        break;
                    }
                    return;
                case SlotState.Unsupported:
                    throw new TextRuntimeStateUnavailableException(
                        "The active managed text runtime does not expose trustworthy slot processing state; refusing to swap it out during media work because an in-flight chat could be truncated.");
                case SlotState.Idle when requirePositiveIdle && hasActiveCoreReaders():
                    observedBusy = true;
                    break;
                case SlotState.Idle:
                    return;
                case SlotState.Busy:
                    observedBusy = true;
                    break;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException(observedBusy
            ? "Timed out waiting for active text-inference slots to drain before media GPU takeover."
            : "Timed out proving text-inference quiescence before media GPU takeover.");
    }

    private static Func<CancellationToken, Task<bool>>? _busyEvidenceOverride;

    internal static IDisposable OverrideBusyEvidenceForTests(Func<CancellationToken, Task<bool>> probe)
    {
        Func<CancellationToken, Task<bool>>? previous = _busyEvidenceOverride;
        _busyEvidenceOverride = probe;
        return new Restore(() => _busyEvidenceOverride = previous);
    }

    /// <summary>
    /// Positive evidence that a text server with no slot table is generating right now: the process
    /// that owns the text port burned at least half a core over a one second window. Unreadable
    /// ownership or CPU is not evidence.
    /// </summary>
    private static async Task<bool> HasPositiveBusyEvidenceAsync(CancellationToken cancellationToken)
    {
        if (_busyEvidenceOverride is { } probe) return await probe(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<int> owners = OperatingSystem.IsWindows()
                ? ManagedListenerOwnership.FindListenerOwners(TextPort).Where(pid => pid > 0).ToList()
                : new List<int>();
            if (owners.Count == 0) return false;
            using var process = System.Diagnostics.Process.GetProcessById(owners[0]);
            TimeSpan before = process.TotalProcessorTime;
            DateTime started = DateTime.UtcNow;
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            process.Refresh();
            double wall = (DateTime.UtcNow - started).TotalSeconds;
            return wall > 0 && (process.TotalProcessorTime - before).TotalSeconds / wall >= 0.5;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    internal static async Task<SlotProbe> ProbeAsync(CancellationToken cancellationToken)
    {
        // llama.cpp --sleep-idle-seconds: a sleeping server has unloaded its model and holds no request. /props reports
        // that without waking it, while /slots wakes it and reloads the model onto the GPU media is about to take. Live on
        // 2026-12-07 that reload took 2.3 s, past the slot probe's 2 s timeout, and Create > Edit was refused.
        if (await IsSleepingAsync(cancellationToken).ConfigureAwait(false))
            return new SlotProbe(SlotState.Idle, 0, 0, ServerResponded: true);

        SlotProbe primary = await ProbeSlotsEndpointAsync(
            ProviderEndpoint + "/slots", TextPort, cancellationToken).ConfigureAwait(false);
        if (primary.State != SlotState.Unsupported) return primary;

        // Router mode has shipped builds where /slots on the router is unavailable even though each
        // model child has the normal server endpoint. PaRuX's own hot-pool catalog tells us when it
        // is legitimate to use router discovery; otherwise an unsupported primary endpoint remains
        // a hard failure rather than being guessed away.
        if (!HotModelPoolCatalog.IsActive) return primary;
        SlotProbe router = await ProbeRouterChildrenAsync(cancellationToken).ConfigureAwait(false);
        return router.State == SlotState.Unsupported
            ? router with { ServerResponded = primary.ServerResponded }
            : router;
    }

    private static async Task<SlotProbe> ProbeRouterChildrenAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using HttpResponseMessage response = await Http.GetAsync(
                ProviderEndpoint + "/v1/models", timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new SlotProbe(SlotState.Unsupported, 0, 0);

            using JsonDocument document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out JsonElement data)
                || data.ValueKind != JsonValueKind.Array)
                return new SlotProbe(SlotState.Unsupported, 0, 0);

            var ports = new HashSet<int>();
            foreach (JsonElement model in data.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object
                    || !model.TryGetProperty("port", out JsonElement portElement)
                    || !portElement.TryGetInt32(out int port)
                    || port is <= 0 or > 65535
                    || port == TextPort)
                    continue;
                ports.Add(port);
            }

            // A PaRuX hot pool is marked active only after a routed child has passed a real
            // completion self-test. No discoverable child port at that point means the router API
            // cannot prove the state required for a safe takeover.
            if (ports.Count == 0)
                return new SlotProbe(SlotState.Unsupported, 0, 0);

            int totalSlots = 0;
            int totalProcessing = 0;
            foreach (int port in ports)
            {
                SlotProbe child = await ProbeSlotsEndpointAsync(
                    "http://127.0.0.1:" + port + "/slots", port, cancellationToken).ConfigureAwait(false);
                if (child.State == SlotState.Malformed)
                    return new SlotProbe(SlotState.Malformed, 0, 0);
                if (child.State is SlotState.Unsupported or SlotState.TextServerAbsent)
                    return new SlotProbe(SlotState.Unsupported, totalSlots, totalProcessing);
                totalSlots += child.Slots;
                totalProcessing += child.Processing;
            }

            return new SlotProbe(
                totalProcessing == 0 ? SlotState.Idle : SlotState.Busy,
                totalSlots,
                totalProcessing);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new SlotProbe(SlotState.Unsupported, 0, 0); }
        catch (HttpRequestException) { return new SlotProbe(SlotState.Unsupported, 0, 0); }
        catch (JsonException) { return new SlotProbe(SlotState.Unsupported, 0, 0); }
    }

    internal static async Task<SlotProbe> ProbeSlotsEndpointAsync(
        string endpoint,
        int port,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<HttpResponseMessage>>? exactRead = null,
        int? expectedParallelSlots = null)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using HttpResponseMessage response = await (exactRead is null
                ? GetSlotsAsync(endpoint, port, timeout.Token) : exactRead("/slots", timeout.Token)).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new SlotProbe(SlotState.Unsupported, 0, 0, ServerResponded: true);

            using JsonDocument document = exactRead is not null
                ? await ReadPassiveObservationJsonAsync(response, timeout.Token).ConfigureAwait(false)
                : JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            SlotProbe parsed = ParseSlots(document.RootElement, requireCanonicalMembers: exactRead is not null,
                expectedParallelSlots: expectedParallelSlots);
            return parsed.State == SlotState.Unsupported ? parsed with { ServerResponded = true } : parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            // A connect attempt to a genuinely closed loopback port does not always fail with an
            // immediate refusal on every machine (network virtualization/VPN/firewall filtering can
            // delay it past this probe's own timeout), so the timeout racing the real refusal is not
            // by itself evidence a live server is unreachable. Fall back to the same OS-level
            // listener-table check the HttpRequestException branch below already trusts.
            return IsLiveListener(port)
                ? new SlotProbe(SlotState.Unsupported, 0, 0)
                : new SlotProbe(SlotState.TextServerAbsent, 0, 0);
        }
        catch (HttpRequestException)
        {
            // A failed HTTP connection is safe evidence of absence only when the OS agrees that no
            // process is listening. Connection reset/overload on a live server is not idleness.
            return IsLiveListener(port)
                ? new SlotProbe(SlotState.Unsupported, 0, 0)
                : new SlotProbe(SlotState.TextServerAbsent, 0, 0);
        }
        catch (PeerAttestationException) when (exactRead is not null)
        {
            return new SlotProbe(SlotState.Unsupported, 0, 0);
        }
        catch (JsonException)
        {
            return new SlotProbe(SlotState.Malformed, 0, 0, ServerResponded: true);
        }
    }

    /// <summary>True only on an explicit <c>"is_sleeping": true</c> from the managed text port's /props. Anything else
    /// (no answer, 401, router without the field, unparsable body) is not evidence and the slot probe decides.</summary>
    private static async Task<bool> IsSleepingAsync(CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<HttpResponseMessage>>? exactRead = null, bool requireUnambiguous = false)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using HttpResponseMessage response = await (exactRead is null
                ? GetSlotsAsync(ProviderEndpoint + "/props", TextPort, timeout.Token) : exactRead("/props", timeout.Token))
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            using JsonDocument document = requireUnambiguous
                ? await ReadPassiveObservationJsonAsync(response, timeout.Token).ConfigureAwait(false)
                : JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (requireUnambiguous)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ReadPassiveSleepObservation(document.RootElement);
            }
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("is_sleeping", out JsonElement sleeping)
                && sleeping.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (TextRuntimeStateUnavailableException) when (requireUnambiguous) { throw; }
        catch { return false; }
    }

    // The automatic check holds a GPU maintenance lease. Even an attested
    // runtime's diagnostic response must not consume unbounded memory or let a
    // complete JSON prefix stand in for the whole observation.
    private const int MaximumPassiveObservationBytes = 512 * 1024;

    private static async Task<JsonDocument> ReadPassiveObservationJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        HttpContent content = response.Content;
        if (response.StatusCode != HttpStatusCode.OK || content.Headers.Contains("Content-Range")
            || response.Headers.NonValidated.Contains("Content-Range"))
            throw Unconfirmed();
        long? declared = content.Headers.ContentLength;
        if (declared > MaximumPassiveObservationBytes) throw Unconfirmed();
        using Stream source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var body = new MemoryStream();
        byte[] scratch = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (true)
            {
                int remaining = MaximumPassiveObservationBytes + 1 - (int)body.Length;
                int read = await source.ReadAsync(scratch.AsMemory(0, Math.Min(8192, remaining)), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (read == 0) break;
                if (read == remaining) throw Unconfirmed();
                if (declared is long length && body.Length + read > length) throw Unconfirmed();
                body.Write(scratch, 0, read);
            }
            if (declared is long expected && body.Length != expected) throw Unconfirmed();
            // The owned runtime emits UTF-8 JSON. Strip an optional UTF-8 BOM,
            // but do not transcode an alternate HTTP charset into passive proof.
            ReadOnlyMemory<byte> bytes = body.GetBuffer().AsMemory(0, (int)body.Length);
            if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
            return JsonDocument.Parse(bytes);
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }

        static TextRuntimeStateUnavailableException Unconfirmed() =>
            new("The managed text runtime response did not establish a bounded complete idle observation.");
    }

    internal static bool ReadPassiveSleepObservation(JsonElement properties)
    {
        if (properties.ValueKind != JsonValueKind.Object) return false;
        bool? sleeping = null;
        foreach (var property in properties.EnumerateObject())
        {
            if (!property.Name.Equals("is_sleeping", StringComparison.OrdinalIgnoreCase)) continue;
            if (!property.NameEquals("is_sleeping") || sleeping.HasValue
                || property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new TextRuntimeStateUnavailableException(
                    "The managed text runtime returned ambiguous sleep state; no idle observation was established.");
            sleeping = property.Value.GetBoolean();
        }
        return sleeping == true;
    }

    /// <summary>GET on a managed runtime endpoint (/slots, /props): keyed when the port has a recorded runtime key.</summary>
    private static async Task<HttpResponseMessage> GetSlotsAsync(string endpoint, int port, CancellationToken token)
    {
        if (port == TextPort && ManagedRuntimeCredentials.TryGetForPort(port, out _))
        {
            try { return await KeyedHttp.GetAsync(endpoint, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or PeerAttestationException)
            {
                // The connection could not be attested to the launched process. Ask once without the key: a keyed runtime
                // answers 401 (state unknown, never idle) and anything else answers as it always did.
            }
        }
        return await Http.GetAsync(endpoint, token).ConfigureAwait(false);
    }

    private const int MaximumObservedSlots = 128;

    internal static SlotProbe ParseSlots(JsonElement root, bool requireCanonicalMembers = false,
        int? expectedParallelSlots = null)
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            return new SlotProbe(SlotState.Unsupported, 0, 0);
        if (root.GetArrayLength() > MaximumObservedSlots ||
            (expectedParallelSlots is int expected && root.GetArrayLength() != expected))
            return Malformed();

        Span<int> seen = stackalloc int[MaximumObservedSlots];
        int slots = 0;
        int processing = 0;
        foreach (JsonElement item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return Malformed();
            int? id = null;
            bool? isProcessing = null;
            foreach (JsonProperty property in item.EnumerateObject())
            {
                if (property.NameEquals("id"))
                {
                    if (id.HasValue || property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out int reported) || reported < 0)
                        return Malformed();
                    id = reported;
                }
                else if (property.NameEquals("is_processing"))
                {
                    if (isProcessing.HasValue || property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Malformed();
                    isProcessing = property.Value.GetBoolean();
                }
                else if (requireCanonicalMembers && (property.Name.Equals("id", StringComparison.OrdinalIgnoreCase)
                    || property.Name.Equals("is_processing", StringComparison.OrdinalIgnoreCase)))
                {
                    // The passive authenticated table must identify the exact
                    // slot and processing state, not hide an alias beside it.
                    return Malformed();
                }
            }

            // A valid quiet row cannot mask an invalid or repeated slot.
            if (id is not int unique || !isProcessing.HasValue || seen[..slots].Contains(unique) ||
                (expectedParallelSlots is int expectedCount && unique >= expectedCount))
                return Malformed();
            seen[slots++] = unique;
            if (isProcessing.Value) processing++;
        }
        return new SlotProbe(processing == 0 ? SlotState.Idle : SlotState.Busy, slots, processing);

        static SlotProbe Malformed() => new(SlotState.Malformed, 0, 0, ServerResponded: true);
    }

    private static Func<int, IReadOnlyList<int>>? _listenerOwnerReader;

    internal static IDisposable OverrideListenerOwnersForTests(Func<int, IReadOnlyList<int>> reader)
    {
        Func<int, IReadOnlyList<int>>? previous = _listenerOwnerReader;
        _listenerOwnerReader = reader;
        return new Restore(() => _listenerOwnerReader = previous);
    }

    private static Func<int, string?>? _processNameReader;
    private static readonly string[] TextRuntimeProcessNames = { "llama-server", "koboldcpp", "vllm", "python", "pythonw" };

    internal static IDisposable OverrideProcessNamesForTests(Func<int, string?> reader)
    {
        Func<int, string?>? previous = _processNameReader;
        _processNameReader = reader;
        return new Restore(() => _processNameReader = previous);
    }

    /// <summary>True only when the owner's process name is readable and is neither this process nor any executable a
    /// managed text runtime runs as (python covers vLLM-style launches). Anything unreadable is treated as possibly ours.</summary>
    private static bool IsKnownForeignProcess(int pid)
    {
        if (pid == Environment.ProcessId) return false;
        string? name;
        try
        {
            if (_processNameReader is { } reader) name = reader(pid);
            else { using var p = System.Diagnostics.Process.GetProcessById(pid); name = p.ProcessName; }
        }
        catch { return false; }
        if (string.IsNullOrWhiteSpace(name)) return false;
        return !TextRuntimeProcessNames.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class Restore : IDisposable
    {
        private readonly Action _restore;
        public Restore(Action restore) => _restore = restore;
        public void Dispose() => _restore();
    }

    /// <summary>
    /// A listener that cannot be reached over HTTP only blocks a swap when a live process owns it.
    /// Windows keeps orphaned listener rows with owning PID 0 after a crashed or killed server; no
    /// process can be serving a request on such a socket, so it is "not ours" and cannot hold an
    /// in-flight chat. Unreadable ownership stays fail-closed (treated as live).
    /// </summary>
    private static bool IsLiveListener(int port)
    {
        try
        {
            IReadOnlyList<int> owners;
            if (_listenerOwnerReader is { } reader) owners = reader(port);
            else if (!OperatingSystem.IsWindows())
                return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);
            else owners = ManagedListenerOwnership.FindListenerOwners(port);
            // A live owner that is provably not a text runtime (another app sitting silently on the preferred port before
            // PaRuX ever launched its runtime there) cannot hold a PaRuX chat: the launcher itself skips such a busy port.
            // Only a readable, known-foreign process name counts as foreign; unreadable identity stays fail-closed.
            return owners.Where(pid => pid > 0).Any(pid => !IsKnownForeignProcess(pid));
        }
        catch
        {
            // Failure to inspect the listener table is not evidence of absence.
            return true;
        }
    }

    internal enum SlotState
    {
        TextServerAbsent,
        Idle,
        Busy,
        Unsupported,
        Malformed
    }

    internal sealed record SlotProbe(SlotState State, int Slots, int Processing, bool ServerResponded = false);
}

/// <summary>
/// The text runtime's slot state could not be proven idle, so a model/GPU swap was refused. Typed so
/// HTTP callers can answer with a structured error instead of an empty 500.
/// </summary>
public sealed class TextRuntimeStateUnavailableException : InvalidOperationException
{
    public const string ErrorCode = "text_runtime_state_unavailable";
    public TextRuntimeStateUnavailableException(string message) : base(message) { }
}
