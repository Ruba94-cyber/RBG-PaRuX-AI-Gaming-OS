using PaRuX.Contracts;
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

    [Theory]
    [InlineData(true, "reasoning", "standard", true, false, "Requested role: Reasoning; used role: Standard (Standard role fallback)")]
    [InlineData(true, "standard", "reasoning", false, true, "Ruolo richiesto: Standard; ruolo usato: Ragionamento")]
    [InlineData(true, "reasoning", "fast", false, false, "Requested role: Reasoning; used role: Fast")]
    [InlineData(true, "reasoning", "coding", true, false, null)]
    [InlineData(true, "uncensored", "standard", false, false, null)]
    [InlineData(true, "reasoning", "external", false, false, null)]
    [InlineData(false, "reasoning", "standard", true, false, null)]
    [InlineData(true, "reasoning", "standard", null, false, null)]
    public void Role_receipt_is_bounded_and_only_for_the_exact_owned_reply(
        bool owned, string requested, string resolved, bool? fallback, bool italian, string? expectation)
    {
        var roles = new ComicTextRoleReceipt(requested, resolved, fallback);
        var route = ChatModelRouteInfo.FromComicReply("comic.gguf", owned, "text-cuda", roles);
        string detail = ChatModelRouteExplanationBuilder.Build(route, italian)[1].Value;
        if (expectation is not null) Assert.Contains(expectation, detail, StringComparison.Ordinal);
        else Assert.DoesNotContain("Requested role:", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("tok/s", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("comic.gguf", null)]
    [InlineData("comic.gguf", "text-cpu")]
    [InlineData("private/comic.gguf", "text-cuda")]
    public void A_role_receipt_requires_verified_model_and_backend(string file, string? backend)
    {
        var roles = new ComicTextRoleReceipt("reasoning", "standard", true);
        Assert.Null(ComicStoryResponse.VerifiedDisplayRoles(file, backend, roles));
    }

    [Theory]
    [InlineData(true, "comic.gguf", "text-cuda", "reviewed_resident_standard", false, false, "already-running")]
    [InlineData(true, "comic.gguf", "text-vulkan", "reviewed_resident_standard", false, true, "già in esecuzione")]
    [InlineData(false, "comic.gguf", "text-cuda", "reviewed_resident_standard", false, false, null)]
    [InlineData(true, "private/comic.gguf", "text-cuda", "reviewed_resident_standard", false, false, null)]
    [InlineData(true, "comic.gguf", "text-cpu", "reviewed_resident_standard", false, false, null)]
    [InlineData(true, "comic.gguf", "text-cuda", "reviewed_resident_standard", true, false, null)]
    [InlineData(true, "comic.gguf", "text-cuda", "reviewed_resident_alternate", false, false, null)]
    [InlineData(true, "comic.gguf", "text-cuda", null, false, false, null)]
    public void Reviewed_selection_is_shown_only_for_the_exact_owned_reply_with_unambiguous_evidence(
        bool owned, string model, string backend, string? selection, bool withRoles, bool italian, string? expected)
    {
        ComicTextRoleReceipt? roles = withRoles ? new("reasoning", "standard", true) : null;
        var route = ChatModelRouteInfo.FromComicReply(model, owned, backend, roles, selection);
        string detail = ChatModelRouteExplanationBuilder.Build(route, italian)[1].Value;
        if (expected is not null)
        {
            Assert.Contains(expected, detail, StringComparison.Ordinal);
            Assert.Contains(expected, AnsweringModelLabelFormatter.Format(route, italian).TooltipText, StringComparison.Ordinal);
            Assert.DoesNotContain("Ruolo richiesto:", detail, StringComparison.Ordinal);
            Assert.DoesNotContain("Requested role:", detail, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(route.ComicTextSelection);
            Assert.DoesNotContain("already-running", detail, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("tok/s", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("responsive", false, "Automatic profile: Responsive. Standard lane.")]
    [InlineData("balanced", true, "Profilo automatico: Bilanciato. Corsia Standard.")]
    [InlineData("max_intelligence", false, "Automatic profile: Max intelligence. Standard lane.")]
    [InlineData("custom", true, "Profilo automatico: Personalizzato. Corsia Standard.")]
    [InlineData("UNCENSORED", false, null)]
    [InlineData(" BALANCED ", false, null)]
    [InlineData(null, false, null)]
    public void Exact_owned_reply_displays_only_closed_automatic_profile_evidence(string? profile, bool italian, string? expected)
    {
        // Deserialize the same optional receipt member used in Core responses and saved chat.
        var receipt = System.Text.Json.JsonSerializer.Deserialize<ComicTextRoleReceipt>(
            System.Text.Json.JsonSerializer.Serialize(new { RequestedRole = "reasoning", ResolvedRole = "standard",
                UsedStandardFallback = true, AutomaticProfile = profile }))!;
        var reply = ChatModelRouteInfo.FromComicReply("comic.gguf", true, "text-cuda", receipt);
        string detail = ChatModelRouteExplanationBuilder.Build(reply, italian)[1].Value;
        if (expected is not null)
        {
            Assert.Contains(expected, detail, StringComparison.Ordinal);
            Assert.Contains(expected, AnsweringModelLabelFormatter.Format(reply, italian).TooltipText, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("Profile and speed were not recorded.", detail, StringComparison.Ordinal);
            Assert.DoesNotContain("Standard lane", detail, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("tok/s", detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "text-cuda", null)]
    [InlineData(true, "text-cpu", null)]
    [InlineData(true, "text-cuda", "reviewed_resident_standard")]
    public void Unowned_incomplete_or_conflicting_evidence_does_not_explain_the_automatic_profile(
        bool owned, string backend, string? selection)
    {
        var roles = new ComicTextRoleReceipt("reasoning", "standard", true);
        roles = System.Text.Json.JsonSerializer.Deserialize<ComicTextRoleReceipt>(
            """{"RequestedRole":"reasoning","ResolvedRole":"standard","UsedStandardFallback":true,"AutomaticProfile":"balanced"}""") ?? roles;
        var reply = ChatModelRouteInfo.FromComicReply("comic.gguf", owned, backend, roles, selection);
        string detail = ChatModelRouteExplanationBuilder.Build(reply)[1].Value;
        Assert.DoesNotContain("Automatic profile:", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Standard lane", detail, StringComparison.Ordinal);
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
        Assert.Contains("lastAssistant.ComicTextRoles", source[comic..ordinary], StringComparison.Ordinal);
        Assert.Contains("lastAssistant.ComicTextSelection", source[comic..ordinary], StringComparison.Ordinal);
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
