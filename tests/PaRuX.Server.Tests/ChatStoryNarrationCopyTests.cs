using System.Buffers.Binary;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryNarrationCopyTests
{
    [Theory]
    [InlineData("Copy narration from storyboard scene 1 to scene 2.", "narration-copy", 1, 2)]
    [InlineData("Copia la narrazione dalla scena 2 alla scena 1 dello storyboard", "narration-copy", 2, 1)]
    [InlineData("Copy narration from storyboard scene 1 to scene 1", "invalid", 0, 0)]
    [InlineData("Copy narration from storyboard scene 1 to scene 13", "invalid", 0, 0)]
    public void The_intent_is_local_and_names_two_different_bounded_scenes(string text, string op, int from, int to)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((op, from, to), (command.Operation, command.Number, command.Destination));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can you " + text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public async Task Reopened_copy_reads_exact_verified_bytes_and_keeps_separate_scene_scopes()
    {
        using var root = new Fixture();
        var original = NewBoard();
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(original, 1)!;
        var source = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.Root, target),
            StoryNarrationWav.Parse(Wave()), default);
        Attach(original, target, source.Receipt);
        var chat = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(original))!;
        var plan = Assert.IsType<ChatCharacterReferencePolicy.NarrationCopy>(ChatCharacterReferencePolicy.CaptureNarrationCopy(chat, 1, 2));

        var audio = await StoryNarrationWav.ReadVerifiedCopyAsync(root.Root, chat, plan, default);
        string destination = StoryNarrationWav.ScopedDirectory(root.Root, plan.Destination);
        Assert.False(Directory.Exists(destination));
        var saved = await StoryNarrationWav.SaveAsync(destination, audio, default);
        Assert.NotEqual(source.FullPath, saved.FullPath);
        Assert.Equal(source.Receipt.Sha256, saved.Receipt.Sha256);
        Assert.Equal(Wave(), await File.ReadAllBytesAsync(source.FullPath));
        Assert.Equal(Wave(), await StoryNarrationWav.ReadVerifiedAsync(destination, saved.Receipt, default));
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationCopy(chat, plan));
        Attach(chat, plan.Destination, saved.Receipt);
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationCopy(chat, plan));
        Assert.NotNull(ChatCharacterReferencePolicy.ActiveNarration(chat, plan.Source));
    }

    [Fact]
    public async Task Source_tampering_cancellation_and_changed_marker_cannot_be_copied()
    {
        using var root = new Fixture();
        var chat = NewBoard();
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        var source = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.Root, target),
            StoryNarrationWav.Parse(Wave()), default);
        Attach(chat, target, source.Receipt);
        var plan = ChatCharacterReferencePolicy.CaptureNarrationCopy(chat, 1, 2)!;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StoryNarrationWav.ReadVerifiedCopyAsync(root.Root, chat, plan, cancelled.Token));

        byte[] bad = Wave();
        bad[^1]++;
        File.WriteAllBytes(source.FullPath, bad);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadVerifiedCopyAsync(root.Root, chat, plan, default));
        File.WriteAllBytes(source.FullPath, Wave());
        Attach(chat, target, source.Receipt with { });
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationCopy(chat, plan));
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadVerifiedCopyAsync(root.Root, chat, plan, default));
        Assert.False(Directory.Exists(StoryNarrationWav.ScopedDirectory(root.Root, plan.Destination)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reverify_source_after_staging_rejects_missing_or_replaced_bytes(bool remove)
    {
        using var root = new Fixture();
        var chat = NewBoard();
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        var source = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.Root, target),
            StoryNarrationWav.Parse(Wave()), default);
        Attach(chat, target, source.Receipt);
        var plan = ChatCharacterReferencePolicy.CaptureNarrationCopy(chat, 1, 2)!;
        var audio = await StoryNarrationWav.ReadVerifiedCopyAsync(root.Root, chat, plan, default);
        var staged = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.Root, plan.Destination),
            audio, default);
        await StoryNarrationWav.VerifyCopySourceAsync(root.Root, chat, plan, default);

        if (remove) File.Delete(source.FullPath);
        else
        {
            byte[] replacement = Wave();
            replacement[^2] = 4;
            File.WriteAllBytes(source.FullPath, replacement);
        }
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationCopy(chat, plan));
        var error = await Record.ExceptionAsync(() => StoryNarrationWav.VerifyCopySourceAsync(root.Root, chat, plan, default));
        Assert.True(error is IOException or InvalidDataException);
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(chat, plan.Destination));
        Assert.Equal(Wave(), File.ReadAllBytes(staged.FullPath));
    }

    [Fact]
    public void New_target_revision_or_malformed_existing_narration_refuses_copy_and_forks_inherit_nothing()
    {
        var chat = NewBoard();
        var source = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        var destination = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 2)!;
        var receipt = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        Attach(chat, source, receipt);
        var plan = ChatCharacterReferencePolicy.CaptureNarrationCopy(chat, 1, 2)!;
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationCopy(ConversationBranching.Duplicate(chat), 1, 2));
        Attach(chat, destination, receipt with { SizeBytes = 47 });
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationCopy(chat, plan));
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationCopy(chat, 1, 2));
        Append(chat, "user", ChatCharacterReferencePolicy.StoryEdit, "Second | Revised | Sit",
            destination.ScopeId, destination.SceneId);
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationCopy(chat, plan));
        Assert.NotNull(ChatCharacterReferencePolicy.CaptureNarrationCopy(chat, 1, 2)); // Only a new explicit review can select the new target.
    }

    [Theory]
    [InlineData(ChatCharacterReferencePolicy.StoryNarration, false)]
    [InlineData(ChatCharacterReferencePolicy.StoryNarration, true)]
    [InlineData(ChatCharacterReferencePolicy.StoryNarrationClear, true)]
    public void Reopened_unresolved_narration_is_not_a_vacant_destination(string action, bool hasReceipt)
    {
        var chat = NewBoard();
        var source = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        var destination = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 2)!;
        var receipt = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        Attach(chat, source, receipt);
        var pendingCopy = Assert.IsType<ChatCharacterReferencePolicy.NarrationCopy>(
            ChatCharacterReferencePolicy.CaptureNarrationCopy(chat, 1, 2));
        Assert.True(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, destination, gaming: false));

        Append(chat, "assistant", action, "Unresolved narration", destination.ScopeId, destination.RevisionId)
            .CharacterStoryNarration = hasReceipt
                ? (action == ChatCharacterReferencePolicy.StoryNarration ? receipt with { SizeBytes = 47 } : receipt)
                : null;
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationCopy(chat, pendingCopy));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, destination, gaming: false));
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(reopened, destination));
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationCopy(reopened, 1, 2));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(reopened, destination, gaming: false));
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationReplacement(reopened, destination));

        // An explicit well-formed detach still makes this exact revision available.
        Append(reopened, "assistant", ChatCharacterReferencePolicy.StoryNarrationClear, "Detach",
            destination.ScopeId, destination.RevisionId);
        Assert.True(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(reopened, destination, gaming: false));
        Assert.NotNull(ChatCharacterReferencePolicy.CaptureNarrationCopy(reopened, 1, 2));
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

    private static Conversation NewBoard()
    {
        var chat = new Conversation();
        Append(chat, "user", ChatCharacterReferencePolicy.Pin, "Pin").CharacterReferenceDigest = new string('a', 64);
        string scope = Append(chat, "user", ChatCharacterReferencePolicy.StoryStart, "Local story").MessageId!;
        Append(chat, "user", ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Walk", scope);
        Append(chat, "user", ChatCharacterReferencePolicy.StoryScene, "Second | Dusk | Sit", scope);
        return chat;
    }

    private static void Attach(Conversation chat, ChatCharacterReferencePolicy.NarrationTarget target, StoryNarrationReceipt receipt) =>
        Append(chat, "assistant", ChatCharacterReferencePolicy.StoryNarration, "Narration", target.ScopeId,
            target.RevisionId).CharacterStoryNarration = receipt;

    private static ChatMessage Append(Conversation chat, string role, string action, string content, string? scope = null, string? revision = null)
    {
        var message = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = chat.Id,
            Role = role, Content = content, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = revision };
        chat.Messages.Add(message);
        return message;
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("parux-narration-copy-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
