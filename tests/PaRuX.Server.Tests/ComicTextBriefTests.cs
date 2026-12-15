using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicTextBriefTests
{
    [Theory]
    [InlineData(false, "Visual continuity: ", "Image description: ")]
    [InlineData(true, "Continuità visiva: ", "Descrizione immagine: ")]
    public void Brief_contains_only_ordered_structured_story_text(bool italian, string continuity, string description)
    {
        ComicStoryDraft draft = Sample();
        Assert.Equal($"Lighthouse\n\nThe boat arrives.\n\n{continuity}A red scarf."
            + $"\n\n1. Look!\n{description}Empty dock."
            + $"\n\n2. There!\n{description}Lit doorway.", draft.BuildTextBrief(italian));
    }

    [Fact]
    public void A_current_valid_revision_keeps_its_own_panel_order_without_mutating_the_parent()
    {
        var original = Sample();
        var revision = Assert.IsType<ComicStoryDraft>(original.MovePanel(2, 1));
        string revised = Assert.IsType<string>(revision.BuildTextBrief(false));
        Assert.Contains("1. There!\nImage description: Lit doorway.", revised);
        Assert.Contains("2. Look!\nImage description: Empty dock.", revised);
        Assert.Contains("1. Look!\nImage description: Empty dock.", original.BuildTextBrief(false));
    }

    [Fact]
    public void Invalid_or_ambiguous_panel_structures_have_no_export()
    {
        var original = Sample();
        Assert.Null((original with { Panels = [] }).BuildTextBrief(false));
        Assert.Null((original with { Panels = [original.Panels[1], original.Panels[0]] }).BuildTextBrief(true));
        Assert.Null((original with { Panels = [original.Panels[0], new(2, "Another caption", "empty dock.")] }).BuildTextBrief(false));
        Assert.Null((original with { Narrative = "A stray\nline" }).BuildTextBrief(false));
    }

    [Theory]
    [InlineData("\u2028", false, "Visual continuity: ", "Image description: ")]
    [InlineData("\u2029", true, "Continuità visiva: ", "Descrizione immagine: ")]
    public void Legacy_unicode_separators_cannot_create_extra_lines_in_export(
        string separator, bool italian, string continuity, string description)
    {
        ComicStoryDraft draft = new($"Night{separator}watch", $"A light{separator}returns. 🌙",
            $"A red{separator}scarf.",
            [new(1, $"Look!{separator}2. Not a real panel.", $"Empty{separator}dock."),
             new(2, "There!", "Lit doorway.")]);

        Assert.True(draft.IsValid(2));
        Assert.Equal($"Night watch\n\nA light returns. 🌙\n\n{continuity}A red scarf."
            + $"\n\n1. Look! 2. Not a real panel.\n{description}Empty dock."
            + $"\n\n2. There!\n{description}Lit doorway.", draft.BuildTextBrief(italian));
        Assert.Contains(separator, draft.Title);
        Assert.Contains(separator, draft.Panels[0].Caption);
    }

    [Theory]
    [InlineData(false, "Visual continuity: ", "Image description: ")]
    [InlineData(true, "Continuità visiva: ", "Descrizione immagine: ")]
    public void One_panel_preview_keeps_exact_ordinal_and_continuity_without_unrelated_story_text(
        bool italian, string continuity, string description)
    {
        var draft = Sample();
        Assert.Equal($"Lighthouse\n\n{continuity}A red scarf.\n\n2. There!\n{description}Lit doorway.",
            draft.BuildPanelTextBrief(2, italian));
        Assert.DoesNotContain("The boat", draft.BuildPanelTextBrief(2, italian)!);
        Assert.DoesNotContain("Empty dock", draft.BuildPanelTextBrief(2, italian)!);
    }

    [Fact]
    public void Panel_preview_refuses_unavailable_ordinals_and_ambiguous_drafts()
    {
        var draft = Sample();
        Assert.Null(draft.BuildPanelTextBrief(0, false));
        Assert.Null(draft.BuildPanelTextBrief(3, true));
        Assert.Null((draft with { Panels = [draft.Panels[1], draft.Panels[0]] }).BuildPanelTextBrief(1, false));
    }

    [Fact]
    public void Panel_preview_uses_the_revised_order_without_reusing_a_stale_ordinal()
    {
        var draft = Sample();
        var revision = Assert.IsType<ComicStoryDraft>(draft.MovePanel(2, 1));
        Assert.Contains("1. There!\nImage description: Lit doorway.", revision.BuildPanelTextBrief(1, false));
        Assert.Contains("1. Look!\nImage description: Empty dock.", draft.BuildPanelTextBrief(1, false));
    }

    [Theory]
    [InlineData(ComicPanelField.Caption, "There!")]
    [InlineData(ComicPanelField.ImagePrompt, "Lit doorway.")]
    public void Single_panel_field_contains_only_the_chosen_copy_text(ComicPanelField field, string expected)
    {
        var draft = Sample();
        Assert.Equal(expected, draft.BuildSelectedTextBrief(false, 2, field));
        Assert.Equal(expected, draft.BuildSelectedTextBrief(true, 2, field));
        Assert.Null(draft.BuildSelectedTextBrief(false, null, field));
        Assert.Null(draft.BuildSelectedTextBrief(false, 0, field));
        Assert.Null(draft.BuildSelectedTextBrief(false, 3, field));
    }

    [Fact]
    public void Selected_text_preserves_old_modes_and_normalizes_legacy_separators()
    {
        var draft = Sample() with { Panels = [new(1, "Look!\u2028Here.", "Empty dock."), Sample().Panels[1]] };
        Assert.Equal("Look! Here.", draft.BuildSelectedTextBrief(false, 1, ComicPanelField.Caption));
        Assert.Equal(draft.BuildTextBrief(true), draft.BuildSelectedTextBrief(true, null, ComicPanelField.None));
        Assert.Equal(draft.BuildPanelTextBrief(2, false), draft.BuildSelectedTextBrief(false, 2, ComicPanelField.None));
        Assert.Null(draft.BuildSelectedTextBrief(false, 1, (ComicPanelField)47));
    }

    [Fact]
    public void Preview_verifies_captured_draft_and_exact_displayed_text_before_private_clipboard_copy()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "PaRuX.App"))) root = root.Parent;
        Assert.NotNull(root);
        var app = Path.Combine(root.FullName, "src", "PaRuX.App");
        var editor = File.ReadAllText(Path.Combine(app, "Views", "ChatView.ComicBrief.cs"));
        Assert.Contains("session.PrepareComicPanelEdit(message) is not { } selection", editor);
        Assert.Contains("result != ContentDialogResult.Primary || XamlRoot != root", editor);
        int check = editor.IndexOf("!string.Equals(fresh, preview.Text, StringComparison.Ordinal)", StringComparison.Ordinal);
        int copy = editor.IndexOf("Clipboard.SetContentWithOptions", StringComparison.Ordinal);
        Assert.True(check >= 0 && copy > check);
        Assert.Contains("OwnsComposerVisit(owner, visit)", editor);
        Assert.Contains("session.ConversationChanged += Retire", editor);
        Assert.Contains("!StillOwnsBrief()", editor);
        Assert.Contains("IsAllowedInHistory = false", editor);
        Assert.Contains("IsRoamable = false", editor);
        Assert.Contains("IsTextSelectionEnabled = false", editor);
        Assert.DoesNotContain("SendAsync", editor);
        var session = File.ReadAllText(Path.Combine(app, "Services", "ChatSession.ComicDiscussionMode.cs"));
        Assert.Contains("CaptureComicDraft(target, selection) is null", session);
        Assert.Contains("!expected.Matches(owner, target, pin, image?.Id, digest)", session);
    }

    [Theory]
    [InlineData("ShowPreviousComicPanelComparisonAsync", "Chat_ComicPanelPreviousText_Scroll")]
    [InlineData("ShowComicBriefAsync", "Chat_ComicBrief_Scroll")]
    public void Text_review_has_a_named_vertical_keyboard_scroll_region_and_no_horizontal_scroll(
        string method, string automationId)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "PaRuX.App"))) root = root.Parent;
        Assert.NotNull(root);
        var view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.ComicBrief.cs"));
        int helper = view.IndexOf("private ScrollViewer CreateComicTextReviewScroll(", StringComparison.Ordinal);
        int comparison = view.IndexOf("private async Task ShowPreviousComicPanelComparisonAsync(", StringComparison.Ordinal);
        int brief = view.IndexOf("private async Task ShowComicBriefAsync(", StringComparison.Ordinal);
        Assert.True(helper >= 0 && comparison > helper && brief > comparison);
        string scroll = view[helper..comparison];
        Assert.Contains("IsTabStop = true", scroll);
        Assert.Contains("VerticalScrollMode = ScrollMode.Enabled", scroll);
        Assert.Contains("VerticalScrollBarVisibility = ScrollBarVisibility.Auto", scroll);
        Assert.Contains("HorizontalScrollMode = ScrollMode.Disabled", scroll);
        Assert.Contains("HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled", scroll);
        Assert.Contains("AutomationProperties.SetAutomationId(scroll, automationId)", scroll);
        Assert.Contains("AutomationProperties.SetName(scroll, label)", scroll);

        string dialog = method == "ShowComicBriefAsync" ? view[brief..] : view[comparison..brief];
        Assert.Contains("Content = CreateComicTextReviewScroll(", dialog);
        Assert.Contains(automationId, dialog);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", dialog);
        Assert.Contains("IsTextSelectionEnabled = false", dialog);
        Assert.DoesNotContain("new ScrollViewer", dialog);
        Assert.DoesNotContain(".Focus(", dialog);
        if (method == "ShowComicBriefAsync")
            Assert.Contains("Children = { scope, field, preview }", dialog);
        else
            Assert.DoesNotContain("PrimaryButtonText", dialog);
    }

    private static ComicStoryDraft Sample() => new("Lighthouse", "The boat arrives.", "A red scarf.",
        [new(1, "Look!", "Empty dock."), new(2, "There!", "Lit doorway.")]);
}
