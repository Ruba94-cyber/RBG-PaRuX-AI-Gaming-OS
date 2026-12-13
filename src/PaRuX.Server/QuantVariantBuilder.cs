using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// Projects published GGUF sizes and labels into fit candidates. The listing
/// does not identify a shard's tensor contents or prove how a runtime loads it.
/// </summary>
public static class QuantVariantBuilder
{
    public static List<RecommendedModelQuantVariant> FromListing(IEnumerable<GgufSplitSetGrouper.Entry> entries)
    {
        return ModelDownloadPlanner.BuildQuantChoices(entries)
            .Where(c => c.Complete && c.SizeBytes > 0
                && !string.Equals(c.Quantization, GgufFileNaming.UnknownQuantization, StringComparison.OrdinalIgnoreCase))
            .Select(c => new RecommendedModelQuantVariant
            {
                Label = c.Quantization, SetName = c.SetName, TotalBytes = c.SizeBytes
            }).ToList();
    }
}
