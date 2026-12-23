using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicStoryDirectTextEditorTests
{
    [Theory]
    [InlineData(ComicStoryTextField.Title, "The return")]
    [InlineData(ComicStoryTextField.Narrative, "She discovers the train has gone.")]
    [InlineData(ComicStoryTextField.Continuity, "The same red coat and lamp.")]
    public void Direct_edit_changes_only_one_field_and_preserves_every_original_panel(ComicStoryTextField field, string replacement)
    {
        ComicStoryDraft original = CreateDraft();
        var next = Assert.IsType<ComicStoryDraft>(original.EditStoryText(field, replacement));
        Assert.Equal(field == ComicStoryTextField.Title ? replacement : original.Title, next.Title);
        Assert.Equal(field == ComicStoryTextField.Narrative ? replacement : original.Narrative, next.Narrative);
        Assert.Equal(field == ComicStoryTextField.Continuity ? replacement : original.Continuity, next.Continuity);
        Assert.NotSame(original.Panels, next.Panels);
        Assert.Same(original.Panels[0], next.Panels[0]);
        Assert.Same(original.Panels[1], next.Panels[1]);
        Assert.Equal(CreateDraft().Title, original.Title);
        Assert.Equal(CreateDraft().Narrative, original.Narrative);
        Assert.Equal(CreateDraft().Continuity, original.Continuity);
    }

    [Theory]
    [InlineData(ComicStoryTextField.Title, "Original")]
    [InlineData(ComicStoryTextField.Narrative, "A story.")]
    [InlineData(ComicStoryTextField.Continuity, "Red coat.")]
    [InlineData(ComicStoryTextField.Title, "***")]
    [InlineData(ComicStoryTextField.Narrative, "Line one\nLine two")]
    [InlineData(ComicStoryTextField.Continuity, "")]
    [InlineData((ComicStoryTextField)99, "Refuse an invalid field")]
    public void Direct_edit_refuses_invalid_or_unchanged_values(ComicStoryTextField field, string replacement)
    {
        Assert.Null(CreateDraft().EditStoryText(field, replacement));
    }

    [Fact]
    public void Composer_has_no_new_command_and_current_story_editor_uses_the_captured_scope_before_local_save()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "PaRuX.App"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.xaml.cs"));
        int context = view.IndexOf("message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft && message.ComicStory is not null", StringComparison.Ordinal);
        int action = view.IndexOf("editStory.Click += async (_, _) => await ShowComicStoryTextEditorAsync(message, editStory);", StringComparison.Ordinal);
        Assert.True(context >= 0 && action > context && action - context < 3500);

        string editor = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.ComicStoryTextEditor.cs"));
        Assert.Contains("session.PrepareComicPanelEdit(message) is not { } selection", editor);
        Assert.Contains("changes.ApplyTo(draft) is not null", editor);
        int primary = editor.IndexOf("dialog.PrimaryButtonClick", StringComparison.Ordinal);
        int accept = editor.IndexOf("result != ContentDialogResult.Primary || !OwnsConfirmedReview()", StringComparison.Ordinal);
        int save = editor.IndexOf("session.SavePreparedComicStoryTextChanges(selection, accepted, OwnsConfirmedReview)", StringComparison.Ordinal);
        Assert.True(primary >= 0 && accept > primary && save > accept);
        Assert.Contains("XamlRoot == root && trigger.XamlRoot == root", editor);
        Assert.Contains("accepted == CurrentChanges()", editor);
        Assert.Contains("bool OwnsConfirmedReview() => OwnsReview() && selected >= 0", editor);
        Assert.DoesNotContain("SendAsync", editor);

        string service = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        Assert.Contains("discussionMode: _comicDiscussion, expectedDraft: selection", service);
        Assert.Contains("expectedDraft.Matches(owner, parent, pin, currentImage?.Id, currentDigest)", service);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", service);
        int start = service.IndexOf("private bool ApplyLiteralComicPanelEdit", StringComparison.Ordinal);
        int gate = service.IndexOf("lock (_persistGate)", start, StringComparison.Ordinal);
        int review = service.IndexOf("!PreparedReviewCurrent()", gate, StringComparison.Ordinal);
        Assert.True(start >= 0 && gate > start && review > gate);
        Assert.Contains("PublishWholeSceneEditRow(new(owner, ownerId, ownerRevision, revision, request))", service);
    }

    [Fact]
    public void Reset_only_restores_the_selected_scratch_field_and_retires_confirmed_value()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ComicStoryTextEditor.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("reset.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("dialog.PrimaryButtonClick", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string reset = view[start..end];
        Assert.Contains("!OwnsReview() || !reset.IsEnabled", reset);
        Assert.Contains("confirmed = null;", reset);
        Assert.Contains("replacements[selected] = original[selected];", reset);
        Assert.Contains("box.Text = original[selected];", reset);
        Assert.DoesNotContain("SavePrepared", reset);
        Assert.Contains("session.ConversationChanged += Retire", view);
        Assert.Contains("trigger.Unloaded += RetireOnUnload", view);
        Assert.Contains("trigger.UnregisterPropertyChangedCallback", view);
    }

    [Fact]
    public void All_changed_fields_are_reviewed_and_saved_to_one_parent_revision()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ComicStoryTextEditor.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string refresh = view.Split("void RefreshActions()", StringSplitOptions.None)[1]
            .Split("field.SelectionChanged", StringSplitOptions.None)[0];
        Assert.Contains("dialog.IsPrimaryButtonEnabled = false;", refresh);
        Assert.Contains("for (int i = 0; i < replacements.Length; i++)", refresh);
        Assert.Contains("fieldLabels[i]", refresh);
        Assert.Contains("original[i]", refresh);
        Assert.Contains("replacement", refresh);
        Assert.Contains("T(\"Before: \", \"Prima: \")", refresh);
        Assert.Contains("T(\"After: \", \"Dopo: \")", refresh);
        Assert.Contains("if (changes.ApplyTo(draft) is not null)", refresh);
        Assert.Contains("box.Text = replacements[selected]", view);
        Assert.Contains("accepted == CurrentChanges()", view);
        Assert.DoesNotContain("OtherScratchField", view);

        string service = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        Assert.Contains("ownsPreparedStoryReview: ownsReview, preparedStoryChanges: changes", service);
        Assert.Contains("ComicStoryBatchFields = preparedStoryChanges?.FieldMask", service);
        Assert.Contains("ComicStoryBatchFields = target.ComicStoryBatchFields", service);
        string transaction = service.Split("private bool ApplyLiteralComicPanelEdit", StringSplitOptions.None)[1]
            .Split("if (ownsPreparedStoryReview is not null)", StringSplitOptions.None)[0];
        Assert.Contains("CharacterStoryPromptEditId = parentId", transaction);
        Assert.Contains("owner.Messages.Add(request)", transaction);
        Assert.Contains("owner.Messages.Add(revision)", transaction);
        Assert.Contains("if (PreparedReviewCurrent() && (!duplicatePanel || OwnsDuplicateVisit()))", transaction);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", transaction);
        Assert.Contains("if (!saved)", transaction);
        Assert.Contains("owner.Messages.Remove(revision)", transaction);
        Assert.Contains("owner.Messages.Remove(request)", transaction);
    }

    [Fact]
    public void Atomic_changes_keep_panel_instances_and_leave_the_original_untouched()
    {
        var before = CreateDraft();
        var changes = new ComicStoryTextChanges("Returning home", "The last train arrived early.", null);
        var after = Assert.IsType<ComicStoryDraft>(changes.ApplyTo(before));
        Assert.Equal(ComicStoryTextChanges.TitleField | ComicStoryTextChanges.NarrativeField, changes.FieldMask);
        Assert.Equal("Returning home", after.Title);
        Assert.Equal("The last train arrived early.", after.Narrative);
        Assert.Equal(before.Continuity, after.Continuity);
        Assert.Equal(before.Panels, after.Panels);
        Assert.NotSame(before.Panels, after.Panels);
        Assert.Same(before.Panels[0], after.Panels[0]);
        Assert.Same(before.Panels[1], after.Panels[1]);
        Assert.Equal("Original", before.Title);
        Assert.Equal("A story.", before.Narrative);
    }

    [Theory]
    [InlineData("***", "A different story.", null)]
    [InlineData("A new title", "A different story.", "")]
    [InlineData("A new title", "Two\nlines", null)]
    [InlineData("Original", "A different story.", null)]
    [InlineData(null, null, null)]
    public void A_noop_or_any_invalid_field_refuses_the_whole_revision(string? title, string? narrative, string? notes)
    {
        var before = CreateDraft();
        Assert.Null(new ComicStoryTextChanges(title, narrative, notes).ApplyTo(before));
        Assert.Equal("Original", before.Title);
        Assert.Equal("A story.", before.Narrative);
        Assert.Equal("Red coat.", before.Continuity);
    }

    private static ComicStoryDraft CreateDraft() => new("Original", "A story.", "Red coat.",
        [new(1, "First scene", "A quiet platform."), new(2, "Second scene", "The last train.")]);
}
