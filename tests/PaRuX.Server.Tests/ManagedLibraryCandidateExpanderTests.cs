using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedLibraryCandidateExpanderTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "parux-managed-auto-" + Guid.NewGuid().ToString("N"));

    public ManagedLibraryCandidateExpanderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Expand_adds_every_top_level_managed_text_gguf_without_duplicate_registration()
    {
        string registered = Path.Combine(_root, "Qwen-27B.gguf");
        string fourB = Path.Combine(_root, "Qwen-4B.gguf");
        string fourteenB = Path.Combine(_root, "Qwen-14B.gguf");
        File.WriteAllText(registered, "x");
        File.WriteAllText(fourB, "x");
        File.WriteAllText(fourteenB, "x");

        List<string> expanded = ManagedLibraryCandidateExpander.Expand(
            new List<string> { registered, registered }, _root);

        Assert.Equal(3, expanded.Count);
        Assert.Contains(expanded, path => Path.GetFileName(path) == "Qwen-4B.gguf");
        Assert.Contains(expanded, path => Path.GetFileName(path) == "Qwen-14B.gguf");
        Assert.Contains(expanded, path => Path.GetFileName(path) == "Qwen-27B.gguf");
    }

    [Fact]
    public void Automatic_library_keeps_declared_lanes_separate_and_retains_explicit_registration()
    {
        string normal = Path.Combine(_root, "model.gguf");
        string marked = Path.Combine(_root, "MODEL-ABLITERATED.gguf");
        string external = Path.Combine(_root, "non-text");
        Directory.CreateDirectory(external);
        string neutralRegistration = Path.Combine(external, "alias.gguf");
        string speech = Path.Combine(_root, "parakeet-speech.gguf");
        string image = Path.Combine(_root, "qwen-image-edit.gguf");
        string embedding = Path.Combine(_root, "bge-embedding.gguf");
        string reranker = Path.Combine(_root, "reranker.gguf");
        foreach (string path in new[] { normal, marked, neutralRegistration, speech, image, embedding, reranker })
            File.WriteAllText(path, "fixture");

        Assert.Equal(new[] { normal }, ManagedLibraryCandidateExpander.Expand([], _root));
        Assert.Equal(new[] { neutralRegistration, marked }, ManagedLibraryCandidateExpander.Expand(
            [neutralRegistration], _root, uncensoredRole: true));
    }

    [Fact]
    public void Expand_ignores_projectors_nested_files_and_non_gguf_files()
    {
        File.WriteAllText(Path.Combine(_root, "model.gguf"), "x");
        File.WriteAllText(Path.Combine(_root, "mmproj-model.gguf"), "x");
        File.WriteAllText(Path.Combine(_root, "vision-projector.gguf"), "x");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "x");
        string nested = Path.Combine(_root, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "nested-model.gguf"), "x");

        List<string> expanded = ManagedLibraryCandidateExpander.Expand(
            Array.Empty<string>(), _root);

        Assert.Single(expanded);
        Assert.Equal("model.gguf", Path.GetFileName(expanded[0]));
    }

    [Fact]
    public void Automatic_library_uses_case_insensitive_extension_on_case_sensitive_filesystems()
    {
        string uppercase = Path.Combine(_root, "Starter.GGUF");
        File.WriteAllText(uppercase, "fixture");
        Assert.Equal(new[] { uppercase }, ManagedLibraryCandidateExpander.Expand([], _root));
    }

    [Fact]
    public void Case_aliases_are_not_implicitly_ranked_and_do_not_hide_an_independent_model()
    {
        string first = Path.Combine(_root, "Alias.gguf");
        string second = Path.Combine(_root, "ALIAS.gguf");
        string separate = Path.Combine(_root, "Independent.gguf");
        File.WriteAllText(first, "one");
        if (File.Exists(second)) return; // Cannot create this fixture on a case-insensitive directory.
        File.WriteAllText(second, "two");
        File.WriteAllText(separate, "fixture");

        Assert.Equal(new[] { separate }, ManagedLibraryCandidateExpander.Expand([], _root));
        Assert.Equal(new[] { first, separate }, ManagedLibraryCandidateExpander.Expand([first], _root));
    }

    [Fact]
    public void Linked_files_are_not_implicitly_admitted()
    {
        if (OperatingSystem.IsWindows()) return; // This fixture requires local symbolic-link creation privileges.
        string outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        string original = Path.Combine(outside, "base.gguf");
        string alias = Path.Combine(_root, "linked.gguf");
        File.WriteAllText(original, "fixture");
        File.CreateSymbolicLink(alias, original);

        Assert.Empty(ManagedLibraryCandidateExpander.Expand([], _root));
        Assert.Equal(new[] { alias }, ManagedLibraryCandidateExpander.Expand([alias], _root));
    }

    [Fact]
    public void A_linked_root_cannot_supply_implicit_candidates()
    {
        if (OperatingSystem.IsWindows()) return; // This fixture requires local symbolic-link creation privileges.
        string outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        string original = Path.Combine(outside, "base.gguf");
        string linkedRoot = Path.Combine(_root, "linked-directory");
        File.WriteAllText(original, "fixture");
        Directory.CreateSymbolicLink(linkedRoot, outside);

        Assert.Empty(ManagedLibraryCandidateExpander.Expand([], linkedRoot));
        Assert.Equal(new[] { original }, ManagedLibraryCandidateExpander.Expand([original], linkedRoot));
    }
}
