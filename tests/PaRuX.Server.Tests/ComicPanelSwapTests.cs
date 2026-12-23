using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelSwapTests
{
    [Theory]
    [InlineData("Swap comic panels 1 and 3.")]
    [InlineData("Scambia le vignette 1 e 3 del fumetto")]
    [InlineData("SWAP COMIC PANELS 1 AND 3")]
    public void Explicit_swap_is_a_literal_revision(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.Equal(1, command.Count);
        Assert.Equal(3, command.SwapPanelWith);
        Assert.True(command.Valid && command.EditsPanels && command.RevisesSavedDraft);
        Assert.False(command.RevisesText || command.Discuss);
    }

    [Theory]
    [InlineData("Swap comic panels")]
    [InlineData("Swap comic panels 1 and 1")]
    [InlineData("Swap comic panels 1 and 13")]
    [InlineData("Swap comic panels 0 and 3")]
    [InlineData("Swap comic panels 1 and 3 then publish")]
    [InlineData("Scambia le vignette 1 e 0 del fumetto")]
    public void Malformed_explicit_swap_cannot_fall_through_to_inference(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.False(command.Valid);
        Assert.True(command.EditsPanels);
    }

    [Theory]
    [InlineData("How do I swap comic panels?")]
    [InlineData("Swap storyboard scenes 1 and 3")]
    [InlineData("Scambia le vignette sul sito")]
    public void Other_requests_are_not_claimed(string text) => Assert.Null(ComicStoryChat.Parse(text));

    [Fact]
    public void Swap_exchanges_only_the_exact_pairs_without_shifting_intervening_panels()
    {
        var parent = ComicPanelMoveTests.Draft();
        var draft = Assert.IsType<ComicStoryDraft>(parent.SwapPanels(1, 3));
        Assert.Equal((parent.Title, parent.Continuity, parent.Narrative), (draft.Title, draft.Continuity, draft.Narrative));
        Assert.Equal(new[] { 1, 2, 3 }, draft.Panels.Select(panel => panel.Number));
        Assert.Equal("CBA", string.Concat(draft.Panels.Select(panel => panel.Caption)));
        Assert.Equal(new[] { "Picture C.", "Picture B.", "Picture A." }, draft.Panels.Select(panel => panel.ImagePrompt));
        Assert.Same(parent.Panels[1], draft.Panels[1]);
        Assert.Equal("ABC", string.Concat(parent.Panels.Select(panel => panel.Caption)));
        Assert.Equal(parent.Panels, draft.SwapPanels(1, 3)!.Panels);
    }

    [Fact]
    public void Invalid_ordinals_or_parent_shape_do_not_create_a_revision()
    {
        var parent = ComicPanelMoveTests.Draft();
        Assert.Null(parent.SwapPanels(1, 1));
        Assert.Null(parent.SwapPanels(1, 4));
        Assert.Null(parent.SwapPanels(0, 3));
        Assert.Null((parent with { Panels = parent.Panels.Reverse().ToArray() }).SwapPanels(1, 3));
    }
}

public sealed class ComicPanelImageSwapTests
{
    [Fact]
    public void Contextual_editor_previews_and_saves_the_same_exact_visual_swap()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "PaRuX.App"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.ComicPanelEditor.cs"));
        Assert.Contains("if (canMove) field.Items.Add(T(\"Swap image descriptions with another panel", view);
        Assert.Contains("position.SelectedIndex = -1;", view);
        Assert.Contains("draft.ReviewPanelImageSwap(panel.SelectedIndex + 1, position.SelectedIndex + 1)", view);
        Assert.Contains("displayedSwap?.Format(ChatItalian)", view);
        Assert.Contains("confirmedSwap = confirmedAsSwap ? displayedSwap : null", view);
        Assert.Contains("confirmedVersion != swapReviewVersion", view);
        Assert.Contains("session.SavePreparedComicPanelImageSwap(selection, swap.First.Number, swap.Second.Number)", view);
        // 6b5bf9570: the root check moved into the one ownership predicate the confirmation uses.
        Assert.Contains("if (result == ContentDialogResult.Primary && OwnsEditor())", view);
        Assert.Contains("&& XamlRoot == root && trigger.XamlRoot == root && Visibility == Visibility.Visible", view);
        Assert.Contains("Volatile.Read(ref retired) == 0 && IsLoaded", view);
        Assert.Contains("session.ConversationChanged += Retire", view);
        Assert.Contains("Unloaded += OnUnloaded", view);
        Assert.DoesNotContain("SendAsync", view);

        string service = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        Assert.Contains("SwapPanelWith: other, SwapOnlyImagePrompts: true), incompatibleInput: false,\n"
            + "            discussionMode: _comicDiscussion, expectedDraft: selection", service.Replace("\r\n", "\n"));
        Assert.Contains("expectedDraft.Matches(owner, parent, pin, currentImage?.Id, currentDigest)", service);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", service);
    }

    [Theory]
    [InlineData("Swap image descriptions for comic panels 1 and 3.")]
    [InlineData("Scambia le descrizioni delle vignette 1 e 3 del fumetto")]
    public void Exact_bilingual_description_swap_is_a_literal_revision(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.True(command.Valid && command.EditsPanels && command.RevisesSavedDraft);
        Assert.False(command.RevisesText || command.Discuss);
        Assert.True(command.SwapOnlyImagePrompts);
        Assert.Equal(1, command.Count);
        Assert.Equal(3, command.SwapPanelWith);
    }

    [Theory]
    [InlineData("Swap image descriptions for comic panels 2 and 2")]
    [InlineData("Swap image descriptions for comic panels 1 and 13")]
    [InlineData("Swap image descriptions for comic panels 1 and 3 then publish")]
    [InlineData("Scambia le descrizioni delle vignette 1 e 0 del fumetto")]
    public void Malformed_explicit_description_swap_does_not_fall_through(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.False(command.Valid);
        Assert.True(command.EditsPanels);
    }

    [Fact]
    public void General_chat_is_not_claimed()
    {
        Assert.Null(ComicStoryChat.Parse("How do I swap image descriptions for comic panels?"));
        Assert.Null(ComicStoryChat.Parse("Scambia le descrizioni delle vignette della presentazione"));
    }

    [Theory]
    [InlineData(false, "Panel", "Current description: ", "After the swap: ")]
    [InlineData(true, "Vignetta", "Descrizione attuale: ", "Dopo lo scambio: ")]
    public void Preview_shows_both_exact_before_and_after_values_without_moving_captions(
        bool italian, string panel, string current, string after)
    {
        var parent = ComicPanelMoveTests.Draft();
        var preview = Assert.IsType<ComicPanelImageSwapReview>(parent.ReviewPanelImageSwap(1, 3));
        Assert.Equal($"{panel} 1: A\n{current}Picture A.\n{after}Picture C.\n\n"
            + $"{panel} 3: C\n{current}Picture C.\n{after}Picture A.", preview.Format(italian));
        var result = Assert.IsType<ComicStoryDraft>(parent.SwapPanelImagePrompts(1, 3));
        Assert.Equal(preview.Second.ImagePrompt, result.Panels[0].ImagePrompt);
        Assert.Equal(preview.First.ImagePrompt, result.Panels[2].ImagePrompt);
        Assert.Equal(preview.First.Caption, result.Panels[0].Caption);
        Assert.Equal(preview.Second.Caption, result.Panels[2].Caption);
        Assert.Same(parent.Panels[1], result.Panels[1]);
    }

    [Fact]
    public void Description_swap_keeps_dialogue_and_unrelated_panel()
    {
        var operation = typeof(ComicStoryDraft).GetMethod("SwapPanelImagePrompts", new[] { typeof(int), typeof(int) });
        Assert.NotNull(operation);
        var parent = ComicPanelMoveTests.Draft();
        var updated = Assert.IsType<ComicStoryDraft>(operation.Invoke(parent, new object[] { 1, 3 }));
        Assert.Equal((parent.Title, parent.Continuity, parent.Narrative), (updated.Title, updated.Continuity, updated.Narrative));
        Assert.Equal("ABC", string.Concat(updated.Panels.Select(panel => panel.Caption)));
        Assert.Equal(new[] { 1, 2, 3 }, updated.Panels.Select(panel => panel.Number));
        Assert.Equal(new[] { "Picture C.", "Picture B.", "Picture A." }, updated.Panels.Select(panel => panel.ImagePrompt));
        Assert.True(updated.IsValid(3));
        Assert.Same(parent.Panels[1], updated.Panels[1]);
        Assert.Equal("Picture A.", parent.Panels[0].ImagePrompt);
        Assert.Null(operation.Invoke(parent, new object[] { 1, 1 }));
        Assert.Null(operation.Invoke(parent, new object[] { 1, 4 }));
    }
}
