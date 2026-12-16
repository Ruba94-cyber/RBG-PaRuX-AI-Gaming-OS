using System.Buffers.Binary;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryNarrationRestoreTests
{
    [Theory]
    [InlineData("Restore narration for storyboard scene 2.", "narration-restore", 2)]
    [InlineData("Ripristina la narrazione della scena 1 dello storyboard", "narration-restore", 1)]
    [InlineData("Restore narration for storyboard scene 13.", "invalid", 0)]
    [InlineData("Restore the previous narration for storyboard scene 2.", "narration-restore-previous", 2)]
    [InlineData("Ripristina la narrazione precedente della scena 1 dello storyboard", "narration-restore-previous", 1)]
    [InlineData("Restore the previous narration for storyboard scene 13.", "invalid", 0)]
    public void Normal_chat_names_the_exact_current_scene_without_a_file_path(string text, string operation, int number)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, number), (command.Operation, command.Number));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can you " + text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public async Task Prior_track_can_replace_an_edited_track_without_rewriting_either_wav_or_toggling()
    {
        using var root = new Fixture();
        var story = new Story();
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        string folder = StoryNarrationWav.ScopedDirectory(root.Root, target);
        byte[] initialBytes = Wave(), editedBytes = Wave();
        editedBytes[^1]++;
        var initial = await StoryNarrationWav.SaveAsync(folder, StoryNarrationWav.Parse(initialBytes), default);
        var edited = await StoryNarrationWav.SaveAsync(folder, StoryNarrationWav.Parse(editedBytes), default);
        story.Attach(initial.Receipt);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1, replacing: true));
        story.Attach(edited.Receipt);
        var chat = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(story.Chat))!;
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(chat, 1));
        var plan = Assert.IsType<ChatCharacterReferencePolicy.NarrationRestore>(
            ChatCharacterReferencePolicy.CaptureNarrationRestore(chat, 1, replacing: true));
        Assert.Equal(initial.Receipt, plan.Receipt);
        await StoryNarrationWav.VerifyRestoreAsync(root.Root, chat, plan, default);
        Assert.Equal(edited.Receipt, ChatCharacterReferencePolicy.ActiveNarration(chat, target)?.CharacterStoryNarration);
        await File.WriteAllBytesAsync(initial.FullPath, editedBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.VerifyRestoreAsync(root.Root, chat, plan, default));
        await File.WriteAllBytesAsync(initial.FullPath, initialBytes);

        Attach(chat, target, plan.Receipt);
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Equal(initial.Receipt, ChatCharacterReferencePolicy.ActiveNarration(reopened, target)?.CharacterStoryNarration);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(reopened, 1, replacing: true));
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationRestore(chat, plan));
        Assert.Equal(initialBytes, await File.ReadAllBytesAsync(initial.FullPath));
        Assert.Equal(editedBytes, await File.ReadAllBytesAsync(edited.FullPath));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void Edited_track_restore_does_not_skip_a_detach_or_treat_identical_audio_as_a_previous_track()
    {
        var story = new Story();
        var one = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        var two = one with { AssetId = Guid.NewGuid().ToString("N"), Sha256 = new string('B', 64) };
        story.Attach(one);
        story.Detach();
        story.Attach(two);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1, replacing: true));
        story.Attach(two with { AssetId = Guid.NewGuid().ToString("N") });
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1, replacing: true));
    }

    [Fact]
    public async Task Detached_narration_reopens_and_verifies_without_making_another_file()
    {
        using var root = new Fixture();
        var story = new Story();
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        string folder = StoryNarrationWav.ScopedDirectory(root.Root, target);
        var source = await StoryNarrationWav.SaveAsync(folder, StoryNarrationWav.Parse(Wave()), default);
        story.Attach(source.Receipt);
        story.Detach();
        var chat = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(story.Chat))!;
        var plan = Assert.IsType<ChatCharacterReferencePolicy.NarrationRestore>(ChatCharacterReferencePolicy.CaptureNarrationRestore(chat, 1));
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(chat, target));
        await StoryNarrationWav.VerifyRestoreAsync(root.Root, chat, plan, default);
        Assert.Equal(new[] { source.FullPath }, Directory.GetFiles(folder));
        Assert.Equal(Wave(), await File.ReadAllBytesAsync(source.FullPath));
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationRestore(chat, plan));
        Attach(chat, target, plan.Receipt);
        Assert.Equal(source.Receipt, ChatCharacterReferencePolicy.ActiveNarration(chat, target)?.CharacterStoryNarration);
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationRestore(chat, plan));
    }

    [Fact]
    public async Task Cancelling_or_changing_the_verified_detached_wav_never_restores_it()
    {
        using var root = new Fixture();
        var story = new Story();
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        var source = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.Root, target),
            StoryNarrationWav.Parse(Wave()), default);
        story.Attach(source.Receipt);
        story.Detach();
        var plan = ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1)!;

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StoryNarrationWav.VerifyRestoreAsync(root.Root, story.Chat, plan, cancelled.Token));
        byte[] changed = Wave();
        changed[^1]++;
        File.WriteAllBytes(source.FullPath, changed);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.VerifyRestoreAsync(root.Root, story.Chat, plan, default));
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(story.Chat, plan.Target));
    }

    [Fact]
    public void Stale_revision_new_marker_or_malformed_receipt_does_not_restore_an_earlier_track()
    {
        var story = new Story();
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        var receipt = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        story.Attach(receipt);
        story.Detach();
        var plan = ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1)!;
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(ConversationBranching.Duplicate(story.Chat), 1));
        story.Attach(receipt with { SizeBytes = 47 });
        story.Detach();
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1));
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationRestore(story.Chat, plan));
        story.Append("user", ChatCharacterReferencePolicy.StoryEdit, "First | Revised | Sit", target.ScopeId, target.SceneId);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Earlier_restore_does_not_follow_a_reordered_scene_or_a_reopened_board(bool reopen)
    {
        using var root = new Fixture();
        var story = new Story();
        var original = ChatCharacterReferencePolicy.ReadStoryboard(story.Chat)!;
        story.Append("user", ChatCharacterReferencePolicy.StoryScene, "Second | Rain | Stop", original.ScopeId);
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        var saved = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.Root, target),
            StoryNarrationWav.Parse(Wave()), default);
        story.Attach(saved.Receipt);
        story.Detach();
        var before = Assert.IsType<ChatCharacterReferencePolicy.NarrationRestore>(
            ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1));
        await StoryNarrationWav.VerifyRestoreAsync(root.Root, story.Chat, before, default);
        story.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Unrelated ordinary turn." });
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationRestore(story.Chat, before));

        int nextPosition;
        if (reopen)
        {
            var close = story.Append("user", ChatCharacterReferencePolicy.StoryClose, "close", original.ScopeId);
            close.CharacterStoryLifecycleParentId = original.ScopeId;
            Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(story.Chat));
            var opened = story.Append("user", ChatCharacterReferencePolicy.StoryReopen, "reopen", original.ScopeId);
            opened.CharacterStoryLifecycleParentId = close.MessageId;
            opened.CharacterReferenceDigest = story.Chat.Messages[0].CharacterReferenceDigest;
            Assert.Equal(opened.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(story.Chat)!.ReopenedById);
            nextPosition = 1;
        }
        else
        {
            story.Append("user", ChatCharacterReferencePolicy.StoryMove, "2", original.ScopeId, target.SceneId);
            nextPosition = 2;
            Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationRestore(story.Chat, 1));
        }

        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationRestore(story.Chat, before));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.VerifyRestoreAsync(root.Root, story.Chat, before, default));
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(story.Chat, target));

        var reloaded = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(story.Chat))!;
        var fresh = Assert.IsType<ChatCharacterReferencePolicy.NarrationRestore>(
            ChatCharacterReferencePolicy.CaptureNarrationRestore(reloaded, nextPosition));
        Assert.Equal(target, fresh.Target);
        Assert.Equal(saved.Receipt, fresh.Receipt);
        await StoryNarrationWav.VerifyRestoreAsync(root.Root, reloaded, fresh, default);
        Assert.Equal(Wave(), await File.ReadAllBytesAsync(saved.FullPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(saved.FullPath)!));
    }

    [Fact]
    public void Bounded_transcript_rechecks_active_narration_before_skipping_an_already_drawn_row()
    {
        const string target = "src/PaRuX.App/Views/ChatView.RenderWindow.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, target)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, target));
        const string method = "private void PaintMessageAddedWindowed(";
        int start = view.IndexOf(method, StringComparison.Ordinal);
        int end = view.IndexOf("private void RebuildMessagesWindowed(", start, StringComparison.Ordinal);
        string handler = view[start..end];
        int check = handler.IndexOf("StopStaleStoryNarration();", StringComparison.Ordinal);
        int skip = handler.IndexOf("_contentPanels.ContainsKey(message)", StringComparison.Ordinal);
        Assert.True(check >= 0 && check < skip);
        Assert.Contains("ChatSession.Current.MessageAdded += OnMessageAddedWindowed;", view);
    }

    [Fact]
    public async Task Read_only_scene_summary_distinguishes_detached_unconfirmed_and_missing_narration()
    {
        using var root = new Fixture();
        var story = new Story();
        var board = ChatCharacterReferencePolicy.ReadStoryboard(story.Chat)!;
        story.Append("user", ChatCharacterReferencePolicy.StoryScene, "Second | Rain | Wait", board.ScopeId);
        board = ChatCharacterReferencePolicy.ReadStoryboard(story.Chat)!;
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        var saved = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.Root, target),
            StoryNarrationWav.Parse(Wave()), default);

        var missing = ChatCharacterReferencePolicy.RecordedSceneNarration.Missing;
        var unconfirmed = ChatCharacterReferencePolicy.RecordedSceneNarration.Unconfirmed;
        Assert.Equal((missing, (double?)null), Review(story.Chat, 1));
        story.Attach(saved.Receipt);
        Assert.Equal((ChatCharacterReferencePolicy.RecordedSceneNarration.Recorded, (double?)1 / 24000), Review(story.Chat, 1));
        Assert.Equal((missing, (double?)null), Review(story.Chat, 2));
        story.Detach();
        var reloaded = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(story.Chat))!;
        Assert.Equal((ChatCharacterReferencePolicy.RecordedSceneNarration.Detached, (double?)1 / 24000), Review(reloaded, 1));
        story.Attach(saved.Receipt with { SizeBytes = saved.Receipt.SizeBytes + 1 });
        Assert.Equal((unconfirmed, (double?)null), Review(story.Chat, 1));
        story.Detach();
        Assert.Equal((ChatCharacterReferencePolicy.RecordedSceneNarration.Detached, (double?)null), Review(story.Chat, 1));
        Assert.Equal((unconfirmed, (double?)null), Review(ConversationBranching.Duplicate(story.Chat), 1));
        Assert.Equal(Wave(), await File.ReadAllBytesAsync(saved.FullPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(saved.FullPath)!));

        (ChatCharacterReferencePolicy.RecordedSceneNarration, double?) Review(Conversation chat, int number) =>
            ChatCharacterReferencePolicy.ReviewStoryboardSceneNarration(chat, board, board.Scenes[number - 1], number);
    }

    private static byte[] Wave()
    {
        byte[] wave = new byte[46];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4), 38);
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(24), 24_000);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(28), 48_000);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(34), 16);
        "data"u8.CopyTo(wave.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(40), 2);
        wave[^2] = 3;
        return wave;
    }

    private static void Attach(Conversation chat, ChatCharacterReferencePolicy.NarrationTarget target, StoryNarrationReceipt receipt) =>
        chat.Messages.Add(new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = chat.Id,
            Role = "assistant", Content = "Narration", CharacterReferenceAction = ChatCharacterReferencePolicy.StoryNarration,
            CharacterStoryScopeId = target.ScopeId, CharacterStorySceneId = target.RevisionId, CharacterStoryNarration = receipt });

    private sealed class Story
    {
        internal Conversation Chat { get; } = new();
        internal Story()
        {
            Append("user", ChatCharacterReferencePolicy.Pin, "Pin").CharacterReferenceDigest = new string('a', 64);
            string scope = Append("user", ChatCharacterReferencePolicy.StoryStart, "Local story").MessageId!;
            Append("user", ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Walk", scope);
        }
        internal void Attach(StoryNarrationReceipt receipt) =>
            ChatStoryNarrationRestoreTests.Attach(Chat, ChatCharacterReferencePolicy.MakeNarrationTarget(Chat, 1)!, receipt);
        internal void Detach()
        {
            var target = ChatCharacterReferencePolicy.MakeNarrationTarget(Chat, 1)!;
            Append("assistant", ChatCharacterReferencePolicy.StoryNarrationClear, "Detach", target.ScopeId, target.RevisionId);
        }
        internal ChatMessage Append(string role, string action, string content, string? scope = null, string? revision = null)
        {
            var message = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = Chat.Id,
                Role = role, Content = content, CharacterReferenceAction = action,
                CharacterStoryScopeId = scope, CharacterStorySceneId = revision };
            Chat.Messages.Add(message);
            return message;
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("parux-narration-restore-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
