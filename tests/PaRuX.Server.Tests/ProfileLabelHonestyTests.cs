using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ProfileLabelHonestyTests
{
    [Fact]
    public void The_profile_default_file_keeps_its_profile_label()
    {
        string path = Path.Combine(Path.GetTempPath(), "models", "Qwen3.8-27B-IQ4_XS.gguf");
        Assert.True(LocalAiProcessManager.IsProfileDefaultModel(path, path));
        Assert.True(LocalAiProcessManager.IsProfileDefaultModel(path.ToUpperInvariant(), path));
        Assert.True(LocalAiProcessManager.IsProfileDefaultModel(Path.Combine(Path.GetDirectoryName(path)!, ".", Path.GetFileName(path)), path));
    }

    [Fact]
    public void A_fallback_model_is_never_labelled_with_the_flagship_it_replaces()
    {
        string flagship = Path.Combine(Path.GetTempPath(), "models", "Qwen3.8-27B-IQ4_XS.gguf");
        string starter = Path.Combine(Path.GetTempPath(), "models", "Qwen3.5-4B-Q4_K_M.gguf");
        Assert.False(LocalAiProcessManager.IsProfileDefaultModel(starter, flagship));
    }

    [Theory]
    [InlineData(null, "x.gguf")]
    [InlineData("x.gguf", null)]
    [InlineData("", "x.gguf")]
    [InlineData("x.gguf", " ")]
    public void Missing_paths_are_not_the_default_model(string? resolved, string? profileDefault) =>
        Assert.False(LocalAiProcessManager.IsProfileDefaultModel(resolved, profileDefault));
}
