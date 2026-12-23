using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryNarrationGainTests
{
    [Theory]
    [InlineData("Reduce narration for storyboard scene 2 to 60%.", "narration-gain", 2, 60)]
    [InlineData("Riduci la narrazione della scena 1 dello storyboard al 1%", "narration-gain", 1, 1)]
    [InlineData("/character story narration-gain 2 99", "narration-gain", 2, 99)]
    [InlineData("Reduce narration for storyboard scene 2 to 0%", "invalid", 0, 0)]
    [InlineData("Reduce narration for storyboard scene 2 to 100%", "invalid", 0, 0)]
    [InlineData("Reduce narration for storyboard scene 2 to 120%", "invalid", 0, 0)]
    [InlineData("Reduce narration for storyboard scene 2 to 060%", "invalid", 0, 0)]
    [InlineData("Reduce narration for storyboard scene 2 to -5%", "invalid", 0, 0)]
    [InlineData("Reduce narration for storyboard scene 2 to 60", "invalid", 0, 0)]
    [InlineData("Reduce narration for storyboard scene 2 to 60% and export", "invalid", 0, 0)]
    [InlineData("Reduce narration for storyboard scene 0 to 60%", "invalid", 0, 0)]
    [InlineData("/character story narration-gain 2 60%", "invalid", 0, 0)]
    public void Normal_chat_names_exact_scene_and_bounded_pcm_percent(string text, string operation, int scene, int percent)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, scene, percent), (command.Operation, command.Number, command.GainPercent));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Explain how to " + text, RouteKind.ChatNormal).Action);
    }

    [Theory]
    [InlineData(60, -19660, 19660, 600, -600, 0, 0)]
    [InlineData(1, -327, 327, 10, -10, 0, 0)]
    [InlineData(99, -32440, 32439, 990, -990, 0, 0)]
    public void Signed_stereo_samples_are_scaled_toward_zero_without_duration_or_header_changes(
        int percent, int m, int p, int a, int b, int c, int d)
    {
        byte[] source = Wave();
        byte[] original = source.ToArray();
        var output = StoryNarrationWav.AttenuateCanonical(source, percent, default);

        Assert.Equal((4, 44_100, 2), (output.Frames, output.Rate, output.Channels));
        Assert.Equal(source.Length, output.Bytes.Length);
        Assert.Equal(original[..44], output.Bytes[..44]);
        Assert.Equal(new[] { m, p, a, b, c, d, 0, 0 }, Enumerable.Range(0, 8)
            .Select(i => (int)BinaryPrimitives.ReadInt16LittleEndian(output.Bytes.AsSpan(44 + i * 2, 2))));
        Assert.Equal(original, source);
        Assert.Equal(output.Frames, StoryNarrationWav.Parse(output.Bytes).Frames);
    }

    [Fact]
    public void Silence_corruption_bounds_and_cancellation_refuse_without_touching_input()
    {
        byte[] source = Wave();
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.AttenuateCanonical(source, 0, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.AttenuateCanonical(source, 100, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.AttenuateCanonical(source[..^1], 60, default));
        Assert.Throws<OperationCanceledException>(() => StoryNarrationWav.AttenuateCanonical(source, 60, new(true)));
        source.AsSpan(44).Clear();
        byte[] silent = source.ToArray();
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.AttenuateCanonical(source, 60, default));
        Assert.Equal(silent, source);
    }

    [Fact]
    public async Task Verified_gain_saves_new_same_scene_WAV_without_overwriting_other_scene_or_clip_marker()
    {
        using var root = new Root();
        var (chat, first, second, _) = Board();
        byte[] source = Wave();
        string firstDirectory = StoryNarrationWav.ScopedDirectory(root.Path, first);
        string secondDirectory = StoryNarrationWav.ScopedDirectory(root.Path, second);
        var prior = await StoryNarrationWav.SaveAsync(firstDirectory, StoryNarrationWav.Parse(source), default);
        var other = await StoryNarrationWav.SaveAsync(secondDirectory, StoryNarrationWav.Parse(source), default);
        ChatMessage original = Attach(chat, first, prior.Receipt);
        ChatMessage untouched = Attach(chat, second, other.Receipt);
        var clip = Add(chat, ChatCharacterReferencePolicy.VideoRender, "A still lighthouse shot", first.ScopeId, first.RevisionId);
        clip.Role = "assistant";
        clip.MediaJobState = ChatMediaJobReconciler.Completed;
        var attachment = new ChatAttachment { LocalPath = "synthetic-clip.mp4", MediaType = "video/mp4", SizeBytes = 10 };
        clip.Attachments.Add(attachment);
        var selection = Assert.IsType<ChatCharacterReferencePolicy.NarrationGain>(
            ChatCharacterReferencePolicy.CaptureNarrationGain(chat, 1, 60));

        var gained = await StoryNarrationWav.ReadVerifiedGainAsync(root.Path, chat, selection, default);
        var output = await StoryNarrationWav.SaveAsync(firstDirectory, gained, default);
        Assert.Equal(gained.Bytes, await StoryNarrationWav.ReadVerifiedAsync(firstDirectory, output.Receipt, default));
        Assert.NotEqual(prior.FullPath, output.FullPath);
        Assert.Equal((prior.Receipt.Frames, prior.Receipt.SampleRate, prior.Receipt.Channels),
            (output.Receipt.Frames, output.Receipt.SampleRate, output.Receipt.Channels));
        Assert.NotEqual(prior.Receipt.Sha256, output.Receipt.Sha256);
        Assert.Equal(source, await File.ReadAllBytesAsync(prior.FullPath));
        Assert.Equal(source, await File.ReadAllBytesAsync(other.FullPath));
        Assert.Same(original, ChatCharacterReferencePolicy.ActiveNarration(chat, first));
        Assert.Same(untouched, ChatCharacterReferencePolicy.ActiveNarration(chat, second));
        Assert.Same(attachment, Assert.Single(clip.Attachments));
        Assert.Equal(first.RevisionId, clip.CharacterStorySceneId);
        Assert.Equal(ChatMediaJobReconciler.Completed, clip.MediaJobState);
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("changed bytes")]
    [InlineData("newer receipt")]
    [InlineData("changed revision")]
    [InlineData("moved scene")]
    [InlineData("same bytes repin")]
    [InlineData("canceled")]
    [InlineData("gaming")]
    public async Task Retired_selection_or_modified_WAV_cannot_replace_the_current_track(string change)
    {
        using var root = new Root();
        var (chat, first, _, pin) = Board();
        string dir = StoryNarrationWav.ScopedDirectory(root.Path, first);
        byte[] source = Wave();
        var saved = await StoryNarrationWav.SaveAsync(dir, StoryNarrationWav.Parse(source), default);
        Attach(chat, first, saved.Receipt);
        var gain = Assert.IsType<ChatCharacterReferencePolicy.NarrationGain>(
            ChatCharacterReferencePolicy.CaptureNarrationGain(chat, 1, 60));
        switch (change)
        {
            case "fork": chat = ConversationBranching.Duplicate(chat); break;
            case "changed bytes": source[^1]++; await File.WriteAllBytesAsync(saved.FullPath, source); break;
            case "newer receipt": Attach(chat, first, saved.Receipt with { AssetId = Guid.NewGuid().ToString("N") }); break;
            case "changed revision": Add(chat, ChatCharacterReferencePolicy.StoryEdit, "One | New dawn | Still", first.ScopeId, first.SceneId); break;
            case "moved scene": Add(chat, ChatCharacterReferencePolicy.StoryMove, "2", first.ScopeId, first.SceneId); break;
            case "same bytes repin":
                var duplicate = Add(chat, ChatCharacterReferencePolicy.Pin, "Pin");
                duplicate.CharacterReferenceDigest = pin.CharacterReferenceDigest;
                // Simulate an imported replacement of the pin marker without changing
                // the visible scene coordinates or the digest.
                chat.Messages.Remove(duplicate);
                chat.Messages[chat.Messages.IndexOf(pin)] = duplicate;
                Assert.Equal(first, ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1));
                break;
            case "canceled":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    StoryNarrationWav.ReadVerifiedGainAsync(root.Path, chat, gain, new(true)));
                Assert.Single(Directory.GetFiles(dir));
                return;
            case "gaming":
                Assert.False(ChatCharacterReferencePolicy.MatchesNarrationGain(chat, gain, gaming: true));
                Assert.Single(Directory.GetFiles(dir));
                return;
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadVerifiedGainAsync(root.Path, chat, gain, default));
        Assert.Single(Directory.GetFiles(dir));
        Assert.Equal(source, await File.ReadAllBytesAsync(saved.FullPath));
    }

    [Fact]
    public void Natural_language_link_uses_existing_local_rollback_and_not_voice_synthesis()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string narration = File.ReadAllText(Path.Combine(root.FullName, relative));
        string send = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        int start = narration.IndexOf("private async Task ReduceStoryNarrationAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = narration.IndexOf("private async Task SaveStoryNarrationAsync", start, StringComparison.Ordinal);
        string operation = narration[start..end];
        Assert.Contains("await ReduceStoryNarrationAsync(command.Number, command.GainPercent)", send);
        Assert.Contains("generated: false", operation);
        Assert.Contains("ReadVerifiedGainAsync", operation);
        Assert.DoesNotContain("Synthesize", operation);
        Assert.Contains("ConversationChanged += StopForRetired", narration);
        Assert.Contains("MatchesNarrationGain(owner, gain, GamingManager.Current.IsActive)", narration);
        Assert.Contains("replacement: gain.Replacement, gain: gain);", narration);
        Assert.Contains("pcmEdit.Receipt != replacement.Receipt", narration);
        int held = narration.IndexOf("await StoryNarrationWav.HoldVerifiedEditSourceAsync(directory, edit.Receipt, ct)", StringComparison.Ordinal);
        int rechecked = narration.IndexOf("StoryNarrationWav.VerifyHeldEditSource(directory, edit.Receipt, prior);", StringComparison.Ordinal);
        int linked = narration.IndexOf("HistoryStore.SaveExactStoryboardPcmEdit(", StringComparison.Ordinal);
        Assert.True(held >= 0 && rechecked > held && linked > rechecked);
        Assert.Contains("File.Delete(pendingPath)", narration);
    }

    internal static byte[] Wave()
    {
        short[] signed = [-32768, 32767, 1001, -1001, -1, 1, 0, 0];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + signed.Length * 2); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1);
        writer.Write((short)2); writer.Write(44100); writer.Write(176400);
        writer.Write((short)4); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(signed.Length * 2);
        foreach (short value in signed) writer.Write(value);
        return stream.ToArray();
    }

    internal static (Conversation Chat, ChatCharacterReferencePolicy.NarrationTarget First,
        ChatCharacterReferencePolicy.NarrationTarget Second, ChatMessage Pin) Board()
    {
        var chat = new Conversation();
        var pin = Add(chat, ChatCharacterReferencePolicy.Pin, "Pin");
        pin.CharacterReferenceDigest = new string('a', 64);
        string scope = Add(chat, ChatCharacterReferencePolicy.StoryStart, "Lighthouse").MessageId!;
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "One | Dawn | Hold still", scope);
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "Two | Harbor | Gentle pan", scope);
        return (chat, ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!,
            ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 2)!, pin);
    }

    private static ChatMessage Add(Conversation chat, string action, string content, string? scope = null, string? scene = null)
    {
        var row = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "user", Content = content,
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = scene };
        chat.Messages.Add(row);
        return row;
    }

    internal static ChatMessage Attach(Conversation chat, ChatCharacterReferencePolicy.NarrationTarget target, StoryNarrationReceipt receipt)
    {
        var row = Add(chat, ChatCharacterReferencePolicy.StoryNarration, "Local narration", target.ScopeId, target.RevisionId);
        row.Role = "assistant";
        row.CharacterStoryNarration = receipt;
        return row;
    }

    private sealed class Root : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("narration-gain-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }
}
