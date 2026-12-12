using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicReplyRoutingPresentationTests
{
    [Theory]
    [InlineData(false, "Comic model", "Not recorded", "Local model recorded")]
    [InlineData(true, "Modello del fumetto", "Non registrato", "Modello locale registrato")]
    public void The_exact_local_comic_response_shows_only_its_observed_model(
        bool italian, string label, string unknown, string known)
    {
        var route = ChatModelRouteInfo.FromComicReply("comic-model.gguf", ownLocalReply: true);
        var lines = ChatModelRouteExplanationBuilder.Build(route, italian);
        Assert.Equal(2, lines.Count);
        Assert.Equal(label, lines[0].Label);
        Assert.Equal("comic-model.gguf", lines[0].Value);
        Assert.Contains(known, lines[1].Value, StringComparison.Ordinal);

        var badge = AnsweringModelLabelFormatter.Format(route, italian);
        Assert.True(badge.HasRoute);
        Assert.Equal(label + ": comic-model", badge.BadgeText);
        Assert.Contains(known, badge.TooltipText, StringComparison.Ordinal);
        Assert.DoesNotContain(unknown, badge.BadgeText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Balanced", badge.TooltipText, StringComparison.Ordinal);
        Assert.DoesNotContain("tok/s", badge.TooltipText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("comic-model.gguf", false)]
    [InlineData("some-folder/comic-model.gguf", true)]
    [InlineData("bad\u202Ename.gguf", true)]
    public void An_unavailable_nonlocal_unowned_or_unsafe_receipt_cannot_name_a_model(
        string? model, bool ownLocalReply)
    {
        var route = ChatModelRouteInfo.FromComicReply(model, ownLocalReply);
        var lines = ChatModelRouteExplanationBuilder.Build(route);
        Assert.Equal("Not recorded", lines[0].Value);
        Assert.Equal("This comic reply has no recorded model.", lines[1].Value);

        var badge = AnsweringModelLabelFormatter.Format(route, italian: true);
        Assert.False(badge.HasRoute);
        Assert.Equal("Modello del fumetto: non registrato", badge.BadgeText);
        Assert.DoesNotContain("Auto", badge.TooltipText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("comic-model.gguf", true, "text-cuda", false, "CUDA backend")]
    [InlineData("comic-model.gguf", true, "text-vulkan", true, "backend Vulkan")]
    [InlineData("comic-model.gguf", true, "text-cpu", false, null)]
    [InlineData("comic-model.gguf", false, "text-vulkan", false, null)]
    [InlineData("private/path.gguf", true, "text-cuda", true, null)]
    [InlineData(null, true, "text-vulkan", true, null)]
    public void Only_the_exact_local_reply_displays_its_admitted_backend(
        string? model, bool owned, string backend, bool italian, string? expected)
    {
        var route = ChatModelRouteInfo.FromComicReply(model, owned, backend);
        var lines = ChatModelRouteExplanationBuilder.Build(route, italian);
        var badge = AnsweringModelLabelFormatter.Format(route, italian);
        if (expected is not null)
        {
            Assert.Contains(expected, lines[1].Value, StringComparison.Ordinal);
            Assert.Contains(expected, badge.TooltipText, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("CUDA", lines[1].Value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Vulkan", badge.TooltipText, StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain("tok/s", badge.TooltipText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scope_guard_projects_latest_comic_before_any_ordinary_or_cached_receipt()
    {
        string source = ReadSource("ChatView.ModelRouting.cs");
        int latest = source.IndexOf("LastOrDefault(message => message.Role == \"assistant\")", StringComparison.Ordinal);
        int comic = source.IndexOf("IsComicTurn(lastAssistant)", StringComparison.Ordinal);
        int ordinary = source.IndexOf("lastAssistant?.VerifiedSelectionFor(conversation)", StringComparison.Ordinal);
        int cached = source.IndexOf("if (_lastChatModelRoute is not null) return _lastChatModelRoute;", StringComparison.Ordinal);
        Assert.True(latest >= 0 && comic > latest && ordinary > comic && cached > ordinary);
        Assert.Contains("IsOwnedBy(conversation, lastAssistant)", source[comic..ordinary], StringComparison.Ordinal);
        Assert.Contains("lastAssistant.Locality == \"local\"", source[comic..ordinary], StringComparison.Ordinal);
        Assert.Contains("lastAssistant.ComicTextRuntimeBackend", source[comic..ordinary], StringComparison.Ordinal);
    }

    [Fact]
    public void The_footer_refreshes_after_a_comic_append_and_when_reopening_the_chat()
    {
        string source = ReadSource("ChatView.xaml.cs");
        int reopen = source.IndexOf("private void OnConversationChanged()", StringComparison.Ordinal);
        int append = source.IndexOf("private void OnMessageAdded(", StringComparison.Ordinal);
        int update = source.IndexOf("private void OnMessageUpdated(", StringComparison.Ordinal);
        Assert.True(reopen >= 0 && append > reopen && update > append);
        Assert.Contains("RefreshSimpleModeAnsweringModel();", source[reopen..append], StringComparison.Ordinal);

        string onAppend = source[append..update];
        int add = onAppend.IndexOf("AppendMessageElement(message", StringComparison.Ordinal);
        int comic = onAppend.IndexOf("ChatCharacterReferencePolicy.IsComicTurn(message)", StringComparison.Ordinal);
        int refresh = onAppend.IndexOf("RefreshSimpleModeAnsweringModel();", StringComparison.Ordinal);
        Assert.True(add >= 0 && comic > add && refresh > comic);
    }

    [Fact]
    public void The_current_manual_preference_does_not_replace_a_comic_receipt_in_the_footer()
    {
        string source = ReadSource("ChatView.SimpleMode.cs");
        int start = source.IndexOf("public void RefreshSimpleModeAnsweringModel()", StringComparison.Ordinal);
        int end = source.IndexOf("SimpleModeAnsweringModelLabel.Text = badge;", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string format = source[start..end];
        Assert.Contains("IsComicReplyProjection: true", format, StringComparison.Ordinal);
        Assert.Contains("? info.BadgeText : ApplyManualChoiceToBadge(info.BadgeText);", format, StringComparison.Ordinal);
    }

    private static string ReadSource(string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
