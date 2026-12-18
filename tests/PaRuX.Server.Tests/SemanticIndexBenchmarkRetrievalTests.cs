using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexBenchmarkRetrievalTests
{
    [Theory]
    [InlineData("bench:py/pkg/mod.py: def Plant()", "bench", "py/pkg/mod.py", 1, true)]
    [InlineData("bench:py/pkg/mod.py: def PlantMore()", "bench", "py/pkg/mod.py", 1, false)]
    [InlineData("bench:deep/py/pkg/mod.py: def Plant()", "bench", "deep/py/pkg/mod.py", 1, false)]
    [InlineData("other:py/pkg/mod.py: def Plant()", "other", "py/pkg/mod.py", 1, false)]
    [InlineData("bench:py/pkg/mod.py: def Plant()", "bench", "py/pkg/mod.py", 0, false)]
    [InlineData("bench:py/pkg/mod.py: def Plant()", "bench", "py/pkg/MOD.py", 1, false)]
    public void Precision_requires_exact_rank_path_and_identifier(string text, string alias, string location, int line, bool hit)
    {
        var result = new SemanticIndexSearchResponse { RelevantSymbols = [text], SymbolLocations = [new(0, alias, location, line)] };
        Assert.Equal((hit, hit), SemanticIndexBenchmarkRetrieval.Score(result, "bench", "py/pkg/mod.py", "Plant", 5));
    }

    [Fact]
    public void Missing_or_ambiguous_locations_do_not_shift_the_reported_rank()
    {
        var result = new SemanticIndexSearchResponse
        {
            RelevantSymbols = ["bench:a.py: Plant", "bench:a.py: Plant", "bench:a.py: Plant"],
            SymbolLocations = [new(1, "bench", "a.py", 2), new(1, "bench", "a.py", 4), new(2, "bench", "a.py", 6)]
        };
        Assert.Equal((false, true), SemanticIndexBenchmarkRetrieval.Score(result, "bench", "a.py", "Plant", 3));
        Assert.Equal((false, false), SemanticIndexBenchmarkRetrieval.Score(result, "bench", "a.py", "Plant", 2));
    }
}
