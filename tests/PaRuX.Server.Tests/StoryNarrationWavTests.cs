using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryNarrationWavTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-story-wav-");

    [Theory]
    [InlineData(16_000, 1)]
    [InlineData(24_000, 1)]
    [InlineData(44_100, 2)]
    [InlineData(48_000, 2)]
    public void Strict_pcm_uses_sample_frames_for_duration_and_strips_info_chunks(int rate, int channels)
    {
        byte[] source = MakeWav(rate, channels, rate * 2, includeMetadata: true);
        var audio = StoryNarrationWav.Parse(source);
        Assert.Equal(2, audio.DurationSeconds);
        Assert.Equal(rate * 2, audio.Frames);
        Assert.Equal(channels, audio.Channels);
        Assert.Equal(44 + rate * 2 * channels * 2, audio.Bytes.Length);
        Assert.DoesNotContain("private", Encoding.ASCII.GetString(audio.Bytes), StringComparison.Ordinal);
        Assert.Equal(audio.Bytes, StoryNarrationWav.Parse(audio.Bytes).Bytes);
        Assert.False(StoryCanonicalPcm.TryInspect(source, out _));
        Assert.True(StoryCanonicalPcm.TryInspect(audio.Bytes, out var witness));
        Assert.Equal(audio.Frames, witness.Frames);
        Assert.Equal(audio.Rate, witness.Rate);
        Assert.Equal(audio.Channels, witness.Channels);
    }

    [Fact]
    public void Refuses_trailing_payload_bad_geometry_non_pcm_and_more_than_twenty_seconds()
    {
        byte[] original = MakeWav(24_000, 1, 100);
        byte[] changed = original.ToArray();
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.Parse([.. original, 42]));
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(40), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.Parse(changed));
        changed = original.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(changed.AsSpan(20), 3);
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.Parse(changed));
        changed = original.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(28), 1);
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.Parse(changed));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.Parse(MakeWav(24_000, 1, 24_000 * 20 + 1)));
    }

    [Fact]
    public void Canonical_reader_has_no_sample_copy_and_refuses_malformed_or_extended_layouts()
    {
        byte[] source = MakeWav(48_000, 2, 48_000 * 20);
        Assert.True(StoryCanonicalPcm.TryInspect(source, out var valid));
        Assert.Equal(20, valid.DurationSeconds);

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool observed = true;
        for (int i = 0; i < 32; i++) observed &= StoryCanonicalPcm.TryInspect(source, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(observed);
        Assert.Equal(0, allocated);

        Assert.False(StoryCanonicalPcm.TryInspect(source.AsSpan(0, 45), out _));
        Assert.False(StoryCanonicalPcm.TryInspect([.. source, 0], out _));
        Assert.False(StoryCanonicalPcm.TryInspect(MakeWav(48_000, 2, 48_000 * 20 + 1), out _));
        BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(32), 2);
        Assert.False(StoryCanonicalPcm.TryInspect(source, out _));
        BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(32), 4);
        "JUNK"u8.CopyTo(source.AsSpan(36));
        Assert.False(StoryCanonicalPcm.TryInspect(source, out _));
    }

    [Fact]
    public async Task Picked_file_must_belong_to_local_profile_and_saved_original_bytes_must_match_exactly()
    {
        string profile = Directory.CreateDirectory(Path.Combine(_root.FullName, "profile")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(_root.FullName, "other")).FullName;
        string incoming = Path.Combine(profile, "narration.wav");
        string unrelated = Path.Combine(other, "unrelated.wav");
        byte[] source = MakeWav(24_000, 1, 120, includeMetadata: true);
        await File.WriteAllBytesAsync(incoming, source);
        await File.WriteAllBytesAsync(unrelated, source);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadPickedAsync(unrelated, profile, default));
        if (!OperatingSystem.IsWindows())
        {
            string shortcut = Path.Combine(profile, "shortcut.wav");
            File.CreateSymbolicLink(shortcut, unrelated);
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadPickedAsync(shortcut, profile, default));
        }

        string store = Path.Combine(_root.FullName, "managed");
        var audio = await StoryNarrationWav.ReadPickedAsync(incoming, profile, default);
        var (receipt, file) = await StoryNarrationWav.SaveAsync(store, audio, default);
        Assert.Equal(audio.Bytes, await StoryNarrationWav.ReadVerifiedAsync(store, receipt, default));
        Assert.Equal(source, await File.ReadAllBytesAsync(incoming));
        Assert.DoesNotContain(incoming, JsonSerializer.Serialize(receipt), StringComparison.Ordinal);
        Assert.False(StoryNarrationWav.IsReceipt(receipt with { AssetId = "../unrelated" }));
        byte[] tampered = audio.Bytes.ToArray();
        tampered[^1]++;
        await File.WriteAllBytesAsync(file, tampered);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadVerifiedAsync(store, receipt, default));
    }

    [Fact]
    public void Attachment_is_bound_to_exact_revision_across_reorder_reopen_and_never_inherited_by_fork()
    {
        Conversation chat = new();
        Add(chat, ChatCharacterReferencePolicy.Pin, "", digest: new string('A', 64));
        Add(chat, ChatCharacterReferencePolicy.StoryStart, "Example");
        string first = Add(chat, ChatCharacterReferencePolicy.StoryScene, "First | Still | Motion").MessageId!;
        string second = Add(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Still | Motion").MessageId!;
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        Assert.Equal(first, target.SceneId);
        var receipt = StoryNarrationWav.Parse(MakeWav(24_000, 1, 60)).Receipt(Guid.NewGuid().ToString("N"));
        var hint = Add(chat, ChatCharacterReferencePolicy.StoryNarration, "Narration attached", role: "assistant");
        hint.CharacterStoryScopeId = target.ScopeId;
        hint.CharacterStorySceneId = target.RevisionId;
        hint.CharacterStoryNarration = receipt;

        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Equal(receipt, ChatCharacterReferencePolicy.ActiveNarration(reopened, target)?.CharacterStoryNarration);
        Assert.Empty(DesktopChatWireHistory.Select(chat.Messages, continueFinalMessage: false));
        var branch = ConversationBranching.Duplicate(chat);
        Assert.DoesNotContain(branch.Messages, m => m.CharacterStoryNarration != null);
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(branch, target));
        Add(chat, ChatCharacterReferencePolicy.StoryMove, "1").CharacterStorySceneId = second;
        Assert.Equal(receipt, ChatCharacterReferencePolicy.ActiveNarration(chat, target)?.CharacterStoryNarration);
        Assert.Equal(target, ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 2));
        Add(chat, ChatCharacterReferencePolicy.StoryEdit, "First | Different still | Motion").CharacterStorySceneId = first;
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(chat, target));
        Assert.Null(ChatCharacterReferencePolicy.TargetForNarrationMessage(chat, hint));
        chat.IsIncognito = true;
        Assert.Null(ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1));
    }

    [Fact]
    public async Task An_exact_receipt_cannot_load_another_conversation_or_revision_directory()
    {
        string root = Path.Combine(_root.FullName, "private");
        string NewId() => Guid.NewGuid().ToString("N");
        var target = new ChatCharacterReferencePolicy.NarrationTarget(NewId(), NewId(), NewId(), NewId());
        var audio = StoryNarrationWav.Parse(MakeWav(24_000, 1, 120));
        var (receipt, _) = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root, target), audio, default);
        await Assert.ThrowsAnyAsync<IOException>(() => StoryNarrationWav.ReadVerifiedAsync(
            StoryNarrationWav.ScopedDirectory(root, target with { ConversationId = NewId() }), receipt, default));
        await Assert.ThrowsAnyAsync<IOException>(() => StoryNarrationWav.ReadVerifiedAsync(
            StoryNarrationWav.ScopedDirectory(root, target with { RevisionId = NewId() }), receipt, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.ScopedDirectory(root, target with { ScopeId = "../foreign" }));
    }

    [Theory]
    [InlineData(@"W:\Fixtures\Audio\scene.wav", @"\\?\W:\Fixtures\Audio\scene.wav", true)]
    [InlineData(@"w:\Fixtures\Audio\scene.wav", @"\\?\W:\Fixtures\Audio\scene.wav", true)]
    [InlineData(@"W:\Fixtures\Audio\scene.wav", @"\\?\W:\Fixtures\audio\scene.wav", false)]
    [InlineData(@"W:\Fixtures\Audio\scene.wav", @"\\?\W:\Fixtures\Other\scene.wav", false)]
    [InlineData(@"W:\Fixtures\Audio\scene.wav", @"\\?\UNC\fixtures\Audio\scene.wav", false)]
    [InlineData(@"W:\Fixtures\Audio\scene.wav", @"\\?\Volume{fake}\Audio\scene.wav", false)]
    [InlineData(@"W:\Fixtures\Audio\scene.wav", @"\\.\W:\Fixtures\Audio\scene.wav", false)]
    [InlineData(@"W:\Fixtures\Audio\scene.wav", @"W:\Fixtures\Audio\scene.wav", false)]
    [InlineData(@"W:\Fixtures\Audio\scene.wav:alternate", @"\\?\W:\Fixtures\Audio\scene.wav:alternate", false)]
    [InlineData(@"W:\Fixtures\Audio\..\scene.wav", @"\\?\W:\Fixtures\Audio\..\scene.wav", false)]
    [InlineData(@"W:/Fixtures/Audio/scene.wav", @"\\?\W:/Fixtures/Audio/scene.wav", false)]
    [InlineData(@"W:\Fixtures\Audio\\scene.wav", @"\\?\W:\Fixtures\Audio\\scene.wav", false)]
    public void Windows_handle_final_path_must_be_the_exact_fixed_dos_path(string selected, string final, bool match) =>
        Assert.Equal(match, StoryNarrationWav.MatchesWindowsFinalPath(selected, final));

    [Theory]
    [InlineData("/character story narration 2", "narration", 2)]
    [InlineData("/character story narration-clear 2", "narration-clear", 2)]
    [InlineData("/character story narration 2 music.wav", "invalid", 0)]
    public void Normal_composer_accepts_a_scene_number_not_a_path(string text, string operation, int number)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouterService.Classify(text));
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal(operation, command.Operation);
        Assert.Equal(number, command.Number);
    }

    private static ChatMessage Add(Conversation chat, string action, string text, string role = "user", string? digest = null)
    {
        ChatMessage message = new() { Content = text, Role = role, CharacterReferenceAction = action,
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceDigest = digest, MessageId = Guid.NewGuid().ToString("N") };
        chat.Messages.Add(message);
        return message;
    }

    private static byte[] MakeWav(int rate, int channels, int frames, bool includeMetadata = false)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8); writer.Write(0); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((ushort)1); writer.Write((ushort)channels);
        writer.Write(rate); writer.Write(rate * channels * 2); writer.Write((ushort)(channels * 2)); writer.Write((ushort)16);
        if (includeMetadata)
        {
            writer.Write("LIST"u8); writer.Write(12); writer.Write("INFOprivate!"u8);
        }
        writer.Write("data"u8); writer.Write(frames * channels * 2); writer.Write(new byte[frames * channels * 2]);
        buffer.Position = 4;
        writer.Write((int)buffer.Length - 8);
        return buffer.ToArray();
    }

    public void Dispose() => _root.Delete(recursive: true);
}
