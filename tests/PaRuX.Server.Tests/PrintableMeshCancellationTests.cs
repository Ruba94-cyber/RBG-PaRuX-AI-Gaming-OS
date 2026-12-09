using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableMeshCancellationTests
{
    [Theory]
    [InlineData("PartCoverage")]
    [InlineData("Simplification")]
    [InlineData("Serialization")]
    public void Cancellation_at_a_real_build_phase_does_not_return_a_mesh(string phase)
    {
        using var cancellation = new CancellationTokenSource();
        var boundary = Enum.Parse<PrintableStlBuilder.BuildPhase>(phase);
        PrintablePart[] parts = [new("add", "box", 0, 0, 0, 10, 12, 6)];
        bool reached = false;

        Assert.ThrowsAny<OperationCanceledException>(() => PrintableStlBuilder.BuildForTests(parts,
            cancellation.Token, observed =>
            {
                if (observed != boundary) return;
                reached = true;
                cancellation.Cancel();
            }));
        Assert.True(reached);
    }
}
