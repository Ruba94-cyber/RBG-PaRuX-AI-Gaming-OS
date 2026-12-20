using PaRuX.Server;
using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Gradient accumulation exists to fit a batch that does not fit. Using it when the batch does fit
/// serialises work the GPU could do at once: measured on an RTX 5080 with the same Unsloth kernels
/// and the same four samples per optimizer step, 1x4 took 49.1 s where 4x1 took 18.5 s.
/// </summary>
public sealed class TrainingBatchShapeTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void A_card_with_room_batches_on_the_gpu_instead_of_accumulating()
    {
        (int microBatch, int accumulation) = TrainingLabService.PlanBatchShape(1024, 16 * Gb);

        Assert.Equal(4, microBatch);
        Assert.Equal(1, accumulation);
    }

    [Fact]
    public void A_small_card_still_accumulates_rather_than_failing_to_fit()
    {
        (int microBatch, int accumulation) = TrainingLabService.PlanBatchShape(1024, 1 * Gb);

        Assert.Equal(1, microBatch);
        Assert.Equal(4, accumulation);
    }

    [Fact]
    public void With_no_gpu_reported_the_conservative_shape_is_kept()
    {
        (int microBatch, int accumulation) = TrainingLabService.PlanBatchShape(1024, 0);

        Assert.Equal(1, microBatch);
        Assert.Equal(4, accumulation);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(1024)]
    [InlineData(4096)]
    [InlineData(32768)]
    public void The_effective_batch_never_changes_whatever_the_hardware(int sequenceLength)
    {
        foreach (long vram in new[] { 0, 1 * Gb, 8 * Gb, 16 * Gb, 48 * Gb })
        {
            (int microBatch, int accumulation) = TrainingLabService.PlanBatchShape(sequenceLength, vram);

            // Tuning for the GPU must change how the samples are grouped, never how many of them
            // land in one optimizer step - otherwise it silently changes the training itself.
            Assert.Equal(4, microBatch * accumulation);
            Assert.InRange(microBatch, 1, 4);
        }
    }

    [Fact]
    public void A_longer_sequence_lowers_the_micro_batch_before_it_runs_out_of_memory()
    {
        (int shortMicro, _) = TrainingLabService.PlanBatchShape(1024, 16 * Gb);
        (int longMicro, _) = TrainingLabService.PlanBatchShape(32768, 16 * Gb);

        Assert.True(longMicro <= shortMicro,
            $"A {32768}-token sequence asked for a larger micro-batch ({longMicro}) than a 1,024-token one ({shortMicro}).");
    }
    [Theory]
    [InlineData(1)]
    [InlineData(1024)]
    [InlineData(2048)]
    [InlineData(32768)]
    public void Worker_thresholds_derive_from_the_current_core_policy_without_rounding_up(int sequenceLength)
    {
        var threshold = TrainingBatchShapePolicy.VisibleVramBatchThresholds(sequenceLength);
        Assert.True(threshold.One < threshold.Two && threshold.Two < threshold.Four);
        Assert.Equal(1, TrainingBatchShapePolicy.Plan(sequenceLength, threshold.One).MicroBatch);
        Assert.Equal(1, TrainingBatchShapePolicy.Plan(sequenceLength, threshold.Two - 1).MicroBatch);
        Assert.Equal(2, TrainingBatchShapePolicy.Plan(sequenceLength, threshold.Two).MicroBatch);
        Assert.Equal(2, TrainingBatchShapePolicy.Plan(sequenceLength, threshold.Four - 1).MicroBatch);
        Assert.Equal(4, TrainingBatchShapePolicy.Plan(sequenceLength, threshold.Four).MicroBatch);
    }
    [Theory]
    [InlineData("[PaRuX GPU batch refusal] cuda_unverified", "visible CUDA device count or capacity")]
    [InlineData("[PaRuX GPU batch refusal] below_minimum", "below the one-sample batch estimate")]
    [InlineData("[PaRuX GPU batch refusal] ddp_common_shape_unavailable", "common data-parallel batch")]
    [InlineData("[PaRuX GPU batch refusal] resume_shape_changed", "checkpoint was not loaded")]
    [InlineData("[PaRuX GPU batch refusal] kto_physical_batch", "KTO four-sample")]
    [InlineData("[PaRuX GPU batch refusal] policy_unverified", "could not verify")]
    [InlineData("[PaRuX GPU batch refusal] cuda_unverified /fixture/private-path", null)]
    [InlineData("RuntimeError: [PaRuX GPU batch refusal] cuda_unverified", null)]
    public void The_worker_reason_is_bounded_and_not_a_raw_traceback(string line, string? text)
    {
        string? refusal = TrainingLabService.ReadWorkerGpuBatchRefusal(line);
        if (text is null) Assert.Null(refusal);
        else Assert.Contains(text, refusal!, StringComparison.Ordinal);
    }
}
