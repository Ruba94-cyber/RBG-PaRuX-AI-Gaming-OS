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

    [Theory]
    [InlineData("automatic", "if_sara", true, null)]
    [InlineData("if_sara", "af_heart", true, "if_sara")]
    [InlineData("af_heart", "../not-used", true, "af_heart")]
    [InlineData("custom", " im_nicola ", true, "im_nicola")]
    [InlineData("custom", " if_sara,af_heart ", false, null)]
    [InlineData("custom", "", false, null)]
    [InlineData("custom", "../voice", false, null)]
    [InlineData("custom", "voice.pt", false, null)]
    [InlineData(null, "af_heart", false, null)]
    [InlineData("retired", "af_heart", false, null)]
    [InlineData("if_sara ", "af_heart", false, null)]
    public void Create_uses_only_the_selected_choice_and_never_reads_a_hidden_custom_override(
        string? selection, string? custom, bool accepted, string? expected)
    {
        Assert.Equal(accepted, LocalSpeechPreviewVoices.TryGetCreateRequestVoice(selection, custom, out string? voice));
        Assert.Equal(expected, voice);
        if (accepted && expected is not null)
            Assert.Equal(expected, SpeechVoiceSelector.ResolvePreset(voice, "Oggi il cielo è sereno", allowBlend: false));
    }

    [Fact]
    public void Create_resolves_the_selection_before_beginning_the_existing_stream()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string relative = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        string panel = view.Split("private UIElement BuildTtsPanel()")[1].Split("private UIElement BuildSttPanel()")[0];
        Assert.Contains("AddVoice(LocalSpeechPreviewVoices.Automatic", panel);
        Assert.Contains("_ttsVoicePreset.SelectedIndex = 0;", panel);
        Assert.Contains("SelectedTtsVoicePreset() == LocalSpeechPreviewVoices.Custom", panel);
        string synth = view.Split("private async Task SynthesizeAsync()")[1].Split("private bool IsCurrentTranscriptionVisit")[0];
        int resolve = synth.IndexOf("TryGetCreateRequestVoice(SelectedTtsVoicePreset()", StringComparison.Ordinal);
        int begin = synth.IndexOf("BeginOperation", StringComparison.Ordinal);
        int dispatch = synth.IndexOf("SynthesizeStreamToArtifactAsync(", StringComparison.Ordinal);
        Assert.True(resolve >= 0 && resolve < begin && begin < dispatch);
        Assert.Contains("voice,", synth[dispatch..]);
    }
}
