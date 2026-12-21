using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services;

internal sealed record SavedManagedModelOffer(string FileName, string Repository, string Revision, string Sha256,
    string InstalledRevision, string InstalledSha256, long InstalledSizeBytes)
{
    internal DateTimeOffset? DiscoveredUtc { get; init; }
    internal ManagedModelOfferDismissalReview? DismissalReview { get; init; }
}

/// <summary>Read-only projection of saved update offers. Does not confer transport, install or activation authority.</summary>
internal static class SavedManagedModelOffers
{
    internal const int PageSize = 20;
    private const int ModelKind = 3;
    private const int AvailableState = 0;

    internal static IReadOnlyList<SavedManagedModelOffer> Select(
        IEnumerable<JsonElement> rows, IReadOnlyList<ManagedModelInfo> inventory, DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        var identified = new List<SavedManagedModelOffer>();
        foreach (JsonElement row in rows)
        {
            if (!ReadFields(row, "asset state userManaged availableVersion sourceRevision sourceUri expectedSha256 installedVersion dismissalReview", out var fields)
                || !ReadFields(fields.GetValueOrDefault("asset"), "kind assetId variantId", out var asset)
                || !IsNumber(asset, "kind", ModelKind) || !IsNumber(fields, "state", AvailableState)
                || fields.GetValueOrDefault("userManaged").ValueKind != JsonValueKind.False
                || ReadString(asset, "assetId") is not { } repo || !SafeRepo(repo)
                || ReadString(asset, "variantId") is not { } leaf || !SafePart(leaf)
                || !leaf.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                || GgufFileNaming.TryParseSplitPart(leaf, out _)
                || ReadString(fields, "sourceRevision") is not { } revision
                || ModelRevisionIdentity.Normalize(revision) != revision
                || ReadString(fields, "availableVersion") != revision
                || ReadString(fields, "expectedSha256") is not { } digest || !IsCanonicalDigest(digest))
                continue;

            ManagedModelInfo[] found = inventory.Where(model =>
                string.Equals(model.FileName, leaf, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (found is not [var file] || file.FileName != leaf || file.RepoId != repo || file.SizeBytes <= 0
                || file.SplitSet is not null || file.Provenance is not { } pin || pin.RepoId != repo
                || pin.RepoFilePath is not { Length: > 0 and <= 400 } path
                || pin.Revision is not { } installedRevision
                || ModelRevisionIdentity.Normalize(installedRevision) != installedRevision
                || pin.ComputedSha256 is not { } installedDigest || !IsCanonicalDigest(installedDigest)
                || installedDigest == digest || installedRevision == revision
                || !MatchesInstalledBasis(fields.GetValueOrDefault("installedVersion"), installedRevision, installedDigest))
                continue;

            string[] segments = path.Split('/');
            if (segments[^1] != leaf || segments.Any(part => !SafePart(part))) continue;
            string expectedUrl = "https://huggingface.co/" + repo + "/resolve/" + revision + "/"
                + string.Join("/", segments.Select(Uri.EscapeDataString));
            if (ReadString(fields, "sourceUri") != expectedUrl) continue;

            identified.Add(new(leaf, repo, revision, digest, installedRevision, installedDigest, file.SizeBytes)
            {
                DiscoveredUtc = ReadDiscoveryDate(row, now),
                DismissalReview = pin.IntegrityStatus == "verified" && pin.ExpectedSha256 == installedDigest
                    && pin.SizeBytes == file.SizeBytes && pin.FileLastWriteUtc == file.LastWriteTimeUtc
                    && file.LastWriteTimeUtc is { Kind: DateTimeKind.Utc } && file.LastWriteTimeUtc > DateTime.UnixEpoch
                    && fields.GetValueOrDefault("installedVersion").ValueKind == JsonValueKind.String
                    ? ReadDismissalReview(fields.GetValueOrDefault("dismissalReview"), repo, leaf, revision, digest, now)
                    : null
            });
        }
        // Never show a choice for a duplicate file identity, even when the displayed text agrees.
        return identified.GroupBy(offer => offer.FileName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .ToArray();
    }

    internal static IReadOnlyList<SavedManagedModelOffer> Page(
        IReadOnlyList<SavedManagedModelOffer> offers, int number)
    {
        if (number < 0 || offers.Count == 0 || number > (offers.Count - 1) / PageSize)
            return Array.Empty<SavedManagedModelOffer>();
        return offers.Skip(number * PageSize).Take(PageSize).ToArray();
    }

    internal static string DescribeRevisions(SavedManagedModelOffer offer, bool italian)
    {
        string bytes = offer.InstalledSizeBytes.ToString("D", System.Globalization.CultureInfo.InvariantCulture);
        return (italian ? "Installato (inventario salvato): " : "Installed (saved inventory): ")
            + offer.InstalledRevision + " · " + bytes + " bytes\nSHA-256: " + offer.InstalledSha256 + "\n"
            + (italian ? "Revisione proposta (ricerca salvata): " : "Proposed revision (saved discovery): ")
            + offer.Revision + "\nSHA-256: " + offer.Sha256;
    }

    internal static bool IsCurrentDismissal(ManagedModelOfferDismissalReview review, DateTimeOffset now) =>
        review.Scope.ReviewId != Guid.Empty && review.IssuedUtc.Kind == DateTimeKind.Utc
        && review.ExpiresUtc.Kind == DateTimeKind.Utc && review.IssuedUtc > DateTime.UnixEpoch
        && review.ExpiresUtc > review.IssuedUtc && review.ExpiresUtc - review.IssuedUtc <= TimeSpan.FromMinutes(2)
        && now >= review.IssuedUtc && now < review.ExpiresUtc;

    private static ManagedModelOfferDismissalReview? ReadDismissalReview(JsonElement value, string repo, string file,
        string revision, string digest, DateTimeOffset now)
    {
        if (!ReadFields(value, "scope issuedUtc expiresUtc", out var fields)
            || !ReadFields(fields.GetValueOrDefault("scope"), "reviewId repository fileName proposedRevision proposedSha256", out var scope)
            || scope.GetValueOrDefault("reviewId") is not { ValueKind: JsonValueKind.String } id
            || !id.TryGetGuid(out Guid reviewId) || !TryUtc(fields.GetValueOrDefault("issuedUtc"), out DateTime issued)
            || !TryUtc(fields.GetValueOrDefault("expiresUtc"), out DateTime expires)
            || ReadString(scope, "repository") != repo || ReadString(scope, "fileName") != file
            || ReadString(scope, "proposedRevision") != revision || ReadString(scope, "proposedSha256") != digest)
            return null;
        var review = new ManagedModelOfferDismissalReview(new(reviewId, repo, file, revision, digest), issued, expires);
        return IsCurrentDismissal(review, now) ? review : null;

        static bool TryUtc(JsonElement value, out DateTime stamp)
        {
            stamp = default;
            return value is { ValueKind: JsonValueKind.String } && value.GetString() is { Length: >= 20 and <= 33 } text
                && text.EndsWith("Z", StringComparison.Ordinal) && value.TryGetDateTime(out stamp) && stamp.Kind == DateTimeKind.Utc;
        }
    }

    private static DateTimeOffset? ReadDiscoveryDate(JsonElement row, DateTimeOffset now)
    {
        if (!ReadFields(row, "discoveredUtc", out var fields)) return null;
        var date = fields.GetValueOrDefault("discoveredUtc");
        // This is the saved offer inception, not last online availability.
        // UTC must be positively declared; never interpret an offset-free
        // timestamp in the current Windows time zone.
        if (date.ValueKind != JsonValueKind.String
            || date.GetString() is not { Length: >= 20 and <= 33 } stamp
            || !stamp.EndsWith("Z", StringComparison.Ordinal)
            || !date.TryGetDateTimeOffset(out var observed)
            || observed <= DateTimeOffset.UnixEpoch || observed > now)
            return null;
        return observed;
    }

    // Current Core discovery records either the known immutable installed revision
    // or a short fingerprint as its basis. A mismatch is stale advisory evidence,
    // never a reason to synthesize a fresh offer or infer current local bytes.
    private static bool MatchesInstalledBasis(JsonElement observation, string revision, string digest) =>
        observation.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        || observation.ValueKind == JsonValueKind.String
            && (observation.GetString() == revision || observation.GetString() == "artifact:" + digest[..12]);

    private static bool IsCanonicalDigest(string hash) => hash.Length == 64
        && hash.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool SafePart(string part) =>
        part.Length is > 0 and <= 200 && part is not "." and not ".." && part == part.Trim()
        && !part.EndsWith(".", StringComparison.Ordinal)
        && !part.Any(ch => ch is '/' or '\\' or ':' || char.IsControl(ch) || char.IsSurrogate(ch)
            || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format);

    private static bool SafeRepo(string repo)
    {
        string[] pair = repo.Split('/');
        return pair is [var first, var second] && SafePart(first) && SafePart(second)
            && pair.All(part => part.Length <= 100 && part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_'));
    }

    private static bool ReadFields(JsonElement source, string names, out Dictionary<string, JsonElement> fields)
    {
        fields = new(StringComparer.OrdinalIgnoreCase);
        if (source.ValueKind != JsonValueKind.Object) return false;
        string[] known = names.Split(' ');
        foreach (JsonProperty property in source.EnumerateObject())
        {
            string? expected = known.FirstOrDefault(name => string.Equals(name, property.Name, StringComparison.OrdinalIgnoreCase));
            if (expected is not null && (property.Name != expected || !fields.TryAdd(expected, property.Value)))
                return false;
        }
        return true;
    }

    private static string? ReadString(Dictionary<string, JsonElement> fields, string name) =>
        fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool IsNumber(Dictionary<string, JsonElement> fields, string name, int expected) =>
        fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out int actual) && actual == expected;
}
