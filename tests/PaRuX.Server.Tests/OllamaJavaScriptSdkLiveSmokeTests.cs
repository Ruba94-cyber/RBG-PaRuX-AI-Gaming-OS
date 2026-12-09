using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

/// <summary>Actual socket and pinned JavaScript client with a verified test-only upstream.
/// The active client abort does not attest immediate release of native runtime work.</summary>
public sealed class OllamaJavaScriptSdkLiveSmokeTests(ITestOutputHelper output)
{
    private const string NodeVariable = "PARUX_OLLAMA_SMOKE_NODE";
    private const string ToolDirectoryVariable = "PARUX_OLLAMA_SMOKE_JS_TOOL_DIR";

    public sealed class LiveSdkFactAttribute : FactAttribute
    {
        public LiveSdkFactAttribute()
        {
            if (new[] { NodeVariable, ToolDirectoryVariable, RuntimeTokenCounterLiveSmokeTests.PortVariable,
                    RuntimeTokenCounterLiveSmokeTests.KeyFileVariable }.Any(name =>
                    string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))))
                Skip = "NOT RUN: requires an explicitly prepared pinned JavaScript SDK tool and an authenticated loopback llama fixture.";
        }
    }

    [LiveSdkFact]
    public async Task PinnedJavaScriptClientCompletesAndAbortsARealLocalStream()
    {
        string node = Environment.GetEnvironmentVariable(NodeVariable)!;
        string tool = Environment.GetEnvironmentVariable(ToolDirectoryVariable)!;
        Assert.True(Path.IsPathFullyQualified(node) && File.Exists(node) && Path.IsPathFullyQualified(tool));

        // The probe may be prepared in a disposable npm directory. Refuse an
        // edited verifier or lockfile even when that directory otherwise looks usable.
        foreach (string file in new[] { "verify.mjs", "package.json", "package-lock.json" })
        {
            string tracked = OllamaPythonSdkLiveSmokeTests.FindTrackedTool("tools/validation-runs/ollama-js-client/" + file);
            byte[] expected = ReadBounded(tracked), observed = ReadBounded(Path.Combine(tool, file));
            Assert.True(expected.AsSpan().SequenceEqual(observed), "The SDK verifier or package metadata differs from the tracked version.");
        }
        await OllamaPythonSdkLiveSmokeTests.ExerciseExternalProbeAsync(node,
            address => [Path.Combine(tool, "verify.mjs"), "--host", address, "--live-chat"],
            "ollama-js@0.6.4", ["list_models", "running_models", "show_completion_model", "whitespace_model", "unknown_model",
                "owner_scope_rejected", "complete_stream", "client_cancels_stream"], output);
    }

    private static byte[] ReadBounded(string path)
    {
        const int limit = 128 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = new byte[limit + 1];
        int length = stream.ReadAtLeast(bytes, bytes.Length, false);
        if (length is 0 or > limit) throw new InvalidDataException("Invalid SDK acceptance metadata size.");
        return bytes.AsSpan(0, length).ToArray();
    }
}
