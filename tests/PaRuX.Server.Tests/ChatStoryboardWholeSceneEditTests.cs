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
