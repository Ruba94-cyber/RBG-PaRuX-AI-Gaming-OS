using System.Globalization;
using System.Net;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Best available point-in-time status for the recorded single managed llama.cpp process.
/// A router catalogue announces routes, not loaded children, so it is not a residency source.</summary>
internal static class OllamaOwnedTextResidency
{
    internal const int MaximumPropsBytes = 64 * 1024;

    internal sealed record Observation(string ModelPath, int? ContextLength);

    internal static Task<Observation?> ReadAsync(LocalAiProcessManager process, CancellationToken ct) =>
        ReadObservedAsync(process.GetVerifiedCurrentTextLaunchBinding,
            () => LocalAiPaths.TextPort, process.GetActiveTextModelPath,
            (launch, port) => !process.GamingActive && !HotModelPoolCatalog.IsActive
                && launch.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding)
                && ManagedListenerOwnership.IsStrictlyOwnedBy(port, launch.Identity.ProcessId)
                && ManagedRuntimeCredentials.TryGetForPort(port, out _),
            ReadOwnedPropsAsync, ct);

    internal static async Task<Observation?> ReadObservedAsync(
        Func<TextLaunchBinding?> readLaunch, Func<int> readPort, Func<string> readMarker,
        Func<TextLaunchBinding, int, bool> isOwned,
        Func<TextLaunchBinding, int, string, CancellationToken, Task<Observation?>> readAwake, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TextLaunchBinding? launch = readLaunch();
        if (launch?.Descriptor is not { ModelPath.Length: > 0 } descriptor
            || !Path.IsPathFullyQualified(descriptor.ModelPath))
            return null;
        int port = readPort();
        string path = descriptor.ModelPath;
        bool SameBindingAndModel() => ReferenceEquals(launch, readLaunch()) && port == readPort()
            && PathsEqual(path, readMarker());
        bool IsCurrent() => SameBindingAndModel() && isOwned(launch, port) && SameBindingAndModel();
        if (port is < 1 or > 65535 || !IsCurrent()) return null;
        Observation? observed = await readAwake(launch, port, path, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return observed is not null && PathsEqual(path, observed.ModelPath) && IsCurrent() ? observed : null;
    }

    private static Task<Observation?> ReadOwnedPropsAsync(TextLaunchBinding launch, int port, string path, CancellationToken ct) =>
        ReadOwnedStatusAsync<Observation?>(launch, port, "/props",
            (response, stream, token) => ReadPropsResponseAsync(response, stream, path,
                launch.Descriptor?.ModelAlias, token), null, ct);

    internal static Task<T> ReadOwnedStatusAsync<T>(TextLaunchBinding launch, int port, string route,
        Func<Stream, CancellationToken, Task<T>> read, T unavailable, CancellationToken ct) =>
        ReadOwnedStatusAsync(launch, port, route, (_, stream, token) => read(stream, token), unavailable, ct);

    private static async Task<T> ReadOwnedStatusAsync<T>(TextLaunchBinding launch, int port, string route,
        Func<HttpResponseMessage, Stream, CancellationToken, Task<T>> read,
        T unavailable, CancellationToken ct)
    {
        if (route is not ("/props" or "/models")) return unavailable;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        // Unlike /slots, /props is a non-waking observation. Bind the connection itself to
        // this exact process; do not retry without attestation or use an external endpoint.
        using var client = new HttpClient(new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == port && ReferenceEquals(launch, LocalAiProcessManager.ReadTextLaunchBinding())
                ? [launch.Identity] : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false,
            connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy)));
        try
        {
            return await ReadWithinStatusDeadlineAsync(async deadline =>
            {
                using HttpResponseMessage response = await client.GetAsync(
                    "http://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + route,
                    HttpCompletionOption.ResponseHeadersRead, deadline).ConfigureAwait(false);
                deadline.ThrowIfCancellationRequested();
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumPropsBytes)
                    return unavailable;
                using Stream content = await response.Content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
                deadline.ThrowIfCancellationRequested();
                return await read(response, content, deadline).ConfigureAwait(false);
            }, unavailable, ct, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException
            or JsonException or PeerAttestationException) { return unavailable; }
    }

    /// <summary>A cooperative timeout cannot turn a late status read into current residency evidence.</summary>
    internal static async Task<T> ReadWithinStatusDeadlineAsync<T>(Func<CancellationToken, Task<T>> observe,
        T unavailable, CancellationToken caller, CancellationToken deadline)
    {
        caller.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested) return unavailable;
        T result = await observe(deadline).ConfigureAwait(false);
        caller.ThrowIfCancellationRequested();
        return deadline.IsCancellationRequested ? unavailable : result;
    }

    internal static Task<Observation?> ReadPropsResponseAsync(HttpResponseMessage response, Stream content,
        string expectedModelPath, string? expectedAlias, CancellationToken ct)
    {
        bool canReportContext = response.StatusCode == HttpStatusCode.OK
            && !response.Headers.NonValidated.Contains("Content-Range") && !response.Content.Headers.Contains("Content-Range")
            && !response.Content.Headers.Contains("Content-Encoding")
            && response.Content.Headers.ContentType?.MediaType is string mediaType
            && mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);
        long? expectedBytes = null;
        if (response.Content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths))
        {
            string[] values = lengths.ToArray();
            if (values.Length != 1 || !long.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture,
                out long declared) || declared is < 0 or > MaximumPropsBytes)
                canReportContext = false;
            else expectedBytes = declared;
        }
        return ReadAwakePropsAsync(content, expectedModelPath, ct, expectedAlias, canReportContext, expectedBytes);
    }

    internal static async Task<Observation?> ReadAwakePropsAsync(Stream content, string expectedModelPath, CancellationToken ct,
        string? expectedAlias = null, bool canReportContext = false, long? expectedBytes = null)
    {
        try
        {
            using var bounded = new BoundedReadStream(content, MaximumPropsBytes);
            using JsonDocument document = await JsonDocument.ParseAsync(bounded,
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }, ct).ConfigureAwait(false);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("is_sleeping", out JsonElement sleeping) || sleeping.ValueKind != JsonValueKind.False)
                return null;
            bool explicitPath = root.TryGetProperty("model_path", out JsonElement model);
            if (explicitPath && (model.ValueKind != JsonValueKind.String || !PathsEqual(expectedModelPath, model.GetString())))
                return null;

            // /props contains a per-slot n_ctx even with several slots in one single-model
            // process. Never substitute the requested launch value, a sum, or a router row.
            if (!canReportContext || !explicitPath || expectedBytes is long bytes && bytes != bounded.BytesRead
                || HasCaseAlias(root, "is_sleeping") || HasCaseAlias(root, "model_path")
                || HasCaseAlias(root, "model_alias") || HasCaseAlias(root, "default_generation_settings")
                || HasCaseAlias(root, "n_ctx")
                || root.TryGetProperty("model_alias", out JsonElement alias)
                    && (string.IsNullOrEmpty(expectedAlias) || alias.ValueKind != JsonValueKind.String
                        || !StringComparer.Ordinal.Equals(alias.GetString(), expectedAlias))
                || !root.TryGetProperty("default_generation_settings", out JsonElement settings)
                || settings.ValueKind != JsonValueKind.Object || HasCaseAlias(settings, "n_ctx")
                || !settings.TryGetProperty("n_ctx", out JsonElement context) || context.ValueKind != JsonValueKind.Number
                || !context.TryGetInt32(out int perSlot) || perSlot <= 0
                || root.TryGetProperty("n_ctx", out JsonElement direct)
                    && (direct.ValueKind != JsonValueKind.Number || !direct.TryGetInt32(out int directCount)
                        || directCount != perSlot))
                return new(expectedModelPath, null);
            return new(expectedModelPath, perSlot);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        { return null; }
    }

    private static bool HasCaseAlias(JsonElement element, string canonical) =>
        element.EnumerateObject().Any(property => !property.NameEquals(canonical)
            && StringComparer.OrdinalIgnoreCase.Equals(property.Name, canonical));

    internal static bool PathsEqual(string expected, string? observed)
    {
        if (string.IsNullOrWhiteSpace(observed) || !Path.IsPathFullyQualified(observed)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(expected), Path.GetFullPath(observed),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }
}
