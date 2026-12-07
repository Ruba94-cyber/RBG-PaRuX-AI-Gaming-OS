using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// Turns a repository's real file listing (single files and split sets) into the quantisation variants the advisor can choose
/// between for a given PC. Facts only: sizes, labels, and a block that does not change with the quantisation (a table the
/// runtime reads from disk). It works for any repository, so no model needs a hand-written list.
/// </summary>
public static class QuantVariantBuilder
{
    private const long MinOnDemandBlock = 512L * 1024 * 1024;

    public static List<RecommendedModelQuantVariant> FromListing(IEnumerable<GgufSplitSetGrouper.Entry> entries)
    {
        List<ModelQuantChoice> choices = ModelDownloadPlanner.BuildQuantChoices(entries)
            .Where(c => c.Complete && c.SizeBytes > 0
                && !string.Equals(c.Quantization, GgufFileNaming.UnknownQuantization, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // A part byte-identical (same SHA-256) in three or more sets is a quantisation-independent table, not weights.
        var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (ModelQuantChoice c in choices)
            foreach (string hash in c.PartSha256.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h!).Distinct(StringComparer.OrdinalIgnoreCase))
                occurrences[hash] = occurrences.TryGetValue(hash, out int n) ? n + 1 : 1;

        var result = new List<RecommendedModelQuantVariant>(choices.Count);
        foreach (ModelQuantChoice c in choices)
        {
            long onDemand = 0;
            if (c.IsSplit && c.PartSha256.Count == c.PartSizeBytes.Count)
                for (int i = 0; i < c.PartSha256.Count; i++)
                    if (c.PartSha256[i] is { Length: > 0 } hash && occurrences.TryGetValue(hash, out int count) && count >= 3
                        && c.PartSizeBytes[i] >= MinOnDemandBlock)
                        onDemand += c.PartSizeBytes[i];
            result.Add(new RecommendedModelQuantVariant
            {
                Label = c.Quantization, SetName = c.SetName, TotalBytes = c.SizeBytes, OnDemandBytes = onDemand
            });
        }
        return result;
    }
}
