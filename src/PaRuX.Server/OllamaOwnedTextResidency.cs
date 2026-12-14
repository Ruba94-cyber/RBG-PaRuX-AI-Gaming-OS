using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Best available point-in-time status for the recorded single managed llama.cpp process.
/// A router catalogue announces routes, not loaded children, so it is not a residency source.</summary>
internal static class OllamaOwnedTextResidency
{
    internal const int MaximumPropsBytes = 64 * 1024;

    internal static Task<string?> ReadAsync(LocalAiProcessManager process, CancellationToken ct) =>
        ReadObservedAsync(process.GetVerifiedCurrentTextLaunchBinding,
            () => LocalAiPaths.TextPort, process.GetActiveTextModelPath,
            (launch, port) => !process.GamingActive && !HotModelPoolCatalog.IsActive
                && launch.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding)
                && ManagedListenerOwnership.IsStrictlyOwnedBy(port, launch.Identity.ProcessId)
                && ManagedRuntimeCredentials.TryGetForPort(port, out _),
            ReadOwnedPropsAsync, ct);

    internal static async Task<string?> ReadObservedAsync(
        Func<TextLaunchBinding?> readLaunch, Func<int> readPort, Func<string> readMarker,
        Func<TextLaunchBinding, int, bool> isOwned,
        Func<TextLaunchBinding, int, string, CancellationToken, Task<bool>> readAwake, CancellationToken ct)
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
        if (!await readAwake(launch, port, path, ct).ConfigureAwait(false)) return null;
        ct.ThrowIfCancellationRequested();
        return IsCurrent() ? path : null;
    }

    private static Task<bool> ReadOwnedPropsAsync(TextLaunchBinding launch, int port, string path, CancellationToken ct) =>
        ReadOwnedStatusAsync(launch, port, "/props",
            (stream, token) => ReadAwakePropsAsync(stream, path, token), false, ct);

    internal static async Task<T> ReadOwnedStatusAsync<T>(TextLaunchBinding launch, int port, string route,
        Func<Stream, CancellationToken, Task<T>> read, T unavailable, CancellationToken ct)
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
                return await read(content, deadline).ConfigureAwait(false);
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

    internal static async Task<bool> ReadAwakePropsAsync(Stream content, string expectedModelPath, CancellationToken ct)
    {
        try
        {
            using var bounded = new BoundedReadStream(content, MaximumPropsBytes);
            using JsonDocument document = await JsonDocument.ParseAsync(bounded,
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }, ct).ConfigureAwait(false);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("is_sleeping", out JsonElement sleeping) || sleeping.ValueKind != JsonValueKind.False)
                return false;
            return !root.TryGetProperty("model_path", out JsonElement model)
                || model.ValueKind == JsonValueKind.String && PathsEqual(expectedModelPath, model.GetString());
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        { return false; }
    }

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
