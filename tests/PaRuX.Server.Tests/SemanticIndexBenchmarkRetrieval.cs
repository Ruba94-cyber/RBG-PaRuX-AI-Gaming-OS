using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Tests;

internal static class SemanticIndexBenchmarkRetrieval
{
    internal static (bool At1, bool AtK) Score(SemanticIndexSearchResponse response, string alias,
        string file, string symbol, int topK)
    {
        if (topK < 1 || string.IsNullOrEmpty(symbol)) return default;
        string expectedPath = file.Replace('\\', '/');
        var locations = response.SymbolLocations.ToLookup(location => location.Rank);
        for (int rank = 0; rank < Math.Min(topK, response.RelevantSymbols.Count); rank++)
        {
            var atRank = locations[rank];
            if (atRank.Count() != 1) continue;
            var location = atRank.Single();
            if (location.RepositoryAlias != alias || location.LineNumber < 1 ||
                location.RelativePath.Replace('\\', '/') != expectedPath) continue;
            string result = response.RelevantSymbols[rank];
            string prefix = alias + ":" + location.RelativePath + ": ";
            if (!result.StartsWith(prefix, StringComparison.Ordinal)) continue;
            // Do not mistake a matching substring in a different identifier (or its path) for a hit.
            if (Regex.IsMatch(result[prefix.Length..], @"(?<!\w)" + Regex.Escape(symbol) + @"(?!\w)",
                    RegexOptions.CultureInvariant))
                return (rank == 0, true);
        }
        return default;
    }
}
