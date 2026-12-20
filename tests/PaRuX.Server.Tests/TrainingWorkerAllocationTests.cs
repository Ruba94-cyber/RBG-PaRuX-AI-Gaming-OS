using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingWorkerAllocationTests
{
    internal const string Observation = "1234567890abcdef1234567890abcdef";
    internal const string Prefix = "[PaRuX CUDA allocation] ";

    [Fact]
    public void Reads_only_exact_current_worker_finite_allocation()
    {
        Assert.Equal((19, 1.5, 0.125), TrainingLabService.ReadWorkerAllocation(
            Prefix + Observation + " 19 1572864 0.125", Observation));
        Assert.Equal((20, 0d, 0d), TrainingLabService.ReadWorkerAllocation(
            Prefix + Observation + " 20 0 0", Observation));
    }

    [Theory]
    [InlineData(" 19 -1 0.125")]
    [InlineData(" 19 9223372036854775808 0.125")]
    [InlineData(" 19 1.5 0.125")]
    [InlineData(" 19 1 NaN")]
    [InlineData(" 19 1 Infinity")]
    [InlineData(" 19 1 1e309")]
    [InlineData(" 0 1 0.125")]
    [InlineData(" 19 1 0.125 junk")]
    [InlineData(" 19  1 0.125")]
    public void Rejects_ambiguous_malformed_or_unbounded_fields(string suffix) =>
        Assert.Null(TrainingLabService.ReadWorkerAllocation(Prefix + Observation + suffix, Observation));

    [Fact]
    public void Rejects_wrong_or_unobserved_worker()
    {
        string line = Prefix + Observation + " 19 1572864 0.125";
        Assert.Null(TrainingLabService.ReadWorkerAllocation(line, null));
        Assert.Null(TrainingLabService.ReadWorkerAllocation(line, new string('a', 32)));
        Assert.Null(TrainingLabService.ReadWorkerAllocation("unexpected " + line, Observation));
    }
}
