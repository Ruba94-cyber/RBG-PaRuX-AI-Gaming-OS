using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryDirectionCopyTests
{
    [Theory]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 2.")]
    [InlineData("Copia la regia visiva dalla scena 1 alla scena 2 dello storyboard")]
    public void Literal_direction_command_names_two_distinct_scenes(string text) =>
        Assert.Equal(new StoryCommand("direction-copy", string.Empty, 1, 2), TrySceneDirectionCopyFollowUp(text));

    [Theory]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 1")]
    [InlineData("Copy visual direction from storyboard scene 01 to scene 2")]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 99")]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 2 and render")]
    [InlineData("Copy visual direction from storyboard scene")]
    [InlineData("Copy visual direction from storyboard scene 1 to scene 2\nextra")]
    public void Invalid_explicit_directions_do_not_become_generic_requests(string text) =>
        Assert.Equal("invalid", TrySceneDirectionCopyFollowUp(text)?.Operation);

    [Theory]
    [InlineData("Can you copy visual direction from storyboard scene 1 to scene 2?")]
    [InlineData("Explain how to copy visual direction from storyboard scene 1 to scene 2.")]
    public void Questions_are_not_scene_mutations(string text) =>
        Assert.Null(TrySceneDirectionCopyFollowUp(text));

    [Fact]
    public void Policy_preserves_title_with_both_source_prompts_and_rejects_stale_visible_board()
    {
        var (owner, _, image) = Board("generated-placeholder.png");
        var reviewed = ReadStoryboard(owner)!;
        var cmd = new StoryCommand("direction-copy", string.Empty, 1, 2);
        Assert.Equal((SceneDuplicateAdmission.Allowed, "Destination | Luma wears a blue scarf | Pan left"),
            PrepareSceneDirectionCopy(owner, reviewed, cmd, image, Digest, null));
        Add(owner, StoryEdit, "Source | A different scarf | Pan left", reviewed.ScopeId, reviewed.Scenes[0].Id);
        Assert.Equal(SceneDuplicateAdmission.ChangedBoard,
            PrepareSceneDirectionCopy(owner, reviewed, cmd, image, Digest, null).Admission);
        Assert.Equal(SceneDuplicateAdmission.MissingScene,
            PrepareSceneDirectionCopy(owner, ReadStoryboard(owner)!, cmd with { Destination = 3 }, image, Digest, null).Admission);
    }

    [Fact]
    public void Direction_copy_matches_durable_history_before_staging_and_publishes_only_after_guarded_save()
    {
        string source = ReadSource("ChatSession.StoryDirection.cs");
        int captured = source.IndexOf("CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)", StringComparison.Ordinal);
        int matched = source.IndexOf("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", StringComparison.Ordinal);
        int staged = source.IndexOf("owner.Messages.Add(edit);", StringComparison.Ordinal);
        int saved = source.IndexOf("HistoryStore.SaveStoryboardDirectionCopy(owner, checkpoint, board, expected, fields)", StringComparison.Ordinal);
        int eventIndex = source.IndexOf("MessageAdded?.Invoke(edit)", StringComparison.Ordinal);
        Assert.True(captured >= 0 && captured < matched && matched < staged && staged < saved && saved < eventIndex);
        Assert.Contains("ConversationRevision == revision", source);
        Assert.Contains("owner.Messages.Remove(notice); owner.Messages.Remove(edit);", source);
        Assert.DoesNotContain("HistoryStore.Save(owner", source);
    }

    [Fact]
    public void Copy_failures_are_local_notices_not_unconditional_history_writes()
    {
        string source = ReadSource("ChatSession.StoryDirection.cs");
        Assert.Contains("if (Current()) RecordStoryNotice(text, error, persist: false);", source);
        Assert.Contains("The open chat no longer matches the saved storyboard.", source);
        Assert.Contains("The direction copy could not be saved. Nothing was changed.", source);
    }

    [Fact]
    public void Direction_checkpoint_reserves_the_same_sqlite_row_and_checks_only_the_exact_staged_suffix()
    {
        string source = ReadSource("HistoryStore.cs");
        int start = source.IndexOf("internal static bool SaveStoryboardDirectionCopy(", StringComparison.Ordinal);
        int end = source.IndexOf("internal static bool SaveStoryboardReopen(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string save = source[start..end];
        Assert.Contains("SaveCore(conversation, localCheckpoint: true, checkpoint", save);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", save);
        Assert.Contains("MatchesNamedSceneEditPredecessor(candidate, durable, reviewed)", save);
        Assert.Contains("edit.MessageId == expected.RevisionId && edit.Content == fields", save);
        Assert.Contains("projected.Scenes.SequenceEqual", save);
        Assert.Contains("connection.BeginTransaction(deferred: false)", source);
        Assert.Contains("durable.Identity != checkpoint.Identity", source);
    }

    [Theory]
    [InlineData("Copy visual direction from storyboard scene named “Source” to scene named “Destination”.")]
    [InlineData("Copia la regia visiva dalla scena dello storyboard intitolata «Source» alla scena intitolata «Destination».")]
    public void Exact_names_bind_to_current_positions_and_keep_the_destination_title(string text)
    {
        var (owner, _, image) = Board("fixture.png");
        var original = ReadStoryboard(owner)!;
        Add(owner, StoryScene, "Third | Other still | Tilt", original.ScopeId);
        Add(owner, StoryMove, "3", original.ScopeId, original.Scenes[0].Id);
        var current = ReadStoryboard(owner)!;
        Assert.Equal("Source", current.Scenes[^1].Title);
        var named = Assert.IsType<StoryCommand>(TrySceneDirectionCopyFollowUp(text));
        Assert.Equal("direction-copy-named", named.Operation);
        Assert.Equal(Story, Parse(text, RouteKind.ChatNormal).Action);
        var bound = Assert.IsType<StoryCommand>(BindNamedDirectionCopy(current, named));
        Assert.Equal(new StoryCommand("direction-copy", string.Empty, 3, 1), bound);
        Assert.Equal((SceneDuplicateAdmission.Allowed, "Destination | Luma wears a blue scarf | Pan left"),
            PrepareSceneDirectionCopy(owner, current, bound, image, Digest, null));
    }

    [Fact]
    public void Canonical_accents_match_but_never_pick_an_ambiguous_title_or_the_same_scene()
    {
        var (owner, _, _) = Board("fixture.png");
        string scope = ReadStoryboard(owner)!.ScopeId!;
        Add(owner, StoryScene, "Caffè | Cup | Tilt", scope);
        var exact = new StoryCommand("direction-copy-named", "caffe\u0300", TargetTitle: "Destination");
        Assert.Equal(3, BindNamedDirectionCopy(ReadStoryboard(owner)!, exact)?.Number);
        Assert.Null(BindNamedDirectionCopy(ReadStoryboard(owner)!, exact with { TargetTitle = "Caffè" }));
        Assert.Null(BindNamedDirectionCopy(ReadStoryboard(owner)!, exact with { TargetTitle = "Destinatio" }));
        Add(owner, StoryScene, "CAFFE\u0300 | Cup | Pan", scope);
        Assert.Null(BindNamedDirectionCopy(ReadStoryboard(owner)!, exact));
    }

    [Theory]
    [InlineData("Copy visual direction from storyboard scene named Source to scene named Destination")]
    [InlineData("Copy visual direction from storyboard scene named “Source” to scene named “Destination” and render")]
    [InlineData("Copia la regia visiva dalla scena dello storyboard intitolata «Source» alla scena intitolata «Destination")]
    public void Malformed_named_imperative_stays_local_without_becoming_a_copy(string text)
    {
        Assert.Equal("invalid", TrySceneDirectionCopyFollowUp(text)?.Operation);
        Assert.Equal(Story, Parse(text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Named_questions_remain_plain_chat_and_named_writes_use_the_existing_guard()
    {
        Assert.Null(TrySceneDirectionCopyFollowUp("Copy visual direction from storyboard scene named “Source” to scene named “Destination”?"));
        string source = ReadSource("ChatSession.StoryDirection.cs");
        Assert.Contains("BindNamedDirectionCopy(board, named)", source);
        Assert.Contains("BindNamedDirectionCopy(liveBoard, named) != command", source);
        Assert.Contains("HistoryStore.SaveStoryboardDirectionCopy(owner, checkpoint, board, expected, fields)", source);
    }

    private static string ReadSource(string file)
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string source = Path.Combine(root.FullName, "src", "PaRuX.App", "Services", file);
            if (File.Exists(source)) return File.ReadAllText(source);
        }
        throw new FileNotFoundException(file);
    }

    private static readonly string Digest = new('a', 64);
    private static (Conversation Owner, ChatMessage Pin, ChatAttachment Image) Board(string path)
    {
        var owner = new Conversation();
        var pin = Add(owner, Pin, "pin");
        pin.CharacterReferenceDigest = Digest;
        var image = new ChatAttachment { LocalPath = path, FileName = Path.GetFileName(path), MediaType = "image/png", SizeBytes = 32 };
        pin.Attachments.Add(image);
        string scope = Add(owner, StoryStart, "Lighthouse").MessageId!;
        Add(owner, StoryScene, "Source | Luma wears a blue scarf | Pan left", scope);
        Add(owner, StoryScene, "Destination | Luma at sunset | Hold", scope);
        return (owner, pin, image);
    }

    private static ChatMessage Add(Conversation owner, string action, string body, string? scope = null, string? scene = null)
    {
        var row = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "user", Content = body,
            CharacterReferenceAction = action, CharacterReferenceOwnerId = owner.Id,
            CharacterStoryScopeId = scope, CharacterStorySceneId = scene };
        owner.Messages.Add(row);
        return row;
    }
}
