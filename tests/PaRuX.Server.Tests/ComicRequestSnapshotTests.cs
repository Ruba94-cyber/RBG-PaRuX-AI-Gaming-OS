using PaRuX.Contracts;
using PaRuX.Services;
using System.Reflection;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicRequestSnapshotTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void In_flight_story_request_keeps_exact_continuity_when_saved_panels_are_replaced(bool changeCaption)
    {
        ComicStoryDraft draft = ComicPanelMoveTests.Draft();
        ComicStoryDraft snapshot = Assert.IsType<ComicStoryDraft>(Capture(draft));
        ComicStoryPanel original = snapshot.Panels[0];
        Assert.NotSame(draft.Panels, snapshot.Panels);
        Assert.True(Matches(draft, snapshot));
        draft.Panels[0] = changeCaption ? original with { Caption = "Different caption" }
            : original with { ImagePrompt = "Different image description" };
        Assert.Same(original, snapshot.Panels[0]);
        Assert.False(Matches(draft, snapshot));
    }

    [Fact]
    public void New_story_does_not_inherit_a_request_draft()
    {
        Assert.Null(Capture(null));
        Assert.True(Matches(null, null));
        ComicStoryDraft draft = ComicPanelMoveTests.Draft();
        Assert.False(Matches(draft, null));
    }

    [Fact]
    public void Desktop_uses_the_captured_draft_on_wire_and_checks_it_before_commit()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.ComicStory.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("requestDraft = ComicStoryChat.CaptureRequestDraft(draft)", view);
        Assert.Contains("ComicStoryChat.MatchesRequestDraft(draft, requestDraft)", view);
        Assert.Contains("requestDraft?.Panels.Length ?? command.Count, requestDraft, command.ReviseEnding", view);
        Assert.Contains("if (!MayPublish() || !TextProfileCurrent()) return;", view);
    }

    // The isolated regression runner also compiles these assertions against the exact parent.
    private static ComicStoryDraft? Capture(ComicStoryDraft? draft) =>
        (ComicStoryDraft?)Method("CaptureRequestDraft").Invoke(null, [draft]);

    private static bool Matches(ComicStoryDraft? current, ComicStoryDraft? snapshot) =>
        (bool)Method("MatchesRequestDraft").Invoke(null, [current, snapshot])!;

    private static MethodInfo Method(string name)
    {
        MethodInfo? method = typeof(ComicStoryChat).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return method;
    }
}
