using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardWholeSceneEditTests
{
    internal static Conversation Fixture()
    {
        var chat = new Conversation();
        var pin = Add(chat, Pin, "Reference");
        pin.CharacterReferenceDigest = new string('a',64);
        pin.Attachments = [new() {LocalPath="lamp.png", MediaType="image/png",SizeBytes=80}];
        var board = Add(chat, StoryStart, "Lighthouse");
        Add(chat, StoryScene, "Porch | Dawn | Pan", board.MessageId);
        Add(chat, StoryScene, "Roof | Dusk | Hold", board.MessageId);
        return chat;
    }

    private static ChatMessage Add(Conversation chat, string kind, string content, string? scope = null)
    {
        var row = new ChatMessage {Role="user", MessageId=Guid.NewGuid().ToString("N"), Content=content,
            CharacterReferenceAction=kind, CharacterReferenceOwnerId=chat.Id, CharacterStoryScopeId=scope};
        chat.Messages.Add(row);
        return row;
    }

    [Fact]
    public void Title_only_entry_point_cannot_publish_success_before_the_exact_storyboard_save()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        Assert.Contains("""command.Operation is ("edit" or "rename-scene")""", session);
        Assert.DoesNotContain("Scene renamed. Its prompts and existing media were kept.", session);

        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int commit = source.IndexOf("private void CommitWholeStoryboardSceneEdit", StringComparison.Ordinal);
        Assert.True(commit >= 0);
        string method = source[commit..];
        Assert.Contains("PrepareSceneTitleChange(owner, board", method);
        Assert.Contains("current with { Title = proposed.Title }", method);
        int save = method.IndexOf(": HistoryStore.Save(owner, localCheckpoint);", StringComparison.Ordinal);
        int rollback = method.IndexOf("owner.Messages.Remove(edit);", StringComparison.Ordinal);
        int publish = method.IndexOf("PublishWholeSceneEditRow(new(owner", StringComparison.Ordinal);
        Assert.True(save >= 0 && save < rollback && rollback < publish);
        Assert.Contains("if (ownerId is null || !Current()) return;", method);
    }

    [Fact]
    public void Numbered_motion_entry_uses_one_durable_commit_and_a_visit_bound_nonrow_refusal()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        string entry = session[session.IndexOf("if (command.Operation == \"edit-motion\")", StringComparison.Ordinal)..];
        Assert.Contains("CommitWholeStoryboardSceneEdit(boardOwner, boardVisit, board, command);", entry[..entry.IndexOf("return;", StringComparison.Ordinal)]);
        Assert.DoesNotContain("command.Operation is \"edit-still\" or \"edit-motion\"", session);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int commit = source.IndexOf("private void CommitWholeStoryboardSceneEdit", StringComparison.Ordinal);
        int check = source.IndexOf("PrepareScenePromptChange(owner, board, command", commit, StringComparison.Ordinal);
        int save = source.IndexOf("HistoryStore.SaveWholeStoryboardMotionEdit", check, StringComparison.Ordinal);
        int rollback = source.IndexOf("owner.Messages.Remove(edit);", save, StringComparison.Ordinal);
        int refusal = source.IndexOf("if (numberedMotionEdit && error)", rollback, StringComparison.Ordinal);
        int publish = source.IndexOf("PublishNumberedMotionEditRefusal(refusal);", refusal, StringComparison.Ordinal);
        Assert.True(commit >= 0 && check > commit && save > check && rollback > save && refusal > rollback && publish > refusal);
        Assert.Contains("if (ownerId is null || !Current()) return;", source[refusal..publish]);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.StoryWholeSceneEdit.cs"));
        Assert.Contains("ShowTransientStatus(refusal.Text", view);
        Assert.Contains("OwnsComposerVisit(refusal.Owner, visit) && session.OwnsNumberedMotionEditRefusal(refusal)", view);
    }

    [Theory]
    [InlineData("Edit storyboard scene 1: New porch | Morning | Pan")]
    [InlineData("Modifica la scena 1 dello storyboard: New porch | Morning | Pan")]
    [InlineData("/character story edit 1 New porch | Morning | Pan")]
    public void Existing_normal_and_slash_entry_points_prepare_the_same_literal_edit(string input)
    {
        var route = Parse(input,RouteKind.ChatNormal,hasPin:true);
        Assert.Equal(Story,route.Action);
        Assert.Equal(new StoryCommand("edit","New porch | Morning | Pan",1),ParseStoryCommand(route.Prompt));
    }

    [Theory]
    [InlineData("Edit storyboard scene named \"Porch: dusk\": New porch | Morning | Pan", "Porch: dusk")]
    [InlineData("Modifica la scena dello storyboard intitolata «L’alba 🌅»: New porch | Morning | Pan", "L’alba 🌅")]
    [InlineData("/character story edit-named “Porch”: New porch | Morning | Pan", "Porch")]
    public void Exact_named_edits_carry_literal_fields_only(string input, string target)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, prompt) = Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(Story, action);
            var parsed = ParseStoryCommand(prompt);
            Assert.Equal(new StoryCommand(NamedSceneEdit, "New porch | Morning | Pan", TargetTitle: target), parsed);
        }
    }

    [Theory]
    [InlineData("Edit storyboard scene named \"Porch: New porch | Morning | Pan")]
    [InlineData("Edit storyboard scene named \"Porch\" and \"Roof\": New porch | Morning | Pan")]
    [InlineData("Edit storyboard scene named \"Porch\": New porch | Morning")]
    public void Malformed_explicit_named_edit_cannot_escape_to_an_ordinary_model(string input)
    {
        var (action, prompt) = Parse(input, RouteKind.ChatNormal, hasPin: false);
        Assert.Equal(Story, action);
        Assert.Equal("invalid", ParseStoryCommand(prompt).Operation);
    }

    [Theory]
    [InlineData("Change the still prompt for storyboard scene named \"Porch: dusk\": Moonlight on the water", "Porch: dusk")]
    [InlineData("Cambia la descrizione dell’immagine della scena dello storyboard intitolata «L’alba 🌅»: Moonlight on the water", "L’alba 🌅")]
    [InlineData("/character story edit-named-still “Porch”: Moonlight on the water", "Porch")]
    public void Named_still_edit_routes_locally_and_carries_only_the_literal_prompt(string input, string target)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, local) = Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(Story, action);
            Assert.True(IsNamedStoryboardSceneEditCommand(local));
            Assert.Equal(new StoryCommand(NamedSceneStillEdit, "Moonlight on the water", TargetTitle: target),
                ParseStoryCommand(local));
        }
    }

    [Theory]
    [InlineData("Change the still prompt for storyboard scene named \"Porch: Moonlight")]
    [InlineData("Change the still prompt for storyboard scene named \"Porch\" and \"Roof\": Moonlight")]
    [InlineData("Change the still prompt for storyboard scene named \"Porch\": Other title | Morning | Pan")]
    [InlineData("/character story edit-named-still \"Porch\": Moonlight\nthrough the window")]
    public void Malformed_named_still_edit_remains_local_and_grants_no_edit(string input)
    {
        var (action, local) = Parse(input, RouteKind.Image, false);
        Assert.Equal(Story, action);
        Assert.True(IsNamedStoryboardSceneEditCommand(local));
        Assert.Equal("invalid", ParseStoryCommand(local).Operation);
    }

    [Theory]
    [InlineData("Change the motion prompt for storyboard scene named \"Porch: dusk\": Push in slowly", "Porch: dusk")]
    [InlineData("Cambia la descrizione del movimento della scena dello storyboard intitolata «L’alba 🌅»: Push in slowly", "L’alba 🌅")]
    [InlineData("/character story edit-named-motion “Porch”: Push in slowly", "Porch")]
    public void Named_motion_edit_routes_locally_and_carries_only_the_literal_prompt(string input, string target)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, local) = Parse(input, RouteKind.Video, hasPin);
            Assert.Equal(Story, action);
            Assert.True(IsNamedStoryboardSceneEditCommand(local));
            Assert.Equal(new StoryCommand(NamedSceneMotionEdit, "Push in slowly", TargetTitle: target),
                ParseStoryCommand(local));
        }
    }

    [Theory]
    [InlineData("Change the motion prompt for storyboard scene named \"Porch: Push in slowly")]
    [InlineData("Change the motion prompt for storyboard scene named \"Porch\" and \"Roof\": Push in slowly")]
    [InlineData("Change the motion prompt for storyboard scene named \"Porch\": Other title | Morning | Pan")]
    [InlineData("/character story edit-named-motion \"Porch\": Pan\nthrough the window")]
    public void Malformed_named_motion_edit_never_falls_through_to_media_dispatch(string input)
    {
        var (action, local) = Parse(input, RouteKind.Video, false);
        Assert.Equal(Story, action);
        Assert.True(IsNamedStoryboardSceneEditCommand(local));
        Assert.Equal("invalid", ParseStoryCommand(local).Operation);
    }

    [Fact]
    public void Named_motion_edit_preserves_the_title_still_prompt_and_unaffected_scene()
    {
        var chat = Fixture();
        chat.Messages[2].Content = "Caffè | Dawn | Pan";
        var board = ReadStoryboard(chat)!;
        var (pin, digest) = ChooseEditSource(chat, null, 1024);
        var edit = new StoryCommand(NamedSceneMotionEdit, "Push in slowly", TargetTitle: "CAFFE\u0300");
        var duplicate = board with { Scenes = [board.Scenes[0], board.Scenes[1] with { Title = "CAFFE\u0300" }] };
        Assert.Null(BindNamedStoryboardMotionEdit(duplicate, edit, 1));
        Assert.Null(BindNamedStoryboardMotionEdit(board, edit, 2));
        Assert.Null(BindNamedStoryboardMotionEdit(board, edit with { TargetTitle = "Caffe" }, 1));
        var numbered = Assert.IsType<StoryCommand>(BindNamedStoryboardMotionEdit(board, edit, 1));
        Assert.Equal("Caffè|Dawn|Push in slowly", numbered.Text);
        var (admission, proposal) = PrepareWholeSceneEdit(chat, board, numbered, pin, digest, null);
        Assert.Equal(SceneDuplicateAdmission.Allowed, admission);
        Assert.Equal(("Caffè", "Dawn", "Push in slowly"), (proposal!.Title, proposal.Still, proposal.Motion));
        var marker = Add(chat, StoryEdit, numbered.Text, board.ScopeId);
        marker.CharacterStorySceneId = board.Scenes[0].Id;
        var updated = ReadStoryboard(chat)!;
        Assert.Equal(board.Scenes[0].Id, updated.Scenes[0].Id);
        Assert.NotEqual(board.Scenes[0].RevisionId, updated.Scenes[0].RevisionId);
        Assert.Equal(board.Scenes[1], updated.Scenes[1]);
        var comparison = CompareCurrentStoryPromptEdit(chat, updated);
        Assert.NotNull(comparison);
        Assert.Equal(new StoryPromptDifference(StoryPromptField.Motion, "Pan", "Push in slowly"), Assert.Single(comparison.Changes));
        Assert.Equal("Caffè | Dawn | Pan", chat.Messages[2].Content);
    }

    [Fact]
    public void Named_motion_uses_the_same_checkpoint_and_publishes_only_after_save()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int commit = source.IndexOf("private void CommitWholeStoryboardSceneEdit", StringComparison.Ordinal);
        int bind = source.IndexOf("BindNamedStoryboardMotionEdit(board, command, matches[0])", commit, StringComparison.Ordinal);
        int save = source.IndexOf("HistoryStore.SaveNamedStoryboardSceneEdit(owner, board, checkpoint!)", bind, StringComparison.Ordinal);
        int undo = source.IndexOf("owner.Messages.Remove(edit)", save, StringComparison.Ordinal);
        int publish = source.IndexOf("PublishWholeSceneEditRow(new(owner", undo, StringComparison.Ordinal);
        Assert.True(commit >= 0 && bind > commit && save > bind && undo > save && publish > undo);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", source[commit..bind]);
        Assert.DoesNotContain("StoryMediaClient", source[commit..]);
        Assert.DoesNotContain("RunTurnAsync", source[commit..]);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        Assert.Contains("IsNamedStoryboardSceneEditCommand(character.Prompt)", session);
        Assert.Contains("or ChatCharacterReferencePolicy.NamedSceneMotionEdit", session);
    }

    [Fact]
    public void Named_still_edit_replaces_one_prompt_preserving_the_prior_revision_and_other_scenes()
    {
        var chat = Fixture();
        var board = ReadStoryboard(chat)!;
        var (pin, digest) = ChooseEditSource(chat, null, 1024);
        var edit = new StoryCommand(NamedSceneStillEdit, "Moonlight", TargetTitle: "pOrCh");
        Assert.Null(BindNamedStoryboardStillEdit(board, edit, 2));
        var numbered = Assert.IsType<StoryCommand>(BindNamedStoryboardStillEdit(board, edit, 1));
        Assert.Equal("Porch|Moonlight|Pan", numbered.Text);
        var (admission, proposal) = PrepareWholeSceneEdit(chat, board, numbered, pin, digest, null);
        Assert.Equal(SceneDuplicateAdmission.Allowed, admission);
        Assert.Equal(("Porch", "Moonlight", "Pan"), (proposal!.Title, proposal.Still, proposal.Motion));
        Assert.Equal("Dawn", board.Scenes[0].Still);
        var first = board.Scenes[0];
        var marker = Add(chat, StoryEdit, numbered.Text, board.ScopeId);
        marker.CharacterStorySceneId = first.Id;
        var updated = ReadStoryboard(chat)!;
        Assert.Equal(first.Id, updated.Scenes[0].Id);
        Assert.NotEqual(first.RevisionId, updated.Scenes[0].RevisionId);
        Assert.Equal(board.Scenes[1], updated.Scenes[1]);
        var comparison = CompareCurrentStoryPromptEdit(chat, updated);
        Assert.NotNull(comparison);
        Assert.Equal(new StoryPromptDifference(StoryPromptField.Still, "Dawn", "Moonlight"), Assert.Single(comparison.Changes));
        Assert.Equal("Porch | Dawn | Pan", chat.Messages[2].Content);
    }

    [Fact]
    public void Named_still_edit_respects_normalized_exact_title_and_refuses_ambiguous_ordinals()
    {
        var chat = Fixture();
        chat.Messages[2].Content = "Caffè | Dawn | Pan";
        var board = ReadStoryboard(chat)!;
        var edit = new StoryCommand(NamedSceneStillEdit, "Moonlight", TargetTitle: "CAFFE\u0300");
        Assert.NotNull(BindNamedStoryboardStillEdit(board, edit, 1));
        var duplicate = board with { Scenes = [board.Scenes[0], board.Scenes[1] with { Title = "CAFFE\u0300" }] };
        Assert.Null(BindNamedStoryboardStillEdit(duplicate, edit, 1));
        Assert.Null(BindNamedStoryboardStillEdit(duplicate, edit, 2));
        Assert.Null(BindNamedStoryboardStillEdit(board, edit with { TargetTitle = "Caffe" }, 1));
    }

    [Fact]
    public void Named_still_uses_existing_exact_save_before_publishing_and_never_renders()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int commit = source.IndexOf("private void CommitWholeStoryboardSceneEdit", StringComparison.Ordinal);
        int bind = source.IndexOf("BindNamedStoryboardStillEdit(board, command, matches[0])", commit, StringComparison.Ordinal);
        int save = source.IndexOf("HistoryStore.SaveNamedStoryboardSceneEdit(owner, board, checkpoint!)", bind, StringComparison.Ordinal);
        int undo = source.IndexOf("owner.Messages.Remove(edit)", save, StringComparison.Ordinal);
        int publish = source.IndexOf("PublishWholeSceneEditRow(new(owner", undo, StringComparison.Ordinal);
        Assert.True(commit >= 0 && bind > commit && save > bind && undo > save && publish > undo);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", source[commit..bind]);
        Assert.DoesNotContain("StoryMediaClient", source[commit..]);
        Assert.DoesNotContain("RunTurnAsync", source[commit..]);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        Assert.Contains("IsNamedStoryboardSceneEditCommand(character.Prompt)", session);
        Assert.Contains("command.Operation is ChatCharacterReferencePolicy.NamedSceneEdit or ChatCharacterReferencePolicy.NamedSceneStillEdit", session);
    }

    [Theory]
    [InlineData("Rename storyboard scene named \"Porch: dusk\": Lantern lit", "Porch: dusk")]
    [InlineData("Rinomina la scena dello storyboard intitolata «L’alba 🌅»: Lantern lit", "L’alba 🌅")]
    [InlineData("/character story rename-named-scene “Porch”: Lantern lit", "Porch")]
    public void Named_title_change_is_local_and_carries_only_the_exact_target_title_and_replacement(string input, string target)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, local) = Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(Story, action);
            Assert.True(IsNamedStoryboardSceneEditCommand(local));
            Assert.Equal(new StoryCommand(NamedSceneTitleEdit, "Lantern lit", TargetTitle: target),
                ParseStoryCommand(local));
        }
    }

    [Theory]
    [InlineData("Rename storyboard scene named \"Porch: Dawn")]
    [InlineData("Rename storyboard scene named \"Porch\" and \"Roof\": Lantern lit")]
    [InlineData("Rename storyboard scene named \"Porch\": Lantern lit | Dawn | Pan")]
    [InlineData("Rename storyboard scene named \"Porch\": ")]
    public void Malformed_named_title_change_stays_local_without_granting_edit_authority(string input)
    {
        var (action, local) = Parse(input, RouteKind.ChatNormal, false);
        Assert.Equal(Story, action);
        Assert.True(IsNamedStoryboardSceneEditCommand(local));
        Assert.Equal("invalid", ParseStoryCommand(local).Operation);
    }

    [Fact]
    public void Exact_named_title_change_preserves_scene_and_media_revision_without_producing_a_prompt_edit()
    {
        var chat = Fixture();
        var board = ReadStoryboard(chat)!;
        var (pin, digest) = ChooseEditSource(chat, null, 1024);
        var command = new StoryCommand(NamedSceneTitleEdit, "Lantern lit", TargetTitle: "pOrCh");
        Assert.Null(BindNamedStoryboardTitleEdit(board, command, 2));
        var numbered = Assert.IsType<StoryCommand>(BindNamedStoryboardTitleEdit(board, command, 1));
        Assert.Equal("rename-scene", numbered.Operation);
        var (admission, fields) = PrepareSceneTitleChange(chat, board, numbered.Number, numbered.Text, pin, digest, null);
        Assert.Equal(SceneDuplicateAdmission.Allowed, admission);
        Assert.Equal("Lantern lit|Dawn|Pan", fields);
        var first = board.Scenes[0];
        var marker = Add(chat, StoryEdit, fields!, board.ScopeId);
        marker.CharacterStorySceneId = first.Id;
        var updated = ReadStoryboard(chat)!;
        Assert.Equal(first with { Title = "Lantern lit" }, updated.Scenes[0]);
        Assert.Equal(board.Scenes[1], updated.Scenes[1]);
        Assert.Null(CompareCurrentStoryPromptEdit(chat, updated)); // Same title-only policy as ordinal rename.
        Assert.Equal(1, Assert.Single(NamedSceneOrdinals(updated, "Lantern lit")));
        Assert.Empty(NamedSceneOrdinals(updated, "Porch"));
        Assert.Equal("Porch | Dawn | Pan", chat.Messages[2].Content);
    }

    [Fact]
    public void Named_title_change_refuses_canonical_aliases_and_preserves_known_render_resume_guard()
    {
        var chat = Fixture();
        chat.Messages[2].Content = "Caffè | Dawn | Pan";
        var board = ReadStoryboard(chat)!;
        var edit = new StoryCommand(NamedSceneTitleEdit, "Night", TargetTitle: "CAFFE\u0300");
        var bound = Assert.IsType<StoryCommand>(BindNamedStoryboardTitleEdit(board, edit, 1));
        var ambiguous = board with { Scenes = [board.Scenes[0], board.Scenes[1] with { Title = "CAFFE\u0300" }] };
        Assert.Null(BindNamedStoryboardTitleEdit(ambiguous, edit, 1));
        Assert.Null(BindNamedStoryboardTitleEdit(board, edit with { TargetTitle = "Caffe" }, 1));
        var (pin, digest) = ChooseEditSource(chat, null, 1024);
        var resume = Assert.IsType<StoryRenderResumeTicket>(SelectStoryRenderResume(chat, board, pin!, digest!, 1, true, 1024));
        Assert.Equal(SceneDuplicateAdmission.HasResume, PrepareSceneTitleChange(chat, board, bound.Number, bound.Text, pin, digest, resume).Admission);
    }

    [Fact]
    public void Named_title_change_reuses_the_existing_durable_comparison_and_never_uses_ordinary_sync_fallback()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int commit = source.IndexOf("private void CommitWholeStoryboardSceneEdit", StringComparison.Ordinal);
        int named = source.IndexOf("bool namedEdit = command.Operation == NamedSceneEdit || namedStillEdit || namedTitleEdit || namedMotionEdit;", commit, StringComparison.Ordinal);
        int bind = source.IndexOf("BindNamedStoryboardTitleEdit(board, command, matches[0])", named, StringComparison.Ordinal);
        int save = source.IndexOf("HistoryStore.SaveNamedStoryboardSceneEdit(owner, board, checkpoint!)", bind, StringComparison.Ordinal);
        Assert.True(commit >= 0 && named > commit && bind > named && save > bind);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", source[named..bind]);
        Assert.Contains("bool localCheckpoint = namedEdit || !titleOnly", source[bind..save]);
        Assert.Contains("current with { Title = proposed.Title }", source[bind..save]);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        Assert.Contains("IsNamedStoryboardSceneEditCommand(character.Prompt)", session);
        Assert.Contains("or ChatCharacterReferencePolicy.NamedSceneTitleEdit", session);
    }

    [Fact]
    public void Named_edit_needs_same_full_checkpoint_and_reference_identity()
    {
        var chat = Fixture();
        var board = ReadStoryboard(chat)!;
        var saved = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(chat))!;
        Assert.True(MatchesNamedSceneEditCheckpoint(chat, saved, board));
        chat.Messages[0].MessageId = Guid.NewGuid().ToString("N");
        Assert.False(MatchesNamedSceneEditCheckpoint(chat, saved, board));
        chat.Messages[0].MessageId = saved.Messages[0].MessageId;
        Add(chat, StoryRename, "Different title", board.ScopeId);
        Assert.False(MatchesNamedSceneEditCheckpoint(chat, saved, ReadStoryboard(chat)!));
        Assert.False(MatchesNamedSceneEditCheckpoint(chat, saved, board));
    }

    [Fact]
    public void Named_edit_compares_and_writes_the_predecessor_under_one_SQLite_reservation()
    {
        const string relative = "src/PaRuX.App/Services/HistoryStore.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("private static bool SaveCore", StringComparison.Ordinal);
        int start = source.IndexOf("connection.BeginTransaction(deferred: false)", begin, StringComparison.Ordinal);
        int compare = source.IndexOf("durable.Identity != checkpoint.Identity", start, StringComparison.Ordinal);
        int execute = source.IndexOf("command.ExecuteNonQuery()", compare, StringComparison.Ordinal);
        int commit = source.IndexOf("guardedWrite?.Commit()", execute, StringComparison.Ordinal);
        Assert.True(begin >= 0 && start > begin && compare > start && execute > compare && commit > execute);
        Assert.Contains("ReadNamedStoryboardCheckpoint(connection, candidate.Id, guardedWrite)", source[start..compare]);
        Assert.Contains("command.Transaction = guardedWrite", source[compare..execute]);
    }

    [Fact]
    public void Full_edit_admission_refuses_changed_displayed_board_and_current_resume()
    {
        var chat = Fixture();
        var board = ReadStoryboard(chat)!;
        var (pin,digest) = ChooseEditSource(chat,null,1024);
        var command = ParseStoryCommand("edit 1 A porch | Morning | Sweep");
        var resume = Assert.IsType<StoryRenderResumeTicket>(SelectStoryRenderResume(chat,board,pin!,digest!,1,true,1024));
        Assert.Equal(SceneDuplicateAdmission.HasResume,PrepareWholeSceneEdit(chat,board,command,pin,digest,resume).Admission);
        Assert.Equal(SceneDuplicateAdmission.Allowed,PrepareWholeSceneEdit(chat,board,command,pin,digest,null).Admission);
        Add(chat, StoryRename, "Changed title", board.ScopeId);
        Assert.Equal(SceneDuplicateAdmission.ChangedBoard,PrepareWholeSceneEdit(chat,board,command,pin,digest,null).Admission);
        Assert.Equal("Porch",ReadStoryboard(chat)!.Scenes[0].Title);
    }

    [Fact]
    public void Full_edit_branch_uses_exact_owner_revision_and_rollback_before_reporting()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string entry=File.ReadAllText(Path.Combine(root.FullName,"src/PaRuX.App/Services/ChatSession.cs"));
        string source=File.ReadAllText(Path.Combine(root.FullName,relative));
        Assert.Contains("CommitWholeStoryboardSceneEdit(boardOwner, boardVisit, board, command)",entry);
        Assert.Contains("revision != ConversationRevision",source);
        Assert.Contains("HistoryStore.ReadStoryRenderResume(owner)",source);
        Assert.Contains("projected.Scenes.SequenceEqual",source);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)",source);
        Assert.Contains("owner.Messages.Remove(edit)",source);
        Assert.DoesNotContain("StoryMediaClient",source);
        Assert.DoesNotContain("MessageAdded?.Invoke(",source);
        Assert.Contains("WholeSceneEditRowAdded?.Invoke(row)",source);
        Assert.Contains("ReferenceEquals(message, row.Message)",source);
        Assert.Contains("ReferenceEquals(message, row.CommittedEdit)",source);
        Assert.Contains("revision, notice, edit",source);
        string view = File.ReadAllText(Path.Combine(root.FullName,"src/PaRuX.App/Views/ChatView.StoryWholeSceneEdit.cs"));
        Assert.Contains("long visualRevision = Interlocked.Read(ref _dictationVisualRevision)",view);
        Assert.Contains("OwnsComposerVisit(row.Owner, visit)",view);
        int queue = view.IndexOf("_dispatcher.TryEnqueue",StringComparison.Ordinal);
        int postCheck = view.IndexOf("session.OwnsWholeSceneEditRow(row)",queue,StringComparison.Ordinal);
        int paint = view.IndexOf("PaintMessageAddedWindowed(row.Message, row.Owner)",queue,StringComparison.Ordinal);
        Assert.True(queue >= 0 && postCheck > queue && paint > postCheck);
        string mainView = File.ReadAllText(Path.Combine(root.FullName,"src/PaRuX.App/Views/ChatView.xaml.cs"));
        Assert.Contains("WholeSceneEditRowAdded += OnWholeSceneEditRowAdded",mainView);
    }
}
