using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LlamaPerformanceTrialFrameTests
{
    private static readonly string Model = Path.GetFullPath("test-model.gguf");

    [Theory]
    [InlineData(1024, 2, false)]
    [InlineData(1024, 2, true)]
    [InlineData(32768, 1, false)]
    [InlineData(32768, 1, true)]
    public void ReadsExactlyOnePromptAndOneDecodeEvenWhenOrderReverses(int promptTokens, int repetitions, bool reverse)
    {
        JsonObject prompt = Row(promptTokens, 0, repetitions);
        JsonObject decode = Row(0, 128, repetitions);
        var result = Read(new JsonArray(reverse ? decode : prompt, reverse ? prompt : decode),
            promptTokens, repetitions);
        Assert.Equal(promptTokens * (repetitions == 1 ? 1.0 : 0.75), result.PromptTokensPerSecond);
        Assert.Equal(repetitions == 1 ? 128.0 : 96.0, result.DecodeTokensPerSecond);
        Assert.Equal("CUDA", result.Backend);
        Assert.Equal("CUDA | Example adapter | runtime=fixture", result.HardwareKey);
    }

    [Theory]
    [InlineData("prompt-workload")]
    [InlineData("decode-workload")]
    [InlineData("different-model")]
    [InlineData("relative-model")]
    [InlineData("duplicate-prompt")]
    [InlineData("duplicate-decode")]
    [InlineData("duplicate-field")]
    [InlineData("depth")]
    [InlineData("missing-count")]
    [InlineData("backend")]
    [InlineData("gpu")]
    [InlineData("layers")]
    [InlineData("duration")]
    [InlineData("missing-duration")]
    [InlineData("reported-rate")]
    [InlineData("wrong-repetitions")]
    [InlineData("mean")]
    public void RefusesEvidenceThatCannotRepresentTheRequestedPair(string issue)
    {
        JsonObject prompt = Row(1024, 0, 2);
        JsonObject decode = Row(0, 128, 2);
        JsonArray rows = new(prompt, decode);
        switch (issue)
        {
            case "prompt-workload": prompt["n_prompt"] = 512; break;
            case "decode-workload": decode["n_gen"] = 64; break;
            case "different-model": decode["model_filename"] = Path.GetFullPath("different.gguf"); break;
            case "relative-model": decode["model_filename"] = "test-model.gguf"; break;
            case "duplicate-prompt": rows.Add(prompt.DeepClone()); break;
            case "duplicate-decode": rows.Add(decode.DeepClone()); break;
            case "duplicate-field": decode["N_GEN"] = 64; break;
            case "depth": decode["n_depth"] = 32; break;
            case "missing-count": decode.Remove("n_prompt"); break;
            case "backend": prompt["backends"] = "Vulkan"; break;
            case "gpu": decode["gpu_info"] = "Different adapter"; break;
            case "layers": decode["n_gpu_layers"] = 0; break;
            case "duration": decode["samples_ns"]![1] = 0; break;
            case "missing-duration": decode.Remove("samples_ns"); break;
            case "reported-rate": decode["samples_ts"]![1] = 100; break;
            case "wrong-repetitions": decode["samples_ts"] = JsonSerializer.SerializeToNode(new[] { 128.0 }); break;
            case "mean": prompt["avg_ts"] = 15000; break;
        }

        Assert.Throws<InvalidDataException>(() => Read(rows, 1024, 2));
    }

    private static LlamaPerformanceProbeMeasurement Read(JsonArray rows, int tokens, int repetitions) =>
        LlamaPerformanceProbe.ReadMeasurement(rows.ToJsonString(), Model, tokens, repetitions, "fixture");

    private static JsonObject Row(int prompt, int decode, int repetitions)
    {
        int tokens = prompt + decode;
        long[] durations = repetitions == 1 ? [1_000_000_000] : [1_000_000_000, 2_000_000_000];
        double[] rates = repetitions == 1 ? [tokens] : [tokens, tokens * 0.5];
        return new JsonObject
        {
            ["model_filename"] = Model, ["n_prompt"] = prompt, ["n_gen"] = decode,
            ["backends"] = "CUDA", ["gpu_info"] = "Example adapter", ["n_gpu_layers"] = -1,
            ["n_depth"] = 0, ["avg_ts"] = rates.Average(), ["samples_ns"] = JsonSerializer.SerializeToNode(durations),
            ["samples_ts"] = JsonSerializer.SerializeToNode(rates)
        };
    }
}
