using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalSpeechPreviewVoiceTests
{
    [Theory]
    [InlineData("af_heart", "Oggi il cielo è sereno")]
    [InlineData("if_sara", "Today the sky is clear")]
    [InlineData("ef_dora", "Today the sky is clear")]
    [InlineData("ff_siwis", "Today the sky is clear")]
    [InlineData("pf_dora", "Today the sky is clear")]
    public void Explicit_preview_keeps_exact_preset_for_either_route_not_the_text_guess(string choice, string text)
    {
        Assert.True(LocalSpeechPreviewVoices.TryGetRequestVoice(choice, out string? voice));
        Assert.Equal(choice, voice);
        Assert.Equal(choice, SpeechVoiceSelector.ResolvePreset(voice, text, allowBlend: true));
        Assert.Equal(choice, SpeechVoiceSelector.ResolvePreset(voice, text, allowBlend: false));
        Assert.NotEqual(choice, SpeechVoiceSelector.ResolvePreset(null, text, allowBlend: false));
    }

    [Fact]
    public void Only_the_exact_automatic_choice_uses_the_existing_text_based_dispatch()
    {
        Assert.True(LocalSpeechPreviewVoices.TryGetRequestVoice("automatic", out string? voice));
        Assert.Null(voice);
        Assert.Equal("if_sara", SpeechVoiceSelector.ResolvePreset(voice, "Oggi il cielo è sereno", allowBlend: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Automatic")]
    [InlineData("if_sara ")]
    [InlineData("af_heart,if_sara")]
    [InlineData("external.pt")]
    public void Unknown_stale_or_blended_choice_does_not_fall_back_to_automatic(string? choice)
    {
        Assert.False(LocalSpeechPreviewVoices.TryGetRequestVoice(choice, out string? voice));
        Assert.Null(voice);
    }
    [Fact]
    public void Settings_binds_both_paths_to_the_selected_preset_and_retires_it_on_change()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string relative = "src/PaRuX.App/Views/SettingsView.xaml.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        string settings = File.ReadAllText(Path.Combine(root!.FullName, relative));
        Assert.Contains("generation == _voicePreviewGeneration", settings);
        Assert.Contains("string.Equals(selection, SelectedPreviewVoice(), StringComparison.Ordinal)", settings);
        Assert.Contains("StreamSynthesizeToPlaybackQueueAsync(value, voice, queue, ct)", settings);
        Assert.Contains("SynthesizeBytesAsync(value, voice, ct)", settings);
        Assert.Contains("if (!IsCurrent()) return;", settings);
        string change = settings.Split("private void TtsPreviewVoice_SelectionChanged")[1]
            .Split("private void ResetVoicePreview")[0];
        Assert.Contains("_voicePreviewGeneration++;", change);
        Assert.Contains("_voicePreview.Stop();", change);
    }
}
