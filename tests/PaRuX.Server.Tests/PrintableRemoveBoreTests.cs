using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRemoveBoreTests
{
    private const string Remove = "Remove the last added through hole";
    private const string Stand = "Create a tilted phone stand for a phone 72 mm wide and 8 mm thick";
    private const string Clip = "Create a cable clip for a 5 mm cable";

    private static PrintableDesignService Local() =>
        new((_, _) => throw new InvalidOperationException("A deterministic bore undo must not call a model."));

    [Fact]
    public async Task Undo_makes_the_exact_previous_stand_with_one_hole_and_the_same_height_scale()
    {
        var service = Local();
        var raised = Reference(Stand) with { HeightScale = 1.10 };
        var first = await service.ReviseAsync("Add a 5 mm through hole at X=-16 Y=-25 mm", raised.Serialize(), default);
        Assert.True(first.ErrorCode == "", first.Error);
        var second = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", first.RecipeJson!, default);
        Assert.True(second.ErrorCode == "", second.Error);
        Assert.NotEqual(first.StlBase64, second.StlBase64);
        var wrongReceipt = await service.ReviseAsync(Remove, second.RecipeJson!, default, Digest(first));
        Assert.Equal("hole_undo_receipt_changed", wrongReceipt.ErrorCode);
        Assert.Empty(wrongReceipt.StlBase64);
        var undo = await service.ReviseAsync(Remove, second.RecipeJson!, default, Digest(second));
        Assert.True(undo.ErrorCode == "", undo.Error);
        Assert.Equal("deterministic_revision", undo.GenerationKind);
        Assert.Equal(first.StlBase64, undo.StlBase64);
        Assert.Equal(first.RecipeJson, undo.RecipeJson);
        Assert.Equal(1.10, PrintableRecipe.Read(undo.RecipeJson!)!.HeightScale);
        Assert.Equal((second.WidthMm, second.DepthMm, second.HeightMm), (undo.WidthMm, undo.DepthMm, undo.HeightMm));
        Assert.True(undo.VolumeCm3 > second.VolumeCm3);
        Assert.Equal(5, PrintableRecipe.Read(second.RecipeJson!)!.Parts.Length);
    }

    [Fact]
    public async Task No_bore_clip_title_only_mismatch_and_altered_cutter_never_emit_a_copy()
    {
        var stand = Reference(Stand);
        var service = Local();
        var valid = PrintableStlBuilder.PlanThroughHole(stand.Parts, new(-16, -29), 5)!;
        Assert.NotNull(valid);
        foreach (var bad in new[]
        {
            Reference(Clip), stand,
            stand with { Parts = [..stand.Parts, valid with { Rz = 10 }] },
            stand with { Parts = [..stand.Parts, valid with { Z = 0 }] },
            stand with { Parts = [stand.Parts[0] with { Width = 80 }, .. stand.Parts[1..], valid] }
        })
        {
            var refused = await service.ReviseAsync(Remove, bad.Serialize(), default, new string('a', 64));
            Assert.Equal("hole_undo_unavailable", refused.ErrorCode);
            Assert.Empty(refused.StlBase64);
        }
    }

    [Fact]
    public async Task Missing_target_invalid_recipe_and_cancellation_fail_without_a_model()
    {
        var service = Local();
        var missing = await service.DesignAsync(Remove, default);
        Assert.Equal("revision_target_required", missing.ErrorCode);
        Assert.Empty(missing.StlBase64);
        var noReceipt = await service.ReviseAsync(Remove, Reference(Stand).Serialize(), default);
        Assert.Equal("hole_undo_receipt_required", noReceipt.ErrorCode);
        Assert.Empty(noReceipt.StlBase64);
        var invalid = await service.ReviseAsync(Remove, "{}", default, new string('a', 64));
        Assert.Equal("invalid_recipe", invalid.ErrorCode);
        Assert.Empty(invalid.StlBase64);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ReviseAsync(Remove, Reference(Stand).Serialize(), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Command_is_explicit_bilingual_and_cannot_parse_as_a_new_bore()
    {
        Assert.True(PrintableHoleRevision.IsSupportedRevision(Remove));
        Assert.True(PrintableHoleRevision.IsRemoveLatestBore("Rimuovi l’ultimo foro passante aggiunto."));
        Assert.False(PrintableHoleRevision.IsRemoveLatestBore(Remove + " and resize the STL"));
        Assert.False(PrintableHoleRevision.IsRemoveLatestBore(Remove + "\n"));
        Assert.False(PrintableHoleRevision.TryParse(Remove, out _));
    }

    [Theory]
    [InlineData("Resize the last added through hole to 6 mm", 6)]
    [InlineData("Ridimensiona l’ultimo foro passante aggiunto a 4,5 mm.", 4.5)]
    public async Task Resize_replaces_only_the_latest_cutter_on_a_raised_two_hole_stand(string command, double diameter)
    {
        var service = Local();
        var raised = Reference(Stand) with { HeightScale = 1.10 };
        var first = await service.ReviseAsync("Add a 5 mm through hole at X=-16 Y=-25 mm", raised.Serialize(), default);
        Assert.True(first.ErrorCode == "", first.Error);
        var source = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", first.RecipeJson!, default);
        Assert.True(source.ErrorCode == "", source.Error);
        string sourceBytes = source.StlBase64;
        var expected = await service.ReviseAsync(FormattableString.Invariant(
            $"Add a {diameter:0.#} mm through hole at X=16 Y=-25 mm"), first.RecipeJson!, default);
        Assert.True(expected.ErrorCode == "", expected.Error);
        var resized = await service.ReviseBoundAsync(command, source.RecipeJson!, Digest(source), default);
        Assert.True(resized.ErrorCode == "", resized.Error);
        Assert.Equal(expected.StlBase64, resized.StlBase64);
        Assert.Equal(expected.RecipeJson, resized.RecipeJson);
        Assert.Equal(sourceBytes, source.StlBase64);
        Assert.Equal(0f, GroundZ(resized.StlBase64));
        Assert.Equal(0f, GroundZ(source.StlBase64));
        Assert.Equal((source.WidthMm, source.DepthMm, source.HeightMm), (resized.WidthMm, resized.DepthMm, resized.HeightMm));
        var prior = PrintableRecipe.Read(source.RecipeJson!)!;
        var after = PrintableRecipe.Read(resized.RecipeJson!)!;
        Assert.Equal(prior.HeightScale, after.HeightScale);
        Assert.Equal(prior.Parts[..^1], after.Parts[..^1]);
        Assert.Equal((prior.Parts[^1].X, prior.Parts[^1].Y, diameter), (after.Parts[^1].X, after.Parts[^1].Y, after.Parts[^1].Width));
        // The response rounds volume for display; a small physical increase may display identically.
        Assert.True(diameter < 5 ? resized.VolumeCm3 >= source.VolumeCm3 : resized.VolumeCm3 <= source.VolumeCm3);
        var restored = await service.ReviseAsync(Remove, resized.RecipeJson!, default, Digest(resized));
        Assert.True(restored.ErrorCode == "", restored.Error);
        Assert.Equal(first.StlBase64, restored.StlBase64);
    }

    [Fact]
    public async Task Resize_never_accepts_unknown_source_unchanged_hole_or_invalid_diameter()
    {
        const string resize = "Resize the last added through hole to 6 mm";
        var service = Local();
        var stand = Reference(Stand);
        Assert.Equal("revision_target_required", (await service.DesignAsync(resize, default)).ErrorCode);
        var bare = await service.DesignAsync(Stand, default);
        Assert.Equal("hole_resize_unavailable", (await service.ReviseBoundAsync(resize, bare.RecipeJson!, Digest(bare), default)).ErrorCode);
        var source = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", stand.Serialize(), default);
        Assert.True(source.ErrorCode == "", source.Error);
        foreach (var (command, digest, error) in new[]
        {
            (resize, (string?)null, "revision_receipt_required"),
            (resize, Digest(bare), "revision_receipt_changed"),
            ("Resize the last added through hole to 5 mm", Digest(source), "hole_resize_unchanged"),
            ("Resize the last added through hole to 30 mm", Digest(source), "hole_resize_invalid_diameter"),
            ("Resize the last added through hole to 6.25 mm", Digest(source), "hole_resize_invalid_diameter"),
            ("Resize the last added through hole to -1 mm", Digest(source), "hole_resize_invalid_diameter"),
            ("Ridimensiona l’ultimo foro passante aggiunto a 6,250 mm", Digest(source), "hole_resize_invalid_diameter")
        })
        {
            var refusal = await service.ReviseAsync(command, source.RecipeJson!, default, digest);
            Assert.Equal(error, refusal.ErrorCode);
            Assert.Empty(refusal.StlBase64);
        }
        Assert.True(PrintableHoleRevision.IsLatestBoreResizeIntent("Resize the last added through hole to 30 mm"));
        Assert.True(PrintableHoleRevision.IsLatestBoreResizeIntent("Resize the last added through hole to -1 mm"));
        Assert.True(PrintableHoleRevision.IsLatestBoreResizeIntent("Ridimensiona l’ultimo foro passante aggiunto a 6,250 mm"));
        Assert.False(PrintableHoleRevision.IsLatestBoreResizeIntent(resize + " and add a hole"));
        Assert.False(PrintableHoleRevision.IsLatestBoreResizeIntent(resize + "\n"));
        Assert.True(PrintableHoleRevision.IsSupportedRevision(resize));
        Assert.False(PrintableHoleRevision.TryParse(resize, out _));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ReviseBoundAsync(resize, source.RecipeJson!, Digest(source), new CancellationToken(true)));
    }

    [Fact]
    public async Task Move_reopens_the_exact_raised_stand_at_a_disjoint_offset_without_changing_the_other_hole()
    {
        const string move = "Sposta l’ultimo foro passante aggiunto a X=6 Y=-25 mm";
        var service = Local();
        var originalRecipe = Reference(Stand) with { HeightScale = 1.10 };
        var first = await service.ReviseAsync("Add a 5 mm through hole at X=-16 Y=-25 mm", originalRecipe.Serialize(), default);
        Assert.True(first.ErrorCode == "", first.Error);
        var source = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", first.RecipeJson!, default);
        Assert.True(source.ErrorCode == "", source.Error);
        string sourceBytes = source.StlBase64;
        string digest = Digest(source);
        var expected = await service.ReviseAsync("Add a 5 mm through hole at X=6 Y=-25 mm", first.RecipeJson!, default);
        Assert.True(expected.ErrorCode == "", expected.Error);

        var moved = await service.ReviseBoundAsync(move, source.RecipeJson!, digest, default);
        Assert.True(moved.ErrorCode == "", moved.Error);
        Assert.Equal(expected.StlBase64, moved.StlBase64);
        Assert.Equal(expected.RecipeJson, moved.RecipeJson);
        Assert.NotEqual(sourceBytes, moved.StlBase64);
        Assert.Equal(sourceBytes, source.StlBase64);
        Assert.Equal(digest, Digest(source));
        Assert.Equal(0f, GroundZ(moved.StlBase64));
        Assert.Equal((source.WidthMm, source.DepthMm, source.HeightMm), (moved.WidthMm, moved.DepthMm, moved.HeightMm));

        var oldRecipe = PrintableRecipe.Read(source.RecipeJson!)!;
        var newRecipe = PrintableRecipe.Read(moved.RecipeJson!)!;
        Assert.Equal(oldRecipe.Parts[..^1], newRecipe.Parts[..^1]);
        Assert.Equal(oldRecipe.Parts[^1].Width, newRecipe.Parts[^1].Width);
        Assert.Equal(oldRecipe.HeightScale, newRecipe.HeightScale);
        var restored = await service.ReviseBoundAsync(Remove, moved.RecipeJson!, Digest(moved), default);
        Assert.True(restored.ErrorCode == "", restored.Error);
        Assert.Equal(first.StlBase64, restored.StlBase64);
    }

    [Fact]
    public async Task Move_never_dispatches_a_model_or_replaces_the_original_without_receipt_and_clearance()
    {
        const string move = "Move the last added through hole to X=6 Y=-25 mm";
        var service = Local();
        Assert.Equal("revision_target_required", (await service.DesignAsync(move, default)).ErrorCode);
        var bare = await service.DesignAsync(Stand, default);
        Assert.Equal("hole_move_unavailable", (await service.ReviseBoundAsync(move, bare.RecipeJson!, Digest(bare), default)).ErrorCode);
        var first = await service.ReviseAsync("Add a 5 mm through hole at X=-16 Y=-25 mm", bare.RecipeJson!, default);
        Assert.True(first.ErrorCode == "", first.Error);
        var source = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", first.RecipeJson!, default);
        Assert.True(source.ErrorCode == "", source.Error);
        string exact = Digest(source);
        foreach (var (command, digest, error) in new[]
        {
            (move, (string?)null, "revision_receipt_required"),
            (move, Digest(bare), "revision_receipt_changed"),
            ("Move the last added through hole to X=16 Y=-25 mm", exact, "hole_move_unchanged"),
            ("Move the last added through hole to X=15 Y=-25 mm", exact, "hole_move_overlap"),
            ("Move the last added through hole to X=-16 Y=-25 mm", exact, "hole_move_clearance"),
            ("Move the last added through hole to X=90 Y=90 mm", exact, "hole_move_clearance"),
            ("Move the last added through hole to X=6 Y=-25", exact, "hole_move_invalid_position"),
            ("Move the last added through hole to X=6", exact, "hole_move_invalid_position"),
            ("Move the last added through hole to X=6 Y=-25 cm", exact, "hole_move_invalid_position"),
            ("Move the last added through hole to X=6 Y=-25 mm and resize it", exact, "hole_move_invalid_position")
        })
        {
            var refusal = await service.ReviseAsync(command, source.RecipeJson!, default, digest);
            Assert.Equal(error, refusal.ErrorCode);
            Assert.Empty(refusal.StlBase64);
        }
        Assert.Equal(exact, Digest(source));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ReviseBoundAsync(move, source.RecipeJson!, exact, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("Move the last added through hole to X=6 Y=-25 mm", true)]
    [InlineData("Sposta l'ultimo foro passante aggiunto a X=6,5 Y=-25 mm.", true)]
    [InlineData("Move the last added through hole to X=6 Y=-25", false)]
    [InlineData("Move the last added through hole to X=6 Y=-25 mm and enlarge it", false)]
    public void Move_chat_binding_only_accepts_complete_units_and_the_exact_immediate_receipt(string command, bool accepted)
    {
        var owner = new Conversation();
        var target = new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            PrintableRecipeOwnerId = owner.Id, PrintableRecipeJson = "synthetic recipe",
            PrintableStlSha256 = new('a', 64),
            Attachments = [new ChatAttachment { MediaType = "model/stl", LocalPath = "synthetic.stl" }]
        };
        owner.Messages.Add(target);
        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(owner, command);
        Assert.Equal(accepted, ReferenceEquals(target, plan.Target));
        if (!accepted) return;
        Assert.False(plan.NeedsPosition);
        Assert.Null(plan.ResolvedInstruction);
        string notice = ChatPrintableRevisionPolicy.DescribeCompletedRevision(command, (en, _) => en);
        Assert.Contains("bounding box center", notice);
        Assert.Contains("diameter is unchanged", notice);
        var request = new ChatMessage
        {
            Role = "user", Content = command,
            PrintableRecipeOwnerId = owner.Id, PrintableRevisionTargetId = target.MessageId
        };
        var reply = new ChatMessage { Role = "assistant" };
        owner.Messages.Add(request);
        owner.Messages.Add(reply);
        var captured = ChatPrintableRevisionPolicy.CaptureRevisionSource(owner, 2, request, reply);
        Assert.NotNull(captured);
        Assert.True(captured.Matches(owner, 2));
        Assert.False(captured.Matches(owner, 3));
        Assert.False(captured.Matches(new Conversation { Messages = [.. owner.Messages] }, 2));
        target.PrintableStlSha256 = new('b', 64);
        Assert.False(captured.Matches(owner, 2));
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(owner, command).Target);
    }

    [Theory]
    [InlineData("Move and resize the last added through hole to X=6 Y=-25 mm, diameter 6 mm", 6)]
    [InlineData("Sposta e ridimensiona l’ultimo foro a X=6 Y=-25 mm, diametro 4,5 mm.", 4.5)]
    public async Task Combined_edit_emits_one_exact_new_stl_and_preserves_every_earlier_part(string command, double diameter)
    {
        var service = Local();
        var originalRecipe = Reference(Stand) with { HeightScale = 1.10 };
        var first = await service.ReviseAsync("Add a 5 mm through hole at X=-16 Y=-25 mm", originalRecipe.Serialize(), default);
        Assert.True(first.ErrorCode == "", first.Error);
        var source = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", first.RecipeJson!, default);
        Assert.True(source.ErrorCode == "", source.Error);
        byte[] before = Convert.FromBase64String(source.StlBase64);
        string digest = Digest(source);
        var expected = await service.ReviseAsync(FormattableString.Invariant(
            $"Add a {diameter:0.#} mm through hole at X=6 Y=-25 mm"), first.RecipeJson!, default);
        Assert.True(expected.ErrorCode == "", expected.Error);

        var changed = await service.ReviseBoundAsync(command, source.RecipeJson!, digest, default);
        Assert.True(changed.ErrorCode == "", changed.Error);
        Assert.Equal("deterministic_revision", changed.GenerationKind);
        Assert.Equal(expected.StlBase64, changed.StlBase64);
        Assert.Equal(expected.RecipeJson, changed.RecipeJson);
        Assert.NotEqual(source.StlBase64, changed.StlBase64);
        Assert.Equal(before, Convert.FromBase64String(source.StlBase64));
        Assert.Equal(digest, Digest(source));
        Assert.Equal(0f, GroundZ(changed.StlBase64));
        Assert.Equal((source.WidthMm, source.DepthMm, source.HeightMm), (changed.WidthMm, changed.DepthMm, changed.HeightMm));
        var oldRecipe = PrintableRecipe.Read(source.RecipeJson!)!;
        var newRecipe = PrintableRecipe.Read(changed.RecipeJson!)!;
        Assert.Equal(oldRecipe.Parts[..^1], newRecipe.Parts[..^1]);
        Assert.Equal(diameter, newRecipe.Parts[^1].Width);
        Assert.Equal(oldRecipe.HeightScale, newRecipe.HeightScale);
        var restored = await service.ReviseBoundAsync(Remove, changed.RecipeJson!, Digest(changed), default);
        Assert.True(restored.ErrorCode == "", restored.Error);
        Assert.Equal(first.StlBase64, restored.StlBase64);
    }

    [Fact]
    public async Task Combined_edit_requires_existing_phone_stand_explicit_change_and_exact_receipt_before_one_output()
    {
        const string combined = "Move and resize the last added through hole to X=6 Y=-25 mm, diameter 6 mm";
        var service = Local();
        var stand = await service.DesignAsync(Stand, default);
        var clip = await service.DesignAsync(Clip, default);
        var source = await service.ReviseAsync("Add a 5 mm through hole at X=16 Y=-25 mm", stand.RecipeJson!, default);
        Assert.True(source.ErrorCode == "", source.Error);
        string exact = Digest(source);
        Assert.Equal("revision_target_required", (await service.DesignAsync(combined, default)).ErrorCode);
        Assert.Equal("revision_target_required", (await service.DesignAsync(combined + " plus an edit", default)).ErrorCode);
        foreach (var (instruction, recipe, receipt, error) in new[]
        {
            (combined, source.RecipeJson!, (string?)null, "revision_receipt_required"),
            (combined, source.RecipeJson!, Digest(stand), "revision_receipt_changed"),
            (combined, stand.RecipeJson!, Digest(stand), "hole_move_resize_unavailable"),
            (combined, clip.RecipeJson!, Digest(clip), "hole_move_resize_unavailable"),
            (combined.Replace("diameter 6", "diameter 30"), source.RecipeJson!, exact, "hole_move_resize_invalid"),
            (combined.Replace("diameter 6", "diameter 5"), source.RecipeJson!, exact, "hole_move_resize_unchanged"),
            (combined.Replace("X=6", "X=16"), source.RecipeJson!, exact, "hole_move_unchanged"),
            (combined.Replace("X=6", "X=9"), source.RecipeJson!, exact, "hole_move_overlap"),
            (combined.Replace("X=6", "X=-90"), source.RecipeJson!, exact, "hole_move_resize_clearance")
        })
        {
            var refusal = await service.ReviseBoundAsync(instruction, recipe, receipt, default);
            Assert.Equal(error, refusal.ErrorCode);
            Assert.Empty(refusal.StlBase64);
            Assert.Empty(refusal.PreviewPngBase64);
            Assert.Null(refusal.RecipeJson);
        }
        Assert.Equal(exact, Digest(source));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ReviseBoundAsync(combined, source.RecipeJson!, exact, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("Move and resize the last added through hole to X=6 Y=-25 mm, diameter 6 mm", true)]
    [InlineData("Move and resize the last added through hole to X=-90.0 Y=-90.0 mm, diameter 20.0 mm", true)]
    [InlineData("Sposta e ridimensiona l'ultimo foro a X=6,5 Y=-25 mm, diametro 4,5 mm.", true)]
    [InlineData("Move and resize the last added through hole to X=6 Y=-25 mm, diametro 6 mm", false)]
    [InlineData("Move and resize the last added through hole to X=6 Y=-25 mm, diameter 6.25 mm", false)]
    [InlineData("Move and resize the last added through hole to X=6 Y=-25 mm, diameter 6 mm then add a second hole", false)]
    [InlineData("Sposta e ridimensiona l'ultimo foro a X=6 Y=-25 mm, diametro 6 mm\n", false)]
    public void Combined_intent_never_substitutes_a_different_chat_or_a_different_operation(string instruction, bool supported)
    {
        var owner = new Conversation();
        var target = new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            PrintableRecipeOwnerId = owner.Id, PrintableRecipeJson = "synthetic recipe",
            PrintableStlSha256 = new('a', 64),
            Attachments = [new ChatAttachment { MediaType = "model/stl", LocalPath = "synthetic.stl" }]
        };
        owner.Messages.Add(target);
        Assert.True(PrintableHoleRevision.IsLatestBoreMoveResizeIntent(instruction));
        Assert.Equal(supported, PrintableHoleRevision.IsSupportedRevision(instruction));
        Assert.False(PrintableHoleRevision.TryParse(instruction, out _));
        Assert.False(PrintableHoleRevision.TryMoveLatestBore(instruction, out _, out _));
        Assert.False(PrintableHoleRevision.TryResizeLatestBore(instruction, out _));
        if (!supported)
        {
            Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(owner, instruction).Target);
            return;
        }
        Assert.Same(target, ChatPrintableRevisionPolicy.InspectFollowUp(owner, instruction).Target);
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(new Conversation { Messages = [target] }, instruction).Target);
        var request = new ChatMessage { Role = "user", Content = instruction,
            PrintableRecipeOwnerId = owner.Id, PrintableRevisionTargetId = target.MessageId };
        var reply = new ChatMessage { Role = "assistant" };
        owner.Messages.AddRange([request, reply]);
        var receipt = ChatPrintableRevisionPolicy.CaptureRevisionSource(owner, 2, request, reply);
        Assert.NotNull(receipt);
        Assert.True(receipt.Matches(owner, 2));
        Assert.False(receipt.Matches(owner, 3));
        owner.IsIncognito = true;
        Assert.False(receipt.Matches(owner, 2));
        owner.Messages.RemoveRange(1, 2);
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(owner, instruction).Target);
        owner.Messages.AddRange([request, reply]);
        owner.IsIncognito = false;
        owner.Messages.Insert(0, new ChatMessage { Role = "assistant", MessageId = target.MessageId });
        Assert.False(receipt.Matches(owner, 2));
        Assert.Null(ChatPrintableRevisionPolicy.CaptureRevisionSource(owner, 2, request, reply));
        string notice = ChatPrintableRevisionPolicy.DescribeCompletedRevision(instruction, (en, _) => en);
        Assert.Contains("moved to X=", notice);
        Assert.Contains("and now measures", notice);
    }

    [Fact]
    public void Combined_intent_reaches_only_the_explicit_bound_revision_entry_points()
    {
        const string app = "src/PaRuX.App/";
        string session = Read(app + "Services/ChatSession.cs");
        string dictation = Read(app + "Services/ChatSession.DictationAdmission.cs");
        string edit = Read(app + "Services/ChatSession.PrintableRevision.cs");
        string review = Read(app + "Views/ChatView.PrintableRevision.cs");
        Assert.Contains("|| clipRefit || standRefit || moveResizeBore", session);
        Assert.Contains("!Conversation.IsIncognito && (!incompatiblePrintable || clipRefit || standRefit || moveResizeBore)", session);
        Assert.Contains("TrySendPrintableFollowUp(text, incompatiblePrintable)", session);
        Assert.Contains("|| PrintableHoleRevision.IsLatestBoreMoveResizeIntent(text)", dictation);
        Assert.Contains("moveResize && (incompatibleInput || !PrintableHoleRevision.TryMoveResizeLatestBore(text, out _))", edit);
        // 8003bba69: the stand refit shares the ordinary-chat-only rule with the combined move and resize.
        Assert.Contains("bool ordinaryOnly = PrintableHoleRevision.IsLatestBoreMoveResizeIntent(instruction)", edit);
        Assert.Contains("|| PrintableReferencePhrasing.IsStandRefitIntent(instruction);", edit);
        Assert.Contains("(!ordinaryOnly || !owner.IsIncognito)", edit);
        Assert.Contains("TryMoveResizeLatestBore(text, out _)", review);
        int click = review.IndexOf("dialog.PrimaryButtonClick +=", StringComparison.Ordinal);
        int dispatch = review.IndexOf("scope.Session.RevisePrintableAsync(scope.Owner, scope.Message, instruction, scope.IsCurrent)", StringComparison.Ordinal);
        Assert.True(click >= 0 && dispatch > click);
        Assert.Contains("!scope.IsCurrent() || !Supported(proposed)", review[click..dispatch]);
        Assert.Contains("instruction is null || !scope.IsCurrent()", review[click..dispatch]);

        static string Read(string path)
        {
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
            Assert.NotNull(root);
            return File.ReadAllText(Path.Combine(root.FullName, path));
        }
    }

    private static float GroundZ(string stlBase64)
    {
        byte[] stl = Convert.FromBase64String(stlBase64);
        float ground = float.PositiveInfinity;
        for (int face = 84; face < stl.Length; face += 50)
            for (int vertex = 0; vertex < 3; vertex++)
                ground = Math.Min(ground, BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(face + 20 + vertex * 12)));
        return ground;
    }

    private static string Digest(PrintableModelResponse result) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(result.StlBase64)));

    private static PrintableRecipe Reference(string prompt)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(prompt, out var recipe, out _));
        return Assert.IsType<PrintableRecipe>(recipe);
    }
}
