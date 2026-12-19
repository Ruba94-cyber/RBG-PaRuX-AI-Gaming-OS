using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateQualityModelListingTests
{
    [Theory]
    [InlineData("""{"data":[{"id":"other"},{"id":"expected"}]}""", true)]
    [InlineData("""{"data":[{"id":"EXPECTED"}]}""", false)]
    [InlineData("""{"data":[{"id":"expected"},{"id":"expected"}]}""", false)]
    [InlineData("""{"data":[{"id":"other","id":"expected"}]}""", false)]
    [InlineData("""{"data":[{"Id":"other","id":"expected"}]}""", false)]
    [InlineData("""{"data":[{"id":"expected"}],"Data":[]}""", false)]
    [InlineData("""{"error":{"message":"unavailable"},"data":[{"id":"expected"}]}""", false)]
    [InlineData("""{"data":[null,{"id":"expected"}]}""", false)]
    public void Readiness_requires_unambiguous_served_alias(string response, bool expected) =>
        Assert.Equal(expected, LlamaTextQualitySession.ModelListingIdentifiesAlias(Encoding.UTF8.GetBytes(response), "expected"));
}
