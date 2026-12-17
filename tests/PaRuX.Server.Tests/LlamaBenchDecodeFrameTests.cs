using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LlamaBenchDecodeFrameTests
{
    private static readonly string Model = Path.GetFullPath(Path.Combine("fixtures", "synthetic-00001-of-00002.gguf"));

    [Fact]
    public void The_native_frame_records_the_exact_decode_repetitions_without_attesting_device_identity()
    {
        ModelBenchmarkMeasurement result = LlamaBenchRunner.ReadDecodeMeasurement(Frame().ToJsonString(), Model);
        Assert.Equal(99.555556, result.TokensPerSecond);
        Assert.Equal(128, result.GeneratedTokens);
        Assert.Equal(3, result.Repetitions);
        Assert.Equal("CUDA", result.Backend);
        Assert.Equal("CUDA | NVIDIA GeForce RTX 5080, AMD Radeon 780M", result.HardwareKey);
    }

    [Theory]
    [InlineData("other-model")]
    [InlineData("basename-only")]
    [InlineData("other-shard")]
    [InlineData("extra-row")]
    [InlineData("prompt-work")]
    [InlineData("other-generation")]
    [InlineData("nonzero-depth")]
    [InlineData("short-durations")]
    [InlineData("short-rates")]
    [InlineData("zero-duration")]
    [InlineData("zero-rate")]
    [InlineData("wrong-sample-rate")]
    [InlineData("wrong-average")]
    [InlineData("no-samples")]
    [InlineData("duplicate-model")]
    [InlineData("case-aliased-count")]
    [InlineData("wrong-backend-type")]
    public void A_mismatched_native_frame_cannot_be_saved_as_this_model_throughput(string mutation)
    {
        JsonArray frame = Frame();
        JsonObject row = frame[0]!.AsObject();
        switch (mutation)
        {
            case "other-model": row["model_filename"] = Path.Combine(Path.GetDirectoryName(Model)!, "other.gguf"); break;
            case "basename-only": row["model_filename"] = Path.GetFileName(Model); break;
            case "other-shard": row["model_filename"] = Model.Replace("00001", "00002", StringComparison.Ordinal); break;
            case "extra-row": frame.Add(row.DeepClone()); break;
            case "prompt-work": row["n_prompt"] = 5; break;
            case "other-generation": row["n_gen"] = 64; break;
            case "nonzero-depth": row["n_depth"] = 16; break;
            case "short-durations": row["samples_ns"]!.AsArray().RemoveAt(0); break;
            case "short-rates": row["samples_ts"]!.AsArray().RemoveAt(0); break;
            case "zero-duration": row["samples_ns"]![0] = 0; break;
            case "zero-rate": row["samples_ts"]![0] = 0; break;
            case "wrong-sample-rate": row["samples_ts"]![0] = 12.5; break;
            case "wrong-average": row["avg_ts"] = 120; break;
            case "no-samples": row.Remove("samples_ns"); break;
            case "case-aliased-count": row["N_GEN"] = 64; break;
            case "wrong-backend-type": row["backends"] = new JsonArray("CUDA"); break;
        }
        string output = frame.ToJsonString();
        if (mutation == "duplicate-model")
            output = output.Insert(2, "\"model_filename\":\"unreviewed.gguf\",");
        InvalidDataException error = Assert.Throws<InvalidDataException>(() => LlamaBenchRunner.ReadDecodeMeasurement(output, Model));
        Assert.Contains("No throughput was saved", error.Message);
        Assert.DoesNotContain(Model, error.Message);
    }

    [Theory]
    [InlineData("ABCDEF12", 5310, "llama-bench-v1:abcdef12:5310")]
    [InlineData("abcdef12", 0, null)]
    [InlineData("abcdef12", null, null)]
    [InlineData("00000000", 5310, null)]
    [InlineData("build/fixture", 5310, null)]
    [InlineData(null, 5310, null)]
    public void Build_labels_are_an_optional_bounded_emitter_observation(string? commit, int? number, string? expected)
    {
        JsonArray frame = Frame();
        if (commit != null) frame[0]!.AsObject()["build_commit"] = commit;
        if (number.HasValue) frame[0]!.AsObject()["build_number"] = number.Value;
        ModelBenchmarkMeasurement result = LlamaBenchRunner.ReadDecodeMeasurement(frame.ToJsonString(), Model);
        Assert.Equal(expected, result.ReportedBenchBuild);
        Assert.Equal(99.555556, result.TokensPerSecond);
    }

    [Theory]
    [InlineData("n_threads", 16)]
    [InlineData("n_batch", 1024)]
    [InlineData("n_ubatch", 256)]
    [InlineData("n_gpu_layers", 0)]
    [InlineData("main_gpu", 1)]
    [InlineData("flash_attn", 0)]
    [InlineData("no_kv_offload", 1)]
    public void Same_build_cannot_share_a_cohort_with_different_reported_settings(string setting, int value)
    {
        JsonArray frame = ConfiguredFrame();
        string? baseline = LlamaBenchRunner.ReadDecodeMeasurement(frame.ToJsonString(), Model).ReportedBenchBuild;
        Assert.Equal("llama-bench-v1:abcdef12:5310:settings-v1:8,2048,512,99,0,1,0", baseline);

        JsonObject row = frame[0]!.AsObject();
        row[setting] = value;
        Assert.NotEqual(baseline, LlamaBenchRunner.ReadDecodeMeasurement(frame.ToJsonString(), Model).ReportedBenchBuild);
        row.Remove(setting);
        Assert.NotEqual(baseline, LlamaBenchRunner.ReadDecodeMeasurement(frame.ToJsonString(), Model).ReportedBenchBuild);
    }

    [Fact]
    public void Equivalent_boolean_and_integer_encodings_share_the_same_reported_settings()
    {
        JsonArray frame = ConfiguredFrame();
        string? baseline = LlamaBenchRunner.ReadDecodeMeasurement(frame.ToJsonString(), Model).ReportedBenchBuild;
        JsonObject row = frame[0]!.AsObject();
        row["flash_attn"] = 1;
        row["no_kv_offload"] = 0;
        Assert.Equal(baseline, LlamaBenchRunner.ReadDecodeMeasurement(frame.ToJsonString(), Model).ReportedBenchBuild);
        row["n_threads"] = "8";
        Assert.Throws<InvalidDataException>(() => LlamaBenchRunner.ReadDecodeMeasurement(frame.ToJsonString(), Model));
    }

    private static JsonArray ConfiguredFrame()
    {
        JsonArray frame = Frame();
        JsonObject row = frame[0]!.AsObject();
        row["build_commit"] = "abcdef12";
        row["build_number"] = 5310;
        row["n_threads"] = 8;
        row["n_batch"] = 2048;
        row["n_ubatch"] = 512;
        row["n_gpu_layers"] = 99;
        row["main_gpu"] = 0;
        row["flash_attn"] = true;
        row["no_kv_offload"] = false;
        return frame;
    }

    private static JsonArray Frame() => new(new JsonObject
    {
        ["model_filename"] = Model,
        ["n_prompt"] = 0, ["n_gen"] = 128, ["n_depth"] = 0,
        ["avg_ts"] = 99.555556,
        ["samples_ns"] = new JsonArray(1_000_000_000, 2_000_000_000, 1_200_000_000),
        ["samples_ts"] = new JsonArray(128, 64, 106.667),
        ["backends"] = "CUDA", ["gpu_info"] = "NVIDIA GeForce RTX 5080, AMD Radeon 780M"
    });
}
