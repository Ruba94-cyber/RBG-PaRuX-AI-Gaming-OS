using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Ephemeral UI witness, separate from the durable private install-plan receipt.</summary>
internal sealed class ManagedModelOfferDismissalService(ManagedAiUpdateStore updates, TimeProvider? clock = null)
{
    internal static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private const int MaximumPending = 128;
    private const int MaximumPerView = 64;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _pending = [];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private sealed record Entry(ManagedModelOfferDismissalReview Review, long IssuedTimestamp, ManagedAiUpdateRecord Snapshot);

    internal IReadOnlyList<JsonObject> ReviewList(IReadOnlyList<ManagedAiUpdateRecord> rows)
    {
        var views = rows.Select(row => JsonSerializer.SerializeToNode(row, Wire)!.AsObject()).ToArray();
        var identities = rows.ToLookup(row => row.Asset.StableKey, StringComparer.OrdinalIgnoreCase);
        int issued = 0;
        lock (_gate)
        {
            long timestamp = _clock.GetTimestamp();
            DateTime now = _clock.GetUtcNow().UtcDateTime;
            foreach (Guid expired in _pending.Where(row => !CanUse(row.Value, now, timestamp)).Select(row => row.Key).ToArray())
                _pending.Remove(expired);
            if (now > DateTime.MaxValue - ReviewLifetime) return views;

            for (int i = 0; i < rows.Count && issued < MaximumPerView; i++)
            {
                ManagedAiUpdateRecord row = rows[i];
                if (!CanReview(row) || identities[row.Asset.StableKey].Take(2).Count() != 1) continue;
                if (_pending.Count >= MaximumPending)
                    _pending.Remove(_pending.MinBy(row => row.Value.Review.IssuedUtc).Key);
                var scope = new ManagedModelOfferDismissal(Guid.NewGuid(), row.Asset.AssetId, row.Asset.VariantId!,
                    row.SourceRevision!, row.ExpectedSha256!);
                var review = new ManagedModelOfferDismissalReview(scope, now, now + ReviewLifetime);
                // Keep our own immutable comparison basis, never a caller-visible DTO
                // or an object that another discovery/status consumer could update.
                _pending.Add(scope.ReviewId, new(review, timestamp, new()
                {
                    Asset = row.Asset, State = row.State, UserManaged = row.UserManaged,
                    InstalledVersion = row.InstalledVersion, AvailableVersion = row.AvailableVersion,
                    SourceRevision = row.SourceRevision, SourceUri = row.SourceUri, ExpectedSha256 = row.ExpectedSha256,
                    ModelPlanReceipt = row.ModelPlanReceipt
                }));
                views[i]["dismissalReview"] = JsonSerializer.SerializeToNode(review, Wire);
                issued++;
            }
        }
        return views;
    }

    internal static async Task<ManagedModelOfferDismissal?> ReadRequestAsync(Stream body, CancellationToken ct)
    {
        using var bounded = new BoundedReadStream(body, 4096);
        try { return await JsonSerializer.DeserializeAsync<ManagedModelOfferDismissal>(bounded, RequestWire, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
    }

    private static readonly JsonSerializerOptions RequestWire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3
    };

    internal ManagedModelOfferDismissalReceipt? Dismiss(ManagedModelOfferDismissal scope, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return null;
        Entry entry;
        lock (_gate)
        {
            if (scope.ReviewId == Guid.Empty || !_pending.TryGetValue(scope.ReviewId, out Entry? found)
                || found.Review.Scope != scope) return null;
            _pending.Remove(scope.ReviewId);
            entry = found;
        }

        // Expiry is rechecked inside the store gate, adjacent to the compare-and-set.
        return updates.DismissExactAvailableModelPlan(entry.Snapshot,
            () => !ct.IsCancellationRequested && CanUse(entry, _clock.GetUtcNow().UtcDateTime, _clock.GetTimestamp()))
            ? new(scope, "dismissed") : null;
    }

    private bool CanUse(Entry entry, DateTime now, long timestamp)
    {
        if (now < entry.Review.IssuedUtc || now >= entry.Review.ExpiresUtc) return false;
        // The wire dates remain useful to clients but a corrected or frozen wall
        // clock must never extend the process-local authority of a review.
        TimeSpan elapsed = _clock.GetElapsedTime(entry.IssuedTimestamp, timestamp);
        return elapsed >= TimeSpan.Zero && elapsed < ReviewLifetime;
    }

    private static bool CanReview(ManagedAiUpdateRecord row)
    {
        if (row is not { Asset.Kind: ManagedAiAssetKind.Model, Asset.EngineId: null,
                Asset.VariantId: { } file, State: ManagedAiUpdateState.Available,
                UserManaged: false, ModelPlanReceipt: { } generation, SourceRevision: { } revision,
                ExpectedSha256: { Length: 64 } digest, SourceUri: { } source, InstalledVersion: { } installed }
            || generation == Guid.Empty || !GgufFileNaming.IsSinglePrimaryTextWeight(file)
            || !ModelDiscoveryIdentity.IsSafeRepoId(row.Asset.AssetId)
            || ModelRevisionIdentity.Normalize(revision) != revision || row.AvailableVersion != revision
            || !digest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            || installed == revision || (ModelRevisionIdentity.Normalize(installed) != installed
                && !(installed.Length == 21 && installed.StartsWith("artifact:", StringComparison.Ordinal)
                    && installed[9..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))))
            return false;

        string prefix = $"https://huggingface.co/{row.Asset.AssetId}/resolve/{revision}/";
        if (!source.StartsWith(prefix, StringComparison.Ordinal) || source.Length > 1024) return false;
        string decoded = string.Join('/', source[prefix.Length..].Split('/').Select(Uri.UnescapeDataString));
        return ModelDiscoveryIdentity.IsSafeRepoFilePath(decoded) && decoded.Split('/')[^1] == file
            && source == ModelDiscoveryIdentity.PinnedUrl(row.Asset.AssetId, revision, decoded);
    }
}
