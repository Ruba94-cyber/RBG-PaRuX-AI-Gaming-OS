using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryNarrationDelayTests
{
    [Theory]
    [InlineData("Delay narration for storyboard scene 2 by 250 ms.", "narration-delay", 2, 250)]
    [InlineData("Ritarda la narrazione della scena 1 dello storyboard di 500 ms", "narration-delay", 1, 500)]
    [InlineData("/character story narration-delay 2 250", "narration-delay", 2, 250)]
    [InlineData("Delay narration for storyboard scene 2 by 0 ms", "invalid", 0, 0)]
    [InlineData("Delay narration for storyboard scene 2 by -1 ms", "invalid", 0, 0)]
    [InlineData("Delay narration for storyboard scene 2 by 20001 ms", "invalid", 0, 0)]
    [InlineData("Delay narration for storyboard scene 2 by 250 ms and export", "invalid", 0, 0)]
    [InlineData("Delay narration for storyboard scene 0 by 250 ms", "invalid", 0, 0)]
    public void Normal_chat_names_the_exact_scene_and_delay(string text, string operation, int scene, int ms)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, scene, ms), (command.Operation, command.Number, command.Milliseconds));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Explain how to " + text, RouteKind.ChatNormal).Action);
    }

    [Theory]
    [InlineData(1, 45)]
    [InlineData(250, 11025)]
    public void Delay_prepends_whole_silent_frames_without_touching_old_stereo_samples(int ms, int expected)
    {
        byte[] source = ChatStoryNarrationGainTests.Wave();
        byte[] original = source.ToArray();
        var delayed = StoryNarrationWav.DelayCanonical(source, ms, default);
        Assert.Equal((expected + 4, 44100, 2), (delayed.Frames, delayed.Rate, delayed.Channels));
        Assert.Equal(new byte[expected * 4], delayed.Bytes[44..(44 + expected * 4)]);
        Assert.Equal(original[44..], delayed.Bytes[(44 + expected * 4)..]);
        Assert.Equal(original, source);
        Assert.Equal(delayed.Frames, StoryNarrationWav.Parse(delayed.Bytes).Frames);
    }

    [Fact]
    public void Delay_refuses_bad_bounds_corrupted_wav_and_cancellation()
    {
        byte[] source = ChatStoryNarrationGainTests.Wave(), original = source.ToArray();
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.DelayCanonical(source, 0, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.DelayCanonical(source, -1, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.DelayCanonical(source, 20000, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.DelayCanonical(source[..^1], 40, default));
        Assert.Throws<OperationCanceledException>(() => StoryNarrationWav.DelayCanonical(source, 40, new(true)));
        Assert.Equal(original, source);
    }

    [Fact]
    public async Task Verified_delay_is_a_separate_wav_and_survives_reopening_the_saved_story_document()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-narration-delay-");
        try
        {
            var (owner, first, second, _) = ChatStoryNarrationGainTests.Board();
            byte[] wave = ChatStoryNarrationGainTests.Wave();
            string directory = StoryNarrationWav.ScopedDirectory(temp.FullName, first);
            var prior = await StoryNarrationWav.SaveAsync(directory, StoryNarrationWav.Parse(wave), default);
            var source = ChatStoryNarrationGainTests.Attach(owner, first, prior.Receipt);
            var other = ChatStoryNarrationGainTests.Attach(owner, second, prior.Receipt);
            var selection = Assert.IsType<ChatCharacterReferencePolicy.NarrationDelay>(
                ChatCharacterReferencePolicy.CaptureNarrationDelay(owner, 1, 250));
            Assert.False(ChatCharacterReferencePolicy.MatchesNarrationDelay(owner, selection, gaming: true));
            var delayed = await StoryNarrationWav.ReadVerifiedDelayAsync(temp.FullName, owner, selection, default);
            var saved = await StoryNarrationWav.SaveAsync(directory, delayed, default);
            Assert.NotEqual(saved.FullPath, prior.FullPath);
            Assert.Equal(wave, await File.ReadAllBytesAsync(prior.FullPath));
            Assert.Same(source, ChatCharacterReferencePolicy.ActiveNarration(owner, first));

            ChatStoryNarrationGainTests.Attach(owner, first, saved.Receipt);
            Assert.False(ChatCharacterReferencePolicy.MatchesNarrationDelay(owner, selection, gaming: false));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                StoryNarrationWav.ReadVerifiedDelayAsync(temp.FullName, owner, selection, default));
            Assert.Same(other, ChatCharacterReferencePolicy.ActiveNarration(owner, second));
            var reopened = Assert.IsType<Conversation>(JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner)));
            var target = ChatCharacterReferencePolicy.MakeNarrationTarget(reopened, 1)!;
            var receipt = ChatCharacterReferencePolicy.ActiveNarration(reopened, target)!.CharacterStoryNarration!;
            Assert.Equal(saved.Receipt, receipt);
            Assert.Equal(delayed.Bytes, await StoryNarrationWav.ReadVerifiedAsync(directory, receipt, default));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Desktop_delay_uses_the_local_replacement_transaction_and_rechecks_source_before_persisting()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string send = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        int from = send.IndexOf("const string narrationDelay", StringComparison.Ordinal);
        int to = send.IndexOf("const string narrationGain", from, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string route = send[from..to];
        Assert.Contains("if (Conversation.IsIncognito) return Task.CompletedTask;", route);
        Assert.Contains("hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)", route);
        Assert.Contains("return DelayStoryNarrationAsync", route);
        Assert.Contains("replacement: delay.Replacement, ownsIntake: OwnsDelay, delayMilliseconds: milliseconds", view);
        Assert.Contains("bool rangeEdit = trim || silence || delayMilliseconds.HasValue", view);
        Assert.True(view.IndexOf("VerifyEditSourceAsync", StringComparison.Ordinal) <
            view.IndexOf("PersistStoryNarrationMarker(owner, target, saved.Receipt", StringComparison.Ordinal));
    }
}
