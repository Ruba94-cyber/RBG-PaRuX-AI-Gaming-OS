using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeInstallObservationTests
{
    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData(RuntimeInstallJobStore.InterruptedStage)]
    public void A_final_observation_is_returned_to_the_waiting_view(string stage) =>
        Assert.True(RuntimeInstallObservation.IsTerminal(stage));

    [Theory]
    [InlineData("queued")]
    [InlineData("downloading")]
    [InlineData("verifying")]
    [InlineData("extracting")]
    [InlineData("swapping")]
    [InlineData("performance-check")]
    [InlineData("unknown")]
    [InlineData(null)]
    public void A_nonfinal_observation_does_not_end_the_wait(string? stage) =>
        Assert.False(RuntimeInstallObservation.IsTerminal(stage));
}
