using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryNarrationPickerSelectionTests
{
    [Fact]
    public void The_pick_is_for_the_exact_scene_ordinal_and_not_a_sibling_track()
    {
        var chat = Board();
        var pick = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(chat, 1));
        var sibling = Assert.IsType<NarrationTarget>(MakeNarrationTarget(chat, 2));
        Add(chat, "assistant", StoryNarration, "Sibling narration", sibling.ScopeId, sibling.RevisionId);
        Assert.True(MatchesNarrationPickerSelection(chat, pick));

        Add(chat, "user", StoryEdit, "Dock | Fog | Wait", pick.Target.ScopeId, pick.Target.SceneId);
        Assert.False(MatchesNarrationPickerSelection(chat, pick));
        Assert.NotNull(CaptureNarrationPickerSelection(chat, 1));
        chat.IsIncognito = true;
        Assert.Null(CaptureNarrationPickerSelection(chat, 1));
    }

    [Fact]
    public void The_pick_can_replace_only_the_same_marker_and_immutable_receipt_it_reviewed()
    {
        var chat = Board();
        var initial = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(chat, 1));
        var track = Add(chat, "assistant", StoryNarration, "Original", initial.Target.ScopeId, initial.Target.RevisionId);
        var receipt = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        track.CharacterStoryNarration = receipt;
        Assert.False(MatchesNarrationPickerSelection(chat, initial));
        var replacement = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(chat, 1));
        Assert.True(MatchesNarrationPickerSelection(chat, replacement));
        track.CharacterStoryNarration = receipt with { };
        Assert.False(MatchesNarrationPickerSelection(chat, replacement));
        track.CharacterStoryNarration = receipt;
        Add(chat, "assistant", StoryNarrationClear, "Detached", initial.Target.ScopeId, initial.Target.RevisionId);
        Assert.False(MatchesNarrationPickerSelection(chat, replacement));
        Assert.False(MatchesNarrationPickerSelection(chat, initial));
    }

    [Theory]
    [InlineData("Check narration for storyboard scene 2.", "check-narration", 2)]
    [InlineData("Controlla la narrazione della scena 2 dello storyboard", "check-narration", 2)]
    [InlineData("/character story check-narration 2", "check-narration", 2)]
    [InlineData("Check narration for storyboard scene 0", "invalid", 0)]
    [InlineData("Check narration for storyboard scene 02", "invalid", 0)]
    [InlineData("Check narration for storyboard scene 13", "invalid", 0)]
    [InlineData("Check narration for storyboard scene 2 then replace it", "invalid", 0)]
    [InlineData("Check narration for storyboard scene 2?", null, 0)]
    [InlineData("Can you check narration for storyboard scene 2?", null, 0)]
    public void Exact_narration_verification_is_not_an_inference_or_generation_route(string text, string? command, int number)
    {
        var result = Parse(text, RouteKind.ChatNormal);
        Assert.Equal(command is null ? null : Story, result.Action);
        if (command is not null)
            Assert.Equal((command, number), (ParseStoryCommand(result.Prompt).Operation, ParseStoryCommand(result.Prompt).Number));
    }

    [Fact]
    public void Verification_is_bound_to_current_ordinal_scope_and_immutable_receipt()
    {
        var owner = Board();
        var original = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(owner, 1));
        var metadata = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        Assert.Null(Capture(owner, 1));
        var marker = Add(owner, "assistant", StoryNarration, "Exact narration", original.Target.ScopeId, original.Target.RevisionId);
        marker.CharacterStoryNarration = metadata with { Sha256 = "invalid" };
        Assert.Null(Capture(owner, 1));
        marker.CharacterStoryNarration = metadata;
        var reviewed = Assert.IsType<NarrationPickerSelection>(Capture(owner, 1));
        Assert.True(Current(owner, reviewed));
        Assert.Null(Capture(owner, 2));
        marker.CharacterStoryNarration = metadata with { };
        Assert.False(Current(owner, reviewed));
        marker.CharacterStoryNarration = metadata;
        Assert.True(Current(owner, reviewed));
        owner.IsIncognito = true;
        Assert.False(Current(owner, reviewed));
        Assert.Null(Capture(owner, 1));
        owner.IsIncognito = false;
        var sibling = Assert.IsType<NarrationTarget>(MakeNarrationTarget(owner, 2));
        Add(owner, "user", StoryMove, "1", sibling.ScopeId, sibling.SceneId);
        Assert.False(Current(owner, reviewed));
    }

    [Fact]
    public void Verification_does_not_fall_back_to_a_detached_or_older_receipt()
    {
        var owner = Board();
        var target = Assert.IsType<NarrationTarget>(MakeNarrationTarget(owner, 1));
        var metadata = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        Add(owner, "assistant", StoryNarration, "First", target.ScopeId, target.RevisionId).CharacterStoryNarration = metadata;
        var reviewed = Assert.IsType<NarrationPickerSelection>(Capture(owner, 1));
        Add(owner, "assistant", StoryNarrationClear, "Detached", target.ScopeId, target.RevisionId);
        Assert.Null(Capture(owner, 1));
        Assert.False(Current(owner, reviewed));
    }

    [Fact]
    public void Contextual_check_verifies_the_displayed_track_not_a_replacement_or_other_scene()
    {
        var owner = Board();
        var target = Assert.IsType<NarrationTarget>(MakeNarrationTarget(owner, 1));
        var sibling = Assert.IsType<NarrationTarget>(MakeNarrationTarget(owner, 2));
        var receipt = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        var marker = Add(owner, "assistant", StoryNarration, "Exact", target.ScopeId, target.RevisionId);
        marker.CharacterStoryNarration = receipt;
        Assert.Equal(1, CaptureDisplayedNarrationVerification(owner, marker, receipt)?.Number);
        Add(owner, "user", StoryMove, "1", sibling.ScopeId, sibling.SceneId);
        Assert.Equal(2, CaptureDisplayedNarrationVerification(owner, marker, receipt)?.Number);
        Assert.Null(CaptureDisplayedNarrationVerification(owner, marker, receipt with { }));
        Assert.Null(CaptureDisplayedNarrationVerification(Board(), marker, receipt));
        owner.IsIncognito = true;
        Assert.Null(CaptureDisplayedNarrationVerification(owner, marker, receipt));
        owner.IsIncognito = false;
        Add(owner, "assistant", StoryNarration, "Replacement", target.ScopeId, target.RevisionId)
            .CharacterStoryNarration = receipt with { AssetId = Guid.NewGuid().ToString("N") };
        Assert.Null(CaptureDisplayedNarrationVerification(owner, marker, receipt));
    }

    [Fact]
    public void The_contextual_action_passes_the_exact_row_and_visit_to_the_existing_read_only_check()
    {
        const string view = "src/PaRuX.App/Views/ChatView.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, view))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, view));
        string controls = source[source.IndexOf("private FrameworkElement BuildStoryNarrationActions(", StringComparison.Ordinal)
            ..source.IndexOf("private async Task ToggleStoryNarrationAsync(", StringComparison.Ordinal)];
        Assert.Contains("owner.IsIncognito || marker.CharacterStoryNarration is not { } receipt", controls);
        Assert.Contains("check.IsLoaded && ReferenceEquals(check.XamlRoot, root) && OwnsComposerVisit(owner, visit)", controls);
        Assert.Contains("CheckDisplayedStoryNarrationAsync(owner, revision, marker, receipt, Owns)", controls);
        Assert.Contains("StoryNarrationPreview", controls);
        Assert.Contains("StoryNarrationVerify", controls);
    }

    [Theory]
    [InlineData("same visit", true)]
    [InlineData("other owner", false)]
    [InlineData("leave and return", false)]
    [InlineData("reopened board", false)]
    [InlineData("reordered target", false)]
    [InlineData("changed motion", false)]
    [InlineData("changed empty marker", false)]
    [InlineData("later unrelated narration", true)]
    public void Generated_track_owns_only_the_original_voice_request_visit_and_saved_scene_activation(string change, bool eligible)
    {
        var owner = Board();
        var current = owner;
        const long visit = 8;
        long currentVisit = visit;
        var review = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(owner, 1));
        var target = review.Target;
        switch (change)
        {
            case "other owner": current = Board(); break;
            case "leave and return": currentVisit += 2; break;
            case "reopened board":
                var closed = Add(owner, "user", StoryClose, "close", target.ScopeId);
                var reopened = Add(owner, "user", StoryReopen, "reopen", target.ScopeId);
                reopened.CharacterStoryLifecycleParentId = closed.MessageId;
                reopened.CharacterReferenceDigest = new string('A', 64);
                Assert.Equal(reopened.MessageId, ReadStoryboard(owner)?.ReopenedById);
                break;
            case "reordered target":
                var moved = MakeNarrationTarget(owner, 2)!;
                Add(owner, "user", StoryMove, "1", moved.ScopeId, moved.SceneId);
                break;
            case "changed motion": Add(owner, "user", StoryEdit, "Dock | Dawn | Wait", target.ScopeId, target.SceneId); break;
            case "changed empty marker":
                Add(owner, "assistant", StoryNarrationClear, "Detached", target.ScopeId, target.RevisionId);
                break;
            case "later unrelated narration":
                var sibling = MakeNarrationTarget(owner, 2)!;
                Add(owner, "assistant", StoryNarration, "Other scene", sibling.ScopeId, sibling.RevisionId);
                break;
        }

        Assert.Equal(eligible, OwnsGeneratedNarrationVisit(owner, visit, current, currentVisit, review));
    }

    [Fact]
    public void Generated_request_uses_the_original_snapshot_through_intake_and_under_the_marker_save_gate()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int generated = source.IndexOf("private async Task GenerateStoryNarrationAsync", StringComparison.Ordinal);
        string request = source[generated..source.IndexOf("internal Task CheckDisplayedStoryNarrationAsync", generated, StringComparison.Ordinal)];
        Assert.Contains("long visit = ConversationRevision;", request);
        Assert.Contains("OwnsGeneratedNarrationVisit(", request);
        Assert.Contains("HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", request);
        Assert.Contains("ownsIntake: OwnsGeneration, generatedCheckpoint: checkpoint", request);
        Assert.Contains("watchConversation = generated || editExistingPcm || copy is not null;", source);
        Assert.Contains("ConversationChanged += StopForRetiredEdit;", source);
        int save = source.IndexOf("private bool PersistStoryNarrationMarker", StringComparison.Ordinal);
        string marker = source[save..];
        int locked = marker.IndexOf("lock (_persistGate)", StringComparison.Ordinal);
        int exact = marker.IndexOf("ownsIntake is not null && !ownsIntake()", StringComparison.Ordinal);
        int persist = marker.IndexOf("HistoryStore.SaveGeneratedStoryboardNarration(", StringComparison.Ordinal);
        int attach = marker.IndexOf("owner.Messages.Add(marker);", persist, StringComparison.Ordinal);
        Assert.True(locked >= 0 && exact > locked && persist > exact && attach > persist);
        Assert.Contains("persist: !generated", source);
        string history = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "HistoryStore.cs"));
        int reviewed = history.IndexOf("internal static GeneratedNarrationCommit? SaveGeneratedStoryboardNarration", StringComparison.Ordinal);
        int ordinary = history.IndexOf("internal static bool SaveNamedStoryboardSceneEdit", reviewed, StringComparison.Ordinal);
        Assert.True(reviewed >= 0 && ordinary > reviewed);
        string stage = history[reviewed..ordinary];
        Assert.Contains("CloneConversation(owner)", stage);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)", stage);
        Assert.Contains("confirmExactWrite: ownsWrite", stage);
        Assert.Contains("SaveCore(staged, localCheckpoint: false", stage);
        Assert.Contains("|| confirmExactWrite is not null || pairedImport is not null\n                        ? OpenExistingHistory(SqliteOpenMode.ReadWrite) : Open()", history.Replace("\r\n", "\n"));
        int reservation = history.IndexOf("if (confirmExactWrite is not null)", ordinary, StringComparison.Ordinal);
        int commit = history.IndexOf("guardedWrite?.Commit();", reservation, StringComparison.Ordinal);
        Assert.True(reservation > ordinary && commit > reservation);
        Assert.Contains("affected != 1", history[reservation..commit]);
        Assert.Contains("ReadNamedStoryboardCheckpoint", history[reservation..commit]);
        Assert.Contains("!confirmExactWrite()", history[reservation..commit]);
    }

    [Theory]
    [InlineData("0", "10", true)]
    [InlineData("1", "3", true)]
    [InlineData("9", "10", true)]
    [InlineData("0", "11", false)]
    [InlineData("3", "3", false)]
    [InlineData("3", "2", false)]
    [InlineData("-1", "3", false)]
    [InlineData("1 ", "3", false)]
    [InlineData("1", "٣", false)]
    [InlineData("1", "3\0", false)]
    [InlineData("100000", "3", false)]
    public void Only_bounded_whole_milliseconds_inside_the_recorded_track_are_selectable(string start, string end, bool allowed)
    {
        var receipt = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 44 + 441 * 4, 441, 44_100, 2);
        Assert.Equal(allowed, StoryNarrationWav.PreviewRange.TryParse(start, end, receipt, out _));
    }

    [Fact]
    public async Task Reopened_exact_track_previews_only_whole_original_stereo_frames_without_saving_or_resampling()
    {
        var root = Directory.CreateTempSubdirectory("parux-narration-range-");
        try
        {
            var owner = Board();
            var target = MakeNarrationTarget(owner, 1)!;
            byte[] wave = SyntheticStereoWave();
            var saved = await StoryNarrationWav.SaveAsync(StoryNarrationWav.ScopedDirectory(root.FullName, target),
                StoryNarrationWav.Parse(wave), default);
            Add(owner, "assistant", StoryNarration, "Exact", target.ScopeId, target.RevisionId).CharacterStoryNarration = saved.Receipt;
            owner = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
                System.Text.Json.JsonSerializer.Serialize(owner))!;
            var selection = CaptureNarrationVerification(owner, 1)!;
            var range = new StoryNarrationWav.PreviewRange(1, 3);
            byte[] playback = await StoryNarrationWav.ReadPreviewRangeAsync(root.FullName, owner, selection, range, () => true, default);
            var parsed = StoryNarrationWav.Parse(playback);
            Assert.Equal((87, 44_100, 2), (parsed.Frames, parsed.Rate, parsed.Channels));
            Assert.Equal(wave.Skip(44 + 45 * 4).Take(87 * 4), playback.Skip(44));
            Assert.Equal(wave, await File.ReadAllBytesAsync(saved.FullPath));
            Assert.Single(root.GetFiles("*", SearchOption.AllDirectories));

            int scopeReads = 0;
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadPreviewRangeAsync(root.FullName,
                owner, selection, range, () => ++scopeReads == 1, default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StoryNarrationWav.ReadPreviewRangeAsync(root.FullName,
                owner, selection, range, () => true, new CancellationToken(canceled: true)));
            byte[] changed = (byte[])wave.Clone();
            changed[46] ^= 1;
            await File.WriteAllBytesAsync(saved.FullPath, changed);
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadPreviewRangeAsync(root.FullName,
                owner, selection, range, () => true, default));
            await File.WriteAllBytesAsync(saved.FullPath, wave);
            owner.IsIncognito = true;
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadPreviewRangeAsync(root.FullName,
                owner, selection, range, () => true, default));
            owner.IsIncognito = false;
            Add(owner, "assistant", StoryNarrationClear, "Removed", target.ScopeId, target.RevisionId);
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryNarrationWav.ReadPreviewRangeAsync(root.FullName,
                owner, selection, range, () => true, default));
            Assert.Equal(wave, await File.ReadAllBytesAsync(saved.FullPath));
            Assert.Single(root.GetFiles("*", SearchOption.AllDirectories));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void The_range_button_plays_only_after_explicit_bounds_and_exact_unchanged_idle_player()
    {
        const string view = "src/PaRuX.App/Views/ChatView.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, view))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, view));
        string controls = source[source.IndexOf("private async Task PreviewStoryNarrationRangeAsync(", StringComparison.Ordinal)
            ..source.IndexOf("private async Task ToggleStoryNarrationAsync(", StringComparison.Ordinal)];
        Assert.Contains("generation == _readAloudReviewGeneration", controls);
        Assert.Contains("OwnsComposerVisit(owner, origin)", controls);
        Assert.Contains("await prompt.ShowAsync() != ContentDialogResult.Primary", controls);
        Assert.Contains("if (!Current()) return;\n            await ToggleStoryNarrationAsync(trigger, owner, marker, exact, wave);", controls);
        Assert.Contains("() => ReferenceEquals(owner, Conversation) && !owner.IsIncognito && !GamingManager.Current.IsActive && ownsView()",
            File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.StoryNarration.cs")));
        Assert.DoesNotContain("SaveAsync", controls);
        Assert.DoesNotContain("Synthesize", controls);
    }

    private static byte[] SyntheticStereoWave()
    {
        int bytes = 441 * 4;
        byte[] wave = new byte[44 + bytes];
        "RIFF"u8.CopyTo(wave.AsSpan(0));
        Write(4, 36 + bytes);
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        Write(16, 16);
        Write(20, 1 | (2 << 16));
        Write(24, 44_100);
        Write(28, 44_100 * 4);
        Write(32, 4 | (16 << 16));
        "data"u8.CopyTo(wave.AsSpan(36));
        Write(40, bytes);
        for (int i = 0; i < bytes; i++) wave[44 + i] = (byte)(i * 43);
        return wave;
        void Write(int offset, int value) =>
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(offset), value);
    }

    private static NarrationPickerSelection? Capture(Conversation chat, int number) =>
        (NarrationPickerSelection?)Rule("CaptureNarrationVerification").Invoke(null, [chat, number]);

    private static bool Current(Conversation chat, NarrationPickerSelection selection) =>
        (bool)Rule("MatchesNarrationVerification").Invoke(null, [chat, selection])!;

    private static System.Reflection.MethodInfo Rule(string name) =>
        typeof(ChatCharacterReferencePolicy).GetMethod(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"Missing narration verification rule: {name}.");

    private static Conversation Board()
    {
        var owner = new Conversation();
        Add(owner, "user", Pin, "Reference").CharacterReferenceDigest = new string('A', 64);
        Add(owner, "user", StoryStart, "Storyboard");
        Add(owner, "user", StoryScene, "Dock | Dawn | Walk");
        Add(owner, "user", StoryScene, "Hill | Noon | Wait");
        return owner;
    }

    private static ChatMessage Add(Conversation chat, string role, string action, string content,
        string? scope = null, string? revision = null)
    {
        var message = new ChatMessage
        {
            Role = role, Content = content, MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = revision
        };
        chat.Messages.Add(message);
        return message;
    }
}
