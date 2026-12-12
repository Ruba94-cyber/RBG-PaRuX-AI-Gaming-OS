using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicOneShotRoutingTests
{
    [Fact]
    public void Inferred_comic_turn_cannot_dispatch_automatic_route_over_a_pending_exact_selection()
    {
        string source = ReadSource("src/PaRuX.App/Services/ChatSession.ComicStory.cs");
        int request = source.IndexOf("var request = new ComicStoryRequest(", StringComparison.Ordinal);
        int check = source.IndexOf("if (ModelRoutingClient.Current.HasForcedNextChatRoute)", StringComparison.Ordinal);
        int dispatch = source.IndexOf("await RequestComicStoryAsync(request", StringComparison.Ordinal);

        Assert.True(request >= 0 && check > request && dispatch > check);
        string refusal = source[check..dispatch];
        Assert.Contains("RecordStoryNotice(", refusal);
        Assert.Contains("The selection is still queued", refusal);
        Assert.Contains("return;", refusal);
        Assert.DoesNotContain("TakeForcedNextChatRoute", source);
    }

    [Theory]
    [InlineData("RestorePreviousDraft", "RestorePreviousComicDraftFromChat")]
    [InlineData("RenameTitle", "ApplyLiteralComicPanelEdit")]
    [InlineData("EditContinuity", "ApplyLiteralComicPanelEdit")]
    [InlineData("EditsPanels", "ApplyLiteralComicPanelEdit")]
    public void Literal_comic_actions_remain_available_and_model_free(string command, string handler)
    {
        string source = ReadSource("src/PaRuX.App/Services/ChatSession.ComicStory.cs");
        int start = source.IndexOf($"if (command.{command})", StringComparison.Ordinal);
        int end = source.IndexOf("var panelRevision = command.PanelRevision;", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string literal = source[start..(source.IndexOf('}', start) + 1)];
        Assert.Contains(handler, literal);
        Assert.Contains("return;", literal);
        Assert.DoesNotContain("RequestComicStoryAsync", literal);
    }

    [Fact]
    public void Pending_probe_reads_the_exact_queue_under_the_existing_lock()
    {
        string source = ReadSource("src/PaRuX.App/Services/ModelRoutingClient.cs");
        int start = source.IndexOf("internal bool HasForcedNextChatRoute", StringComparison.Ordinal);
        int end = source.IndexOf("public RouteRequest? TakeForcedNextChatRoute()", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string read = source[start..end];
        Assert.Contains("lock (_forcedNextChatGate)", read);
        Assert.Contains("return _forcedNextChatRoute is not null;", read);
        Assert.DoesNotContain("_forcedNextChatRoute =", read);
    }

    [Fact]
    public void Owner_confirmation_identifies_the_supported_one_shot_scope()
    {
        string source = ReadSource("src/PaRuX.App/Views/ModelRoutingPanel.cs");
        Assert.Contains("next eligible ordinary text message without attachments", source);
        Assert.Contains("Comic inference is paused while this selection is pending.", source);
        Assert.Contains("L’inferenza per i fumetti è sospesa finché il modello resta in coda.", source);
    }

    private static string ReadSource(string relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
