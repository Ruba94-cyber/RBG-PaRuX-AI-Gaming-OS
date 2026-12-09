using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComfyCalibrationVramObservationTests
{
    private const string Adapter = "GPU-01234567-89ab-cdef-0123-456789abcdef";
    private const string Other = "GPU-fedcba98-89ab-cdef-0123-456789abcdef";
    private const long MiB = 1024 * 1024;

    [Fact]
    public void Stable_single_adapter_supplies_diagnostic_delta_above_the_idle_floor()
    {
        var observation = new ComfyCalibrationVramObservation();
        observation.ObserveInventory(Adapter + ", 104\r\n", final: false);
        observation.AddSample(Adapter + ", 100", false);
        Assert.Null(observation.PeakDeltaBytes);
        observation.AddSample(Adapter + ", 720", true);
        observation.AddSample(Adapter + ", 650", true);
        Assert.Null(observation.PeakDeltaBytes);
        observation.ObserveInventory(Adapter + ", 840", final: true);
        Assert.Equal(620 * MiB, observation.PeakDeltaBytes);
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("duplicate")]
    [InlineData("replacement")]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("overflow")]
    public void Ambiguity_invalidates_the_whole_observation_without_reusing_a_previous_peak(string defect)
    {
        var observation = new ComfyCalibrationVramObservation();
        observation.ObserveInventory(Adapter + ", 104", final: false);
        observation.AddSample(Adapter + ", 100", false);
        observation.AddSample(Adapter + ", 720", true);
        Assert.Null(observation.PeakDeltaBytes);
        observation.ObserveInventory(defect switch
        {
            "multiple" => Adapter + ", 105\r\n" + Other + ", 500",
            "duplicate" => Adapter + ", 100\n" + Adapter + ", 500",
            "replacement" => Other + ", 500",
            "missing" => null,
            "unknown" => Adapter + ", [N/A]",
            _ => Adapter + ", 9223372036854775807"
        }, final: true);
        observation.AddSample(Adapter + ", 710", true);
        observation.ObserveInventory(Adapter + ", 710", final: true);
        Assert.Null(observation.PeakDeltaBytes);
    }

    [Fact]
    public void Readings_started_without_an_idle_baseline_do_not_claim_zero()
    {
        var observation = new ComfyCalibrationVramObservation();
        observation.ObserveInventory(Adapter + ", 104", final: false);
        observation.AddSample(Adapter + ", 100", true);
        observation.ObserveInventory(Adapter + ", 100", final: true);
        Assert.Null(observation.PeakDeltaBytes);
    }

    [Fact]
    public void A_true_zero_is_distinct_from_missing_telemetry()
    {
        var observation = new ComfyCalibrationVramObservation();
        observation.ObserveInventory(Adapter + ", 104", final: false);
        observation.AddSample(Adapter + ", 104", false);
        observation.AddSample(Adapter + ", 100", true);
        observation.ObserveInventory(Adapter + ", 100", final: true);
        Assert.Equal(0L, observation.PeakDeltaBytes);
    }

    [Fact]
    public void A_different_adapter_in_the_continuous_stream_invalidates_matching_endpoint_snapshots()
    {
        var observation = new ComfyCalibrationVramObservation();
        observation.ObserveInventory(Adapter + ", 100", final: false);
        observation.AddSample(Adapter + ", 100", false);
        observation.AddSample(Other + ", 700", true);
        observation.AddSample(Adapter + ", 700", true);
        observation.ObserveInventory(Adapter + ", 700", final: true);
        Assert.Null(observation.PeakDeltaBytes);
    }
}
