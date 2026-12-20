using System.Text;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeArchitectureSupportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-arch-" + Guid.NewGuid().ToString("N"));

    public RuntimeArchitectureSupportTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private string WriteBinary(string name, string content, int padBefore = 70_000, int padAfter = 100)
    {
        string path = Path.Combine(_dir, name);
        using var stream = File.Create(path);
        stream.Write(new byte[padBefore]);
        stream.Write(Encoding.ASCII.GetBytes(content));
        stream.Write(new byte[padAfter]);
        return path;
    }

    [Fact]
    public void A_listed_architecture_is_found_in_the_runtime_library()
    {
        WriteBinary("llama.dll", "\0qwen3moe\0qwen4exp\0gemma4\0");
        Assert.Equal(RuntimeArchitectureSupport.Listed, LlamaRuntimeArchitectureSupport.Check(_dir, "qwen4exp"));
        Assert.Equal(RuntimeArchitectureSupport.Listed, LlamaRuntimeArchitectureSupport.Check(_dir, "  QWEN4EXP "));
    }

    [Fact]
    public void An_absent_architecture_is_a_refusal_not_a_guess()
    {
        WriteBinary("llama.dll", "\0qwen3moe\0gemma4\0");
        Assert.Equal(RuntimeArchitectureSupport.NotListed, LlamaRuntimeArchitectureSupport.Check(_dir, "qwen4exp"));
    }

    [Theory]
    [InlineData(false, RuntimeArchitectureSupport.NotListed)]
    [InlineData(true, RuntimeArchitectureSupport.Listed)]
    public void A_temporarily_unreadable_binary_does_not_prove_absence_or_poison_the_retry(
        bool contains, RuntimeArchitectureSupport expected)
    {
        WriteBinary("llama-base.dll", "\0another-family\0");
        string path = WriteBinary("llama-addon.dll", contains ? "\0fixturearch\0" : "\0other-family\0");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(RuntimeArchitectureSupport.Unknown, LlamaRuntimeArchitectureSupport.Check(_dir, "fixturearch"));
            ModelRuntimeAssessment assessment = ModelRuntimeRequirements.Evaluate(
                "fixture/model", "fixturearch", "b11827", ComponentOwnership.PARUX_MANAGED, _dir);
            Assert.Equal(RuntimeRequirementVerdict.NotApplicable, assessment.Verdict);
            Assert.False(assessment.CanProposeManagedUpdate);
        }
        Assert.Equal(expected, LlamaRuntimeArchitectureSupport.Check(_dir, "fixturearch"));
    }

    [Fact]
    public void A_positive_observation_is_not_erased_by_another_unreadable_binary()
    {
        string blocked = WriteBinary("llama-addon.dll", "\0unknown\0");
        WriteBinary("llama-base.dll", "\0fixturearch\0");
        using var locked = new FileStream(blocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(RuntimeArchitectureSupport.Listed, LlamaRuntimeArchitectureSupport.Check(_dir, "fixturearch"));
    }

    [Fact]
    public void A_name_that_is_only_part_of_a_longer_name_does_not_count()
    {
        WriteBinary("llama.dll", "\0qwen4expanded\0my-qwen4\0");
        Assert.Equal(RuntimeArchitectureSupport.NotListed, LlamaRuntimeArchitectureSupport.Check(_dir, "qwen4"));
        Assert.Equal(RuntimeArchitectureSupport.NotListed, LlamaRuntimeArchitectureSupport.Check(_dir, "qwen4exp"));
    }

    [Fact]
    public void A_name_straddling_two_read_chunks_is_still_found()
    {
        // The reader works in 4 MiB chunks; put the name across that boundary.
        WriteBinary("llama.dll", "qwen4exp", padBefore: 4 * 1024 * 1024 - 3, padAfter: 2048);
        Assert.Equal(RuntimeArchitectureSupport.Listed, LlamaRuntimeArchitectureSupport.Check(_dir, "qwen4exp"));
    }

    [Theory]
    [InlineData(null, "qwen4exp")]
    [InlineData("", "qwen4exp")]
    [InlineData("C:\\definitely\\missing\\folder", "qwen4exp")]
    public void Without_a_runtime_folder_the_answer_is_unknown(string? folder, string arch) =>
        Assert.Equal(RuntimeArchitectureSupport.Unknown, LlamaRuntimeArchitectureSupport.Check(folder, arch));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../../etc")]
    [InlineData("a b")]
    [InlineData("x")]
    public void An_unusable_architecture_name_is_unknown_never_a_verdict(string? arch)
    {
        WriteBinary("llama.dll", "\0qwen4exp\0");
        Assert.Equal(RuntimeArchitectureSupport.Unknown, LlamaRuntimeArchitectureSupport.Check(_dir, arch));
    }

    [Fact]
    public void An_empty_runtime_folder_is_unknown()
    {
        Assert.Equal(RuntimeArchitectureSupport.Unknown, LlamaRuntimeArchitectureSupport.Check(_dir, "qwen4exp"));
    }

    [Fact]
    public void The_runtime_requirement_follows_the_installed_binaries_for_a_new_family()
    {
        WriteBinary("llama.dll", "\0qwen3moe\0");
        ModelRuntimeAssessment managed = ModelRuntimeRequirements.Evaluate("unsloth/Qwen4-35B-A3B-GGUF", "qwen4exp", "b12818", ComponentOwnership.PARUX_MANAGED, _dir);
        Assert.Equal(RuntimeRequirementVerdict.NeedsRuntimeUpdate, managed.Verdict);
        Assert.True(managed.CanProposeManagedUpdate);
        Assert.Contains("qwen4exp", managed.Message, StringComparison.Ordinal);

        ModelRuntimeAssessment owned = ModelRuntimeRequirements.Evaluate("unsloth/Qwen4-35B-A3B-GGUF", "qwen4exp", "b12818", ComponentOwnership.USER_MANAGED, _dir);
        Assert.Equal(RuntimeRequirementVerdict.NeedsUserAction, owned.Verdict);
        Assert.False(owned.CanProposeManagedUpdate);

        WriteBinary("llama.dll", "\0qwen3moe\0qwen4exp\0");
        LlamaRuntimeArchitectureSupport.InvalidateCache();
        // Same folder, rewritten binary: the family is now loadable and no update is proposed.
        ModelRuntimeAssessment after = ModelRuntimeRequirements.Evaluate("unsloth/Qwen4-35B-A3B-GGUF", "qwen4exp", "b13035", ComponentOwnership.PARUX_MANAGED, _dir);
        Assert.Equal(RuntimeRequirementVerdict.Satisfied, after.Verdict);
    }

    [Fact]
    public void Installed_binary_evidence_overrides_the_secondary_source_table()
    {
        // The static table says Flint needs b11827; an old build number that nevertheless lists the family is satisfied.
        WriteBinary("llama.dll", "\0flint\0");
        ModelRuntimeAssessment a = ModelRuntimeRequirements.Evaluate("unsloth/flint-GGUF", "flint", "b10549", ComponentOwnership.USER_MANAGED, _dir);
        Assert.Equal(RuntimeRequirementVerdict.Satisfied, a.Verdict);
    }

    [Theory]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Offline)]
    [InlineData((FileAttributes)0x00400000)]
    public void Starter_package_does_not_inspect_below_a_redirected_or_recall_ancestor(FileAttributes unsafeAttribute)
    {
        string package = Path.Combine(_dir, "runtime");
        Directory.CreateDirectory(package);
        string executable = Path.Combine(package, "llama-server.exe");
        var visited = new List<string>();
        FileAttributes Observe(string path)
        {
            visited.Add(path);
            Assert.False(path.StartsWith(package, StringComparison.Ordinal));
            return path == _dir ? FileAttributes.Directory | unsafeAttribute : FileAttributes.Directory;
        }

        Assert.Equal(RuntimeArchitectureSupport.Unknown,
            LlamaRuntimeArchitectureSupport.ObserveCanonicalStarterPackage(executable, "fixturefuture", Observe));
        Assert.Contains(_dir, visited);
    }

    [Fact]
    public void Without_runtime_files_the_table_still_applies_exactly_as_before()
    {
        ModelRuntimeAssessment a = ModelRuntimeRequirements.Evaluate("unsloth/flint-GGUF", null, "b10549", ComponentOwnership.USER_MANAGED);
        Assert.Equal(RuntimeRequirementVerdict.NeedsUserAction, a.Verdict);
        Assert.Equal(RuntimeRequirementVerdict.NotApplicable, ModelRuntimeRequirements.Evaluate("some/other-GGUF", "llama", "b10549", ComponentOwnership.USER_MANAGED).Verdict);
    }
}
