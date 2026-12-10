using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Point-in-time router reporting only. The launch plan and active catalogue restrict
/// which routes may be named; only the owned router's non-waking status can confirm loaded.</summary>
internal static class OllamaOwnedHotPoolResidency
{
    private const int MaximumReportedRoutes = 32;

    internal static Task<IReadOnlyList<HotModelPoolCatalog.Entry>> ReadAsync(
        LocalAiProcessManager process, TextLaunchBinding router, CancellationToken ct) =>
        ReadObservedAsync(router, router.LaunchedPoolEntries, process.GetVerifiedCurrentRouterLaunchBinding,
            () => LocalAiPaths.TextPort, HotModelPoolCatalog.ReadResidencyRoutes,
            (binding, port) => !process.GamingActive
                && binding.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding)
                && ManagedListenerOwnership.IsStrictlyOwnedBy(port, binding.Identity.ProcessId)
                && ManagedRuntimeCredentials.TryGetForPort(port, out _),
            (binding, port, routes, token) => OllamaOwnedTextResidency.ReadOwnedStatusAsync(
                binding, port, "/models", (stream, deadline) => ReadLoadedRowsAsync(stream, routes, deadline),
                (IReadOnlyList<HotModelPoolCatalog.Entry>)Array.Empty<HotModelPoolCatalog.Entry>(), token), ct);

    internal static async Task<IReadOnlyList<HotModelPoolCatalog.Entry>> ReadObservedAsync<TLaunch>(
        TLaunch router, IReadOnlyList<HotModelPoolCatalog.Entry> launchedRoutes,
        Func<TLaunch?> readRouter, Func<int> readPort, Func<IReadOnlyList<HotModelPoolCatalog.Entry>> readCatalog,
        Func<TLaunch, int, bool> isOwned,
        Func<TLaunch, int, IReadOnlyList<HotModelPoolCatalog.Entry>, CancellationToken,
            Task<IReadOnlyList<HotModelPoolCatalog.Entry>>> readLoaded, CancellationToken ct) where TLaunch : class
    {
        ct.ThrowIfCancellationRequested();
        int port = readPort();
        if (port is < 1 or > 65535 || !ValidRoutes(launchedRoutes) || !IsCurrent()) return [];
        IReadOnlyList<HotModelPoolCatalog.Entry> reported =
            await readLoaded(router, port, launchedRoutes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return IsCurrent() ? reported : [];

        bool SameBinding() => ReferenceEquals(router, readRouter()) && readPort() == port;
        bool IsCurrent() => SameBinding() && isOwned(router, port)
            && SameRoutes(launchedRoutes, readCatalog()) && SameBinding();
    }

    internal static async Task<IReadOnlyList<HotModelPoolCatalog.Entry>> ReadLoadedRowsAsync(
        Stream content, IReadOnlyList<HotModelPoolCatalog.Entry> launchedRoutes, CancellationToken ct)
    {
        if (!ValidRoutes(launchedRoutes)) return [];
        try
        {
            using var bounded = new BoundedReadStream(content, OllamaOwnedTextResidency.MaximumPropsBytes);
            using JsonDocument json = await JsonDocument.ParseAsync(bounded,
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false }, ct).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("data", out JsonElement rows)
                || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaximumReportedRoutes)
                return [];

            var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loaded = new HashSet<string>(StringComparer.Ordinal);
            var approved = launchedRoutes.ToDictionary(entry => entry.Alias, StringComparer.Ordinal);
            foreach (JsonElement row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out JsonElement id)
                    || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 256 } alias
                    || !observed.Add(alias))
                    return [];

                if (!approved.TryGetValue(alias, out HotModelPoolCatalog.Entry? expected)
                    || !row.TryGetProperty("status", out JsonElement status) || status.ValueKind != JsonValueKind.Object
                    || !status.TryGetProperty("value", out JsonElement value) || value.ValueKind != JsonValueKind.String
                    || value.GetString() != "loaded"
                    || !row.TryGetProperty("path", out JsonElement path) || path.ValueKind != JsonValueKind.String
                    || !OllamaOwnedTextResidency.PathsEqual(expected.ModelPath, path.GetString()))
                    continue;
                loaded.Add(alias);
            }
            // Report the exact approved entry, not any path or display metadata supplied by the router.
            return launchedRoutes.Where(entry => loaded.Contains(entry.Alias)).ToArray();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        { return []; }
    }

    private static bool ValidRoutes(IReadOnlyList<HotModelPoolCatalog.Entry> routes) =>
        routes.Count is >= 2 and <= 3
        && routes.All(entry => entry is not null && entry.Alias is { Length: > 0 and <= 256 }
            && !entry.Alias.Any(char.IsControl) && entry.ModelPath is { Length: > 0 and <= 1024 }
            && Path.IsPathFullyQualified(entry.ModelPath))
        && routes.Select(entry => entry.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count() == routes.Count;

    private static bool SameRoutes(IReadOnlyList<HotModelPoolCatalog.Entry> expected,
        IReadOnlyList<HotModelPoolCatalog.Entry> current) =>
        ValidRoutes(current) && expected.Count == current.Count
        && expected.Zip(current).All(pair => pair.First.Alias == pair.Second.Alias
            && OllamaOwnedTextResidency.PathsEqual(pair.First.ModelPath, pair.Second.ModelPath));
}
