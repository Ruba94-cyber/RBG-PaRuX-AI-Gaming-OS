using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryboardRenderPinAdmissionTests
{
    [Fact]
    public void The_existing_renderer_checks_pinned_bytes_before_checkpoint_or_render_dispatch()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = source.IndexOf("private async Task RenderCharacterStoryAsync(", StringComparison.Ordinal);
        Assert.True(method >= 0);
        string render = source[method..source.IndexOf("private static string StorySceneVerificationGamingNotice", method, StringComparison.Ordinal)];
        int readBytes = render.IndexOf("CaptureDigestAsync(pin, imageLimit, ct)", StringComparison.Ordinal);
        int checkDigest = render.IndexOf("string.Equals(observedDigest, pinDigest", StringComparison.Ordinal);
        int readSaved = render.IndexOf("HistoryStore.ReadStoryRenderResume(owner)", StringComparison.Ordinal);
        int save = render.IndexOf("HistoryStore.SaveStoryRenderResume", StringComparison.Ordinal);
        int submit = render.IndexOf("await SendCharacterTurnAsync", StringComparison.Ordinal);
        Assert.True(readBytes >= 0 && checkDigest > readBytes && readSaved > checkDigest && save > readSaved && submit > save);
        Assert.Contains("ReferenceEquals(pinEvent, ChatCharacterReferencePolicy.CurrentComicPin(owner))", render);
        Assert.Contains("current.LocalPath != pin.LocalPath", render);
        Assert.Contains("ConversationChanged += Retire", render);
        Assert.Contains("ConversationChanged -= Retire", render);
        Assert.Contains("gaming.StateChanged += RetireForGaming", render);
        Assert.Contains("gaming.StateChanged -= RetireForGaming", render);
    }
    [Fact]
    public void Missing_storyboard_checkpoint_can_verify_but_never_dispatch_a_scene()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = source.IndexOf("private async Task RenderCharacterStoryAsync(", StringComparison.Ordinal);
        int checkSelection = source.IndexOf("if (needsGeneration && allowed is null)", method, StringComparison.Ordinal);
        int dispatch = source.IndexOf("await SendCharacterTurnAsync", method, StringComparison.Ordinal);
        Assert.True(method >= 0 && checkSelection > method && dispatch > checkSelection);
        Assert.Contains("""throw new StoryMediaException("story_selection_unverified");""", source[checkSelection..dispatch]);
        Assert.Contains("|| allowed?.Contains(scene.RevisionId) != true", source[checkSelection..dispatch]);
    }
}
