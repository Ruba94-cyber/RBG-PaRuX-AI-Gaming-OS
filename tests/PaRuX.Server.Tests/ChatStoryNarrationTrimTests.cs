using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryNarrationTrimTests
{
    [Fact]
    public void The_existing_range_editor_rechecks_source_bytes_before_committing_the_copy()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        const string verify = "StoryNarrationWav.VerifyHeldEditSource(directory, edit.Receipt, prior);";
        int branch = source.IndexOf("await CommitExactStoryboardPcmEditAsync(", StringComparison.Ordinal);
        int ordinaryCopy = source.IndexOf("var saved = await StoryNarrationWav.SaveAsync(", StringComparison.Ordinal);
        // Range edits leave through the held-source commit before any ordinary copy is written.
        Assert.True(branch >= 0 && ordinaryCopy > branch);
        Assert.Contains("return;", source[branch..ordinaryCopy]);
        int held = source.IndexOf("await StoryNarrationWav.HoldVerifiedEditSourceAsync(directory, edit.Receipt, ct)", StringComparison.Ordinal);
        int verified = source.IndexOf(verify, StringComparison.Ordinal);
        int committed = source.IndexOf("HistoryStore.SaveExactStoryboardPcmEdit(", StringComparison.Ordinal);
        Assert.True(held >= 0 && verified > held && committed > verified);
        // b13c232a0 also watches the conversation while a generated narration is pending.
        Assert.Contains("bool watchConversation = generated || editExistingPcm || copy is not null;", source);
        Assert.Contains("if (watchConversation) ConversationChanged += StopForRetiredEdit;", source);
        Assert.Contains("if (watchConversation) ConversationChanged -= StopForRetiredEdit;", source);
    }

    [Theory]
    [InlineData("Keep the first 1.5 seconds of narration for storyboard scene 2.", "narration-trim", 2, 1500)]
    [InlineData("Mantieni i primi 0,001 secondi della narrazione della scena 1 dello storyboard", "narration-trim", 1, 1)]
    [InlineData("Keep the first 20.0 seconds of narration for storyboard scene 2", "invalid", 0, 0)]
    [InlineData("Keep the first 0.0001 seconds of narration for storyboard scene 2", "invalid", 0, 0)]
    public void Plain_chat_names_exact_scene_and_bounded_prefix(string text, string operation, int scene, int millis)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, scene, millis), (command.Operation, command.Number, command.Milliseconds));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Explain how to " + text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Trimming_stereo_44100_Hz_keeps_only_complete_unmodified_frames()
    {
        byte[] source = Wave();
        var originalHash = SHA256.HashData(source);
        var trimmed = StoryNarrationWav.TrimCanonicalPrefix(source, 1, default);
        Assert.Equal((44, 44_100, 2), (trimmed.Frames, trimmed.Rate, trimmed.Channels));
        Assert.Equal(44 + 44 * 4, trimmed.Bytes.Length);
        Assert.Equal(source.AsSpan(44, 44 * 4).ToArray(), trimmed.Bytes[44..]);
        Assert.Equal(originalHash, SHA256.HashData(source));
        Assert.Equal(44, StoryNarrationWav.Parse(trimmed.Bytes).Frames);
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.TrimCanonicalPrefix(source, 0, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.TrimCanonicalPrefix(source, 100, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.TrimCanonicalPrefix(source, 101, default));
    }

    [Fact]
    public async Task Verified_trim_is_a_distinct_wav_and_does_not_replace_receipt_early()
    {
        using var root = new Root();
        var (chat, target) = Story();
        string dir = StoryNarrationWav.ScopedDirectory(root.Path, target);
        byte[] wave = Wave();
        var original = await StoryNarrationWav.SaveAsync(dir, StoryNarrationWav.Parse(wave), default);
        Attach(chat, target, original.Receipt);
        var plan = ChatCharacterReferencePolicy.CaptureNarrationReplacement(chat, target)!;
        var prefix = await StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 50, default);
        var copy = await StoryNarrationWav.SaveAsync(dir, prefix, default);
        Assert.Equal(prefix.Bytes, await StoryNarrationWav.ReadVerifiedAsync(dir, copy.Receipt, default));
        Assert.Equal(wave, await File.ReadAllBytesAsync(original.FullPath));
        Assert.NotEqual(original.FullPath, copy.FullPath);
        Assert.Same(original.Receipt, ChatCharacterReferencePolicy.ActiveNarration(chat, target)?.CharacterStoryNarration);
    }

    [Fact]
    public async Task Stale_replacement_revision_cancellation_and_changed_bytes_refuse_trim()
    {
        using var root = new Root();
        var (chat, target) = Story();
        string dir = StoryNarrationWav.ScopedDirectory(root.Path, target);
        byte[] wave = Wave();
        var original = await StoryNarrationWav.SaveAsync(dir, StoryNarrationWav.Parse(wave), default);
        var active = Attach(chat, target, original.Receipt);
        var plan = ChatCharacterReferencePolicy.CaptureNarrationReplacement(chat, target)!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 50, new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, ConversationBranching.Duplicate(chat), target, plan, 50, default));
        var newer = Attach(chat, target, original.Receipt with { AssetId = Guid.NewGuid().ToString("N") });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 50, default));
        chat.Messages.Remove(newer);
        var edit = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "user", Content = "One | Changed | Walk",
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = ChatCharacterReferencePolicy.StoryEdit,
            CharacterStoryScopeId = target.ScopeId, CharacterStorySceneId = target.SceneId };
        chat.Messages.Add(edit);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 50, default));
        chat.Messages.Remove(edit);
        wave[^1]++;
        await File.WriteAllBytesAsync(original.FullPath, wave);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 50, default));
        Assert.Same(active, ChatCharacterReferencePolicy.ActiveNarration(chat, target));
        Assert.Single(Directory.GetFiles(dir));
    }

    [Theory]
    [InlineData("Keep narration from 0.001 to 0.003 seconds for storyboard scene 2.", "narration-range", 2, 1, 3)]
    [InlineData("Mantieni la narrazione da 0,025 a 0,1 secondi della scena 1 dello storyboard", "narration-range", 1, 25, 100)]
    [InlineData("Keep narration from 2 to 1 seconds for storyboard scene 2.", "invalid", 0, 0, 0)]
    [InlineData("Keep narration from 0 to 20.001 seconds for storyboard scene 2.", "invalid", 0, 0, 0)]
    public void Normal_chat_accepts_only_an_exact_bounded_narration_interval(string text, string operation,
        int scene, int start, int end)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, scene, start, end),
            (command.Operation, command.Number, command.StartMilliseconds, command.Milliseconds));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Explain how to " + text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Range_copies_only_wholly_selected_stereo_frames_and_rejects_overrun()
    {
        byte[] source = Wave();
        var originalHash = SHA256.HashData(source);
        var selected = StoryNarrationWav.TrimCanonicalRange(source, 1, 3, default);
        const int first = 45;   // ceil(44.1)
        const int after = 132;  // floor(132.3)
        Assert.Equal(after - first, selected.Frames);
        Assert.Equal(source.AsSpan(44 + first * 4, (after - first) * 4).ToArray(), selected.Bytes[44..]);
        Assert.Equal(selected.Frames, StoryNarrationWav.Parse(selected.Bytes).Frames);
        Assert.Equal(originalHash, SHA256.HashData(source));
        Assert.Equal(2205, StoryNarrationWav.TrimCanonicalRange(source, 50, 100, default).Frames);
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.TrimCanonicalRange(source, 0, 100, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.TrimCanonicalRange(source, 50, 101, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.TrimCanonicalRange(source, -1, 3, default));
    }

    [Fact]
    public async Task Verified_range_saves_a_separate_wav_and_refuses_a_stale_receipt()
    {
        using var root = new Root();
        var (chat, target) = Story();
        string dir = StoryNarrationWav.ScopedDirectory(root.Path, target);
        byte[] originalBytes = Wave();
        var original = await StoryNarrationWav.SaveAsync(dir, StoryNarrationWav.Parse(originalBytes), default);
        Attach(chat, target, original.Receipt);
        var plan = ChatCharacterReferencePolicy.CaptureNarrationReplacement(chat, target)!;
        var audio = await StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 50, default, 25);
        var result = await StoryNarrationWav.SaveAsync(dir, audio, default);
        Assert.NotEqual(original.FullPath, result.FullPath);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(original.FullPath));
        Assert.Equal(audio.Bytes, await StoryNarrationWav.ReadVerifiedAsync(dir, result.Receipt, default));
        Assert.Same(original.Receipt, ChatCharacterReferencePolicy.ActiveNarration(chat, target)?.CharacterStoryNarration);
        Attach(chat, target, result.Receipt);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 50, default, 25));
    }

    [Theory]
    [InlineData("Silence narration from 0.001 to 0.003 seconds for storyboard scene 2.", "narration-silence", 2, 1, 3)]
    [InlineData("Silenzia la narrazione da 1,25 a 2,5 secondi della scena 1 dello storyboard", "narration-silence", 1, 1250, 2500)]
    [InlineData("/character story narration-silence 2 0.001 0.003", "narration-silence", 2, 1, 3)]
    [InlineData("Silence narration from -1 to 3 seconds for storyboard scene 2.", "invalid", 0, 0, 0)]
    [InlineData("Silence narration from 2 to 1 seconds for storyboard scene 2.", "invalid", 0, 0, 0)]
    public void Explicit_silence_command_names_the_exact_scene_and_interval(string text, string operation,
        int scene, int start, int end)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, scene, start, end),
            (command.Operation, command.Number, command.StartMilliseconds, command.Milliseconds));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Explain how to " + text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Silencing_only_zeros_complete_stereo_frames_without_changing_time_or_other_bytes()
    {
        byte[] source = Wave();
        byte[] snapshot = source.ToArray();
        var silenced = StoryNarrationWav.SilenceCanonicalRange(source, 1, 3, default);
        byte[] expected = snapshot.ToArray();
        expected.AsSpan(44 + 45 * 4, (132 - 45) * 4).Clear();
        Assert.Equal(snapshot, source);
        Assert.Equal(expected, silenced.Bytes);
        Assert.Equal((4410, 44_100, 2), (silenced.Frames, silenced.Rate, silenced.Channels));
        Assert.Equal(silenced.Frames, StoryNarrationWav.Parse(silenced.Bytes).Frames);
        var entire = StoryNarrationWav.SilenceCanonicalRange(source, 0, 100, default);
        Assert.Equal(new byte[4410 * 4], entire.Bytes[44..]);
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.SilenceCanonicalRange(entire.Bytes, 1, 3, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.SilenceCanonicalRange(source, -1, 3, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.SilenceCanonicalRange(source, 2, 1, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.SilenceCanonicalRange(source, 1, 101, default));
        Assert.Throws<OperationCanceledException>(() =>
            StoryNarrationWav.SilenceCanonicalRange(source, 1, 3, new CancellationToken(true)));
    }

    [Fact]
    public async Task Verified_silence_keeps_prior_WAV_and_refuses_stale_or_tampered_input()
    {
        using var root = new Root();
        var (chat, target) = Story();
        string dir = StoryNarrationWav.ScopedDirectory(root.Path, target);
        byte[] source = Wave();
        var original = await StoryNarrationWav.SaveAsync(dir, StoryNarrationWav.Parse(source), default);
        var marker = Attach(chat, target, original.Receipt);
        var plan = ChatCharacterReferencePolicy.CaptureNarrationReplacement(chat, target)!;
        var edited = await StoryNarrationWav.ReadVerifiedTrimAsync(root.Path, chat, target, plan, 3, default, 1, silence: true);
        var copy = await StoryNarrationWav.SaveAsync(dir, edited, default);
        Assert.NotEqual(original.FullPath, copy.FullPath);
        Assert.Equal(original.Receipt.Frames, copy.Receipt.Frames);
        Assert.Equal(source, await File.ReadAllBytesAsync(original.FullPath));
        Assert.Equal(edited.Bytes, await StoryNarrationWav.ReadVerifiedAsync(dir, copy.Receipt, default));
        Assert.Same(marker, ChatCharacterReferencePolicy.ActiveNarration(chat, target));
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadVerifiedTrimAsync(
            root.Path, ConversationBranching.Duplicate(chat), target, plan, 3, default, 1, silence: true));
        var newer = Attach(chat, target, copy.Receipt);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadVerifiedTrimAsync(
            root.Path, chat, target, plan, 3, default, 1, silence: true));
        chat.Messages.Remove(newer);
        source[^1]++;
        await File.WriteAllBytesAsync(original.FullPath, source);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadVerifiedTrimAsync(
            root.Path, chat, target, plan, 3, default, 1, silence: true));
    }

    [Theory]
    [InlineData(16_000)]
    [InlineData(24_000)]
    public async Task Speech_validation_sample_saves_only_the_exact_one_second_with_original_unchanged(int rate)
    {
        using var sourceRoot = new Root();
        using var destination = new Root();
        var (chat, target) = Story();
        byte[] waveform = ValidationWave(rate + rate / 50, (uint)rate);
        string dir = StoryNarrationWav.ScopedDirectory(sourceRoot.Path, target);
        var original = await StoryNarrationWav.SaveAsync(dir, StoryNarrationWav.Parse(waveform), default);
        var marker = Attach(chat, target, original.Receipt);
        var selection = ChatCharacterReferencePolicy.CaptureDisplayedNarrationVerification(chat, marker, original.Receipt)!;
        Assert.NotNull(selection);
        var sample = await StoryNarrationWav.ReadValidationSampleAsync(sourceRoot.Path, chat, selection, 20, () => true, default);
        Assert.Equal((16_000, 16_000, 1), (sample.Frames, sample.Rate, sample.Channels));
        Assert.Equal(20, StoryNarrationWav.LastValidationSampleStart(original.Receipt));
        if (rate == 16_000)
            Assert.Equal(waveform.AsSpan(44 + 320 * 2, 32_000).ToArray(), sample.Bytes[44..]);
        string leaf = await StoryNarrationWav.SaveValidationSampleCopyAsync(destination.Path, sample, () => true, default);
        Assert.EndsWith(".wav", leaf);
        Assert.Equal(sample.Bytes, await File.ReadAllBytesAsync(Path.Combine(destination.Path, leaf)));
        Assert.Equal(waveform, await File.ReadAllBytesAsync(original.FullPath));
        Assert.Same(marker, ChatCharacterReferencePolicy.ActiveNarration(chat, target));
        Assert.Single(Directory.GetFiles(destination.Path));

        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadValidationSampleAsync(
            sourceRoot.Path, chat, selection, 21, () => true, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadValidationSampleAsync(
            sourceRoot.Path, chat, selection, 0, () => false, default));
        waveform[^1]++;
        await File.WriteAllBytesAsync(original.FullPath, waveform);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadValidationSampleAsync(
            sourceRoot.Path, chat, selection, 0, () => true, default));
        Attach(chat, target, original.Receipt);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadValidationSampleAsync(
            sourceRoot.Path, chat, selection, 0, () => true, default));
    }

    [Fact]
    public async Task Validation_sample_accepts_whole_second_but_never_pads_converts_or_publishes_after_retirement()
    {
        var sample = StoryNarrationWav.ExtractValidationSample(ValidationWave(16_000), 0, default);
        Assert.Equal(32_044, sample.Bytes.Length);
        using var validationInput = new MemoryStream(sample.Bytes, writable: false);
        Assert.True(Wan14BSpeechValidationGraph.IsCanonicalSpeechWav(validationInput));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.ExtractValidationSample(ValidationWave(15_999), 0, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.ExtractValidationSample(Wave(), 0, default));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.ExtractValidationSample(ValidationWave(16_000), int.MaxValue, default));
        using var destination = new Root();
        int checks = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.SaveValidationSampleCopyAsync(
            destination.Path, sample, () => ++checks < 2, default));
        Assert.Empty(Directory.GetFiles(destination.Path));
    }

    [Theory]
    [InlineData(1_000, true)]
    [InlineData(5_000, true)]
    [InlineData(9_000, false)]
    [InlineData(10_000, false)]
    [InlineData(11_000, false)]
    public void Generated_source_converter_preserves_passband_and_rejects_alias_bands(int hz, bool passband)
    {
        byte[] original = ValidationWave(24_480, 24_000);
        for (int frame = 0; frame < 24_480; frame++)
            BinaryPrimitives.WriteInt16LittleEndian(original.AsSpan(44 + frame * 2),
                (short)Math.Round(12_000 * Math.Sin(2 * Math.PI * hz * frame / 24_000)));
        byte[] before = original.ToArray();
        var sample = StoryNarrationWav.ExtractValidationSample(original, 20, default);
        using var validationInput = new MemoryStream(sample.Bytes, writable: false);
        Assert.True(Wan14BSpeechValidationGraph.IsCanonicalSpeechWav(validationInput));
        Assert.Equal(before, original);
        Assert.Equal(sample.Bytes, StoryNarrationWav.ExtractValidationSample(original, 20, default).Bytes);

        // Exclude the bounded endpoint extension when measuring steady-state
        // gain. Keep an integral number of each tested tone's periods.
        double energy = 0;
        for (int frame = 64; frame < 15_936; frame++)
        {
            double value = BinaryPrimitives.ReadInt16LittleEndian(sample.Bytes.AsSpan(44 + frame * 2));
            energy += value * value;
        }
        double gain = Math.Sqrt(energy / 15_872) / (12_000 / Math.Sqrt(2));
        if (passband) Assert.InRange(gain, 0.99, 1.01);
        else Assert.InRange(gain, 0, 0.0032); // residual below -49.9 dB for this cohort
    }

    [Theory]
    [InlineData(-32768)]
    [InlineData(32767)]
    [InlineData(0)]
    public void Converter_ignores_sound_outside_the_one_second_selection_and_preserves_exact_dc(int value)
    {
        byte[] original = ValidationWave(24_072, 24_000);
        for (int frame = 24; frame < 24_024; frame++)
            BinaryPrimitives.WriteInt16LittleEndian(original.AsSpan(44 + frame * 2), (short)value);
        var held = StoryNarrationWav.ExtractValidationSample(original, 1, default);
        for (int frame = 0; frame < 16_000; frame++)
            Assert.Equal(value, BinaryPrimitives.ReadInt16LittleEndian(held.Bytes.AsSpan(44 + frame * 2)));
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.ExtractValidationSample(original, 4, default));
        Assert.Throws<OperationCanceledException>(() =>
            StoryNarrationWav.ExtractValidationSample(original, 1, new CancellationToken(true)));
    }

    private static byte[] ValidationWave(int frames, uint rate = 16_000)
    {
        byte[] source = Wave()[..44];
        Array.Resize(ref source, 44 + frames * 2);
        BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(4), (uint)source.Length - 8);
        BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(24), rate);
        BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(40), (uint)frames * 2);
        for (int i = 44; i < source.Length; i++) source[i] = (byte)(i % 251);
        return source;
    }

    private static byte[] Wave()
    {
        const int frames = 4410; // 100 ms of stereo, 44.1 kHz.
        byte[] wave = new byte[44 + frames * 4];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4), (uint)wave.Length - 8);
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(22), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(24), 44_100);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(28), 176_400);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(32), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(34), 16);
        "data"u8.CopyTo(wave.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(40), frames * 4);
        for (int i = 44; i < wave.Length; i++) wave[i] = (byte)(i % 251);
        return wave;
    }

    private static (Conversation Chat, ChatCharacterReferencePolicy.NarrationTarget Target) Story()
    {
        var chat = new Conversation();
        ChatMessage Add(string action, string content, string? scope = null)
        {
            var marker = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "user", Content = content,
                CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = action, CharacterStoryScopeId = scope };
            chat.Messages.Add(marker);
            return marker;
        }
        Add(ChatCharacterReferencePolicy.Pin, "Pin").CharacterReferenceDigest = new string('a', 64);
        string scope = Add(ChatCharacterReferencePolicy.StoryStart, "Local story").MessageId!;
        Add(ChatCharacterReferencePolicy.StoryScene, "One | Dawn | Walk", scope);
        return (chat, ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!);
    }

    private static ChatMessage Attach(Conversation chat, ChatCharacterReferencePolicy.NarrationTarget target, StoryNarrationReceipt receipt)
    {
        var marker = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = chat.Id,
            Role = "assistant", Content = "Narration", CharacterReferenceAction = ChatCharacterReferencePolicy.StoryNarration,
            CharacterStoryScopeId = target.ScopeId, CharacterStorySceneId = target.RevisionId, CharacterStoryNarration = receipt };
        chat.Messages.Add(marker);
        return marker;
    }

    private sealed class Root : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("parux-trim-fixture-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
