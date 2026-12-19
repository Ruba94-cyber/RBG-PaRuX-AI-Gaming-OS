using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateEvaluationJobStoreSnapshotTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(262145, 0)]
    [InlineData(4, 3)]
    [InlineData(2, 4)]
    public void Refuses_outside_limit_shrink_and_growth_of_the_open_observation(int length, int available)
    {
        using var stream = new Fixture(length, available);
        Assert.Throws<InvalidDataException>(() => CandidateEvaluationJobStore.ReadBoundedHistory(stream));
        Assert.Equal(Math.Min(length + 1, available), stream.Position);
    }

    [Fact]
    public void Accepts_the_inclusive_limit_and_retains_BOM_decoding()
    {
        using var limit = new MemoryStream(Enumerable.Repeat((byte)'a', 262144).ToArray());
        Assert.Equal(262144, CandidateEvaluationJobStore.ReadBoundedHistory(limit).Length);
        var encoding = Encoding.Unicode;
        using var withBom = new MemoryStream([.. encoding.GetPreamble(), .. encoding.GetBytes("{\"jobs\":[]}")]);
        Assert.Equal("{\"jobs\":[]}", CandidateEvaluationJobStore.ReadBoundedHistory(withBom));
    }

    private sealed class Fixture(int reportedLength, int available) : MemoryStream(new byte[available])
    {
        public override long Length => reportedLength;
    }
}
