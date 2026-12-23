using System.Buffers.Binary;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRevisionTests
{
    private static PrintablePart Base() => new("add", "box", 0, 0, 0, 28, 20, 4);
    private static PrintablePart Upright() => new("add", "box", 0, 4, 1, 23, 4, 21, Rx: -15);

    [Fact]
    public async Task Original_recipe_and_height_revision_preserve_every_xy_coordinate()
    {
        int modelCalls = 0;
        var designer = new PrintableDesignService((_, _) =>
        {
            modelCalls++;
            string modelResponse = JsonSerializer.Serialize(new
            {
                title = "Synthetic stand", use = "Fixture",
                parts = new[] { Base(), Upright() }.Select(p => new
                {
                    op = p.Op, shape = p.Shape, x = p.X, y = p.Y, z = p.Z, width = p.Width,
                    depth = p.Depth, height = p.Height, rx = p.Rx, ry = p.Ry, rz = p.Rz
                })
            });
            return Task.FromResult<GoalResearchStageOutput?>(new(modelResponse, "synthetic-fixture.gguf", "design", false));
        });
        var original = await designer.DesignAsync("Create a printable STL stand.", default);
        Assert.Equal(string.Empty, original.ErrorCode);
        Assert.NotNull(original.RecipeJson);
        var before = PrintableRecipe.Read(original.RecipeJson);
        Assert.NotNull(before);
        Assert.Equal(PrintableRecipe.CurrentVersion, before.Version);
        Assert.Equal(1d, before.HeightScale);
        Assert.Equal(2, before.Parts.Length);

        var higher = await designer.ReviseHeightAsync("Fallo più alto!", original.RecipeJson, default);
        Assert.Equal(string.Empty, higher.ErrorCode);
        Assert.Equal(1, modelCalls);
        Assert.Equal(original.WidthMm, higher.WidthMm);
        Assert.Equal(original.DepthMm, higher.DepthMm);
        Assert.InRange(higher.HeightMm, original.HeightMm * 1.10 - 0.15, original.HeightMm * 1.10 + 0.15);
        var after = PrintableRecipe.Read(higher.RecipeJson!);
        Assert.NotNull(after);
        Assert.Equal(1.10, after.HeightScale);
        Assert.Equal(before.Parts, after.Parts);
        Assert.Equal(1d, PrintableRecipe.Read(original.RecipeJson)!.HeightScale);

        byte[] source = Convert.FromBase64String(original.StlBase64), revised = Convert.FromBase64String(higher.StlBase64);
        Assert.Equal(source.Length, revised.Length);
        int faces = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(80, 4));
        for (int face = 0; face < faces; face++)
            for (int vertex = 0; vertex < 3; vertex++)
            {
                int offset = 84 + 50 * face + 12 * (vertex + 1);
                Assert.True(source.AsSpan(offset, 8).SequenceEqual(revised.AsSpan(offset, 8)));
                float oldZ = BinaryPrimitives.ReadSingleLittleEndian(source.AsSpan(offset + 8, 4));
                float newZ = BinaryPrimitives.ReadSingleLittleEndian(revised.AsSpan(offset + 8, 4));
                Assert.Equal(oldZ * 1.10f, newZ);
            }
    }

    [Fact]
    public async Task Exact_height_revisions_follow_the_same_recipe_without_altering_xy_or_the_flat_base()
    {
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("No generation is needed."));
        string recipe = new PrintableRecipe(PrintableRecipe.CurrentVersion, "Fixture", "", [Base(), Upright()], 1).Serialize();
        PrintableModelResponse taller = await designer.ReviseAsync("Set height to 42 mm", recipe, default);
        Assert.Equal("", taller.ErrorCode);
        Assert.InRange(taller.HeightMm, 41.98, 42.02);

        PrintableModelResponse refined = await designer.ReviseAsync("Imposta l’altezza a 38,5 mm", taller.RecipeJson!, default);
        Assert.Equal("", refined.ErrorCode);
        Assert.InRange(refined.HeightMm, 38.48, 38.52);
        Assert.Equal(taller.WidthMm, refined.WidthMm);
        Assert.Equal(taller.DepthMm, refined.DepthMm);
        Assert.Equal(PrintableRecipe.Read(recipe)!.Parts, PrintableRecipe.Read(refined.RecipeJson!)!.Parts);
        Assert.Equal(1d, PrintableRecipe.Read(recipe)!.HeightScale);

        byte[] source = Convert.FromBase64String(taller.StlBase64), revised = Convert.FromBase64String(refined.StlBase64);
        Assert.Equal(source.Length, revised.Length);
        float baseZ = float.MaxValue, topZ = float.MinValue;
        int faces = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(80, 4));
        for (int face = 0; face < faces; face++)
            for (int vertex = 0; vertex < 3; vertex++)
            {
                int offset = 84 + 50 * face + 12 * (vertex + 1);
                Assert.True(source.AsSpan(offset, 8).SequenceEqual(revised.AsSpan(offset, 8)));
                float z = BinaryPrimitives.ReadSingleLittleEndian(revised.AsSpan(offset + 8, 4));
                baseZ = Math.Min(baseZ, z);
                topZ = Math.Max(topZ, z);
            }
        Assert.Equal(0f, baseZ);
        Assert.InRange(topZ - baseZ, 38.48f, 38.52f);
    }

    [Theory]
    [InlineData("Create a cable clip for a 5 mm cable", "Make it 5 mm taller", 5)]
    [InlineData("Crea un supporto inclinato per un telefono largo 72,5 mm e spesso 8,5 mm", "Alzalo di 5,25 mm!", 5.25)]
    public async Task Numeric_height_increase_uses_the_current_binary_extent_and_preserves_every_xy(
        string design, string edit, double increase)
    {
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("The model must not be invoked."));
        PrintableModelResponse original = await designer.DesignAsync(design, default);
        Assert.Empty(original.ErrorCode);
        var saved = PrintableRecipe.Read(original.RecipeJson!)! with { HeightScale = 1.10 };
        var current = PrintableStlBuilder.Build(saved.Parts, default, saved.HeightScale).Mesh!;
        PrintableModelResponse revised = await designer.ReviseAsync(edit, saved.Serialize(), default);
        Assert.Empty(revised.ErrorCode);
        Assert.Equal("deterministic_revision", revised.GenerationKind);
        Assert.Equal(saved.Parts, PrintableRecipe.Read(revised.RecipeJson!)!.Parts);

        byte[] source = current.Stl, result = Convert.FromBase64String(revised.StlBase64);
        Assert.Equal(source.Length, result.Length);
        int faces = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(80, 4));
        Assert.Equal(faces, BinaryPrimitives.ReadInt32LittleEndian(result.AsSpan(80, 4)));
        float previousTop = float.MinValue, top = float.MinValue, bottom = float.MaxValue;
        for (int face = 0; face < faces; face++)
            for (int vertex = 0; vertex < 3; vertex++)
            {
                int offset = 84 + 50 * face + 12 * (vertex + 1);
                Assert.True(source.AsSpan(offset, 8).SequenceEqual(result.AsSpan(offset, 8)));
                previousTop = Math.Max(previousTop, BinaryPrimitives.ReadSingleLittleEndian(source.AsSpan(offset + 8, 4)));
                float z = BinaryPrimitives.ReadSingleLittleEndian(result.AsSpan(offset + 8, 4));
                top = Math.Max(top, z);
                bottom = Math.Min(bottom, z);
            }
        Assert.Equal(0f, bottom);
        Assert.InRange((double)top - bottom - previousTop, increase - 0.001, increase + 0.001);
    }

    [Theory]
    [InlineData("Make it 5 mm taller")]
    [InlineData("Alzalo di 5,25 mm!")]
    [InlineData("Make it 123456 mm taller")]
    [InlineData("Make it -5 mm taller")]
    public async Task Stateless_design_never_sends_an_exact_relative_edit_to_the_model(string edit)
    {
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("The model must not be invoked."));
        PrintableModelResponse result = await designer.DesignAsync(edit, default);
        Assert.Equal("revision_target_required", result.ErrorCode);
        Assert.Empty(result.StlBase64);
        Assert.Null(result.RecipeJson);
    }

    [Theory]
    [InlineData("Make it 0 mm taller")]
    [InlineData("Make it -5 mm taller")]
    [InlineData("Make it 201 mm taller")]
    [InlineData("Make it 5.001 mm taller")]
    [InlineData("Make it 5 mm taller and add a hole")]
    [InlineData("Alzalo di 5 cm")]
    public void Numeric_height_grammar_refuses_ambiguous_units_signs_or_bounds(string edit) =>
        Assert.False(PrintableHeightRevision.IsSupported(edit));

    [Fact]
    public async Task Numeric_height_increase_refuses_unsupported_geometry_or_oversized_result()
    {
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("The model must not be invoked."));
        string unrelated = new PrintableRecipe(PrintableRecipe.CurrentVersion, "Cable clip", "", [Base()], 1).Serialize();
        PrintableModelResponse unknown = await designer.ReviseAsync("Make it 5 mm taller", unrelated, default);
        Assert.Equal("unsupported_revision", unknown.ErrorCode);
        Assert.Empty(unknown.StlBase64);

        Assert.True(PrintableReferenceTemplates.TryInterpret("Create a cable clip for a 5 mm cable", out var known, out _));
        PrintableModelResponse oversized = await designer.ReviseAsync("Make it 200 mm taller", known!.Serialize(), default);
        Assert.Equal("not_printable", oversized.ErrorCode);
        Assert.Empty(oversized.StlBase64);
    }

    [Theory]
    [InlineData("Set height to 4 mm", "height_unchanged")]
    [InlineData("Set the height to 2 mm", "not_printable")]
    [InlineData("Set height to 99 mm", "not_printable")]
    [InlineData("Set height to 5 mm and add a hole", "unsupported_revision")]
    public async Task An_unsafe_or_combined_exact_height_command_does_not_create_a_copy(string instruction, string code)
    {
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("No generation is needed."));
        string recipe = new PrintableRecipe(PrintableRecipe.CurrentVersion, "Fixture", "", [Base()], 1).Serialize();
        PrintableModelResponse response = await designer.ReviseAsync(instruction, recipe, default);
        Assert.Equal(code, response.ErrorCode);
        Assert.Equal("", response.StlBase64);
        Assert.Null(response.RecipeJson);
    }

    [Fact]
    public async Task Invalid_missing_or_ambiguous_revision_never_invokes_the_designer()
    {
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("The model must not be invoked."));
        string valid = new PrintableRecipe(PrintableRecipe.CurrentVersion, "Fixture", "", [Base()], 1).Serialize();
        foreach (string invalid in new[]
        {
            "", "{}", new string('x', PrintableHeightRevision.MaximumRecipeCharacters + 1),
            valid.Replace("\"Version\":1", "\"Version\":9"),
            valid.Replace("\"Version\":1", "\"Version\":1,\"Version\":1"),
            valid.Replace("\"HeightScale\":1", "\"HeightScale\":1,\"Execute\":\"arbitrary\"")
        })
        {
            var refusal = await designer.ReviseHeightAsync("Make it taller", invalid, default);
            Assert.Equal("invalid_recipe", refusal.ErrorCode);
            Assert.Null(refusal.RecipeJson);
            Assert.Equal(string.Empty, refusal.StlBase64);
        }

        Assert.Equal("unsupported_revision",
            (await designer.ReviseHeightAsync("Make it taller and add a hole", valid, default)).ErrorCode);
        string unsafePart = new PrintableRecipe(1, "Fixture", "", [Base() with { Width = 900 }], 1).Serialize();
        Assert.Equal("not_printable", (await designer.ReviseHeightAsync("Make it taller", unsafePart, default)).ErrorCode);
        string excessiveScale = new PrintableRecipe(1, "Fixture", "", [Base()], 4).Serialize();
        Assert.Equal("not_printable", (await designer.ReviseHeightAsync("Make it taller", excessiveScale, default)).ErrorCode);
    }

    [Theory]
    [InlineData("Make it taller", true)]
    [InlineData("Fallo più alto.", true)]
    [InlineData("Rendilo più alto!", true)]
    [InlineData("Make it taller or shrink it", false)]
    [InlineData("Fallo più alto e aggiungi un foro", false)]
    public void The_intent_matches_only_an_unambiguous_height_command(string text, bool expected) =>
        Assert.Equal(expected, PrintableHeightRevision.IsHeightIncrease(text));

    [Fact]
    public void An_unpinned_legacy_stl_remains_the_target_of_a_recognized_follow_up()
    {
        var chat = new Conversation();
        var original = Result(chat, "legacy-recipe");
        Assert.Null(original.PrintableStlSha256);
        Assert.True(ChatPrintableRevisionPolicy.IsSelectable(chat, original));

        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Make it taller");
        Assert.Same(original, plan.Target);
        Assert.False(plan.NeedsPosition);
    }

    [Fact]
    public void The_explicit_prior_target_is_never_replaced_by_the_latest_or_foreign_design()
    {
        var chat = new Conversation();
        var original = Result(chat, "original-recipe");
        var newer = Result(chat, "newer-recipe");
        var request = new ChatMessage
        {
            Content = "Make it taller", PrintableRecipeOwnerId = chat.Id, PrintableRevisionTargetId = original.MessageId
        };
        chat.Messages.Add(request);
        Assert.Equal("original-recipe", ChatPrintableRevisionPolicy.Resolve(chat, request));
        request.Content = "Set height to 42 mm";
        Assert.Equal("original-recipe", ChatPrintableRevisionPolicy.Resolve(chat, request));
        request.Content = "Add a centered 5 mm through hole";
        Assert.Equal("original-recipe", ChatPrintableRevisionPolicy.Resolve(chat, request));
        request.Content = "Add a 5 mm hole";
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(chat, request));
        request.Content = "Make it taller";

        var foreign = new Conversation { Messages = [original, request] };
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(foreign, request));
        original.IsError = true;
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(chat, request));
        original.IsError = false;
        newer.MessageId = original.MessageId;
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(chat, request));
        newer.MessageId = Guid.NewGuid().ToString("N");
        chat.Messages.Remove(original);
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(chat, request));
        chat.Messages.Add(original); // Not earlier than the request.
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(chat, request));
        request.PrintableRevisionTargetId = null;
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(chat, request));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Explicit_revision_refuses_an_ambiguous_or_interrupted_stl(bool extraStl)
    {
        var chat = new Conversation();
        var original = Result(chat, "original-recipe");
        var request = new ChatMessage
        {
            Content = "Set height to 42 mm", PrintableRecipeOwnerId = chat.Id, PrintableRevisionTargetId = original.MessageId
        };
        chat.Messages.Add(request);
        Assert.Same(original, ChatPrintableRevisionPolicy.ResolveTarget(chat, request));

        if (extraStl) original.Attachments.Add(new ChatAttachment { MediaType = "model/stl" });
        else original.TextInterruption = "restart";
        Assert.Null(ChatPrintableRevisionPolicy.ResolveTarget(chat, request));
    }

    [Fact]
    public void Saved_chat_round_trips_recipe_and_pointer_without_falling_back_on_a_copied_chat()
    {
        var chat = new Conversation();
        var original = Result(chat, "original-recipe");
        chat.Messages.Add(new ChatMessage
        {
            Content = "Make it taller", PrintableRecipeOwnerId = chat.Id, PrintableRevisionTargetId = original.MessageId
        });
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat));
        Assert.NotNull(reopened);
        Assert.Equal("original-recipe", ChatPrintableRevisionPolicy.Resolve(reopened, reopened.Messages[1]));
        reopened.Id = Guid.NewGuid().ToString("N");
        Assert.Null(ChatPrintableRevisionPolicy.Resolve(reopened, reopened.Messages[1]));
    }

    [Fact]
    public void The_complete_hole_reply_reuses_only_an_immediate_same_chat_clarification()
    {
        const string answer = "Add a 5 mm through hole at X=-6 Y=3 mm";
        var chat = new Conversation();
        var original = Result(chat, "original-recipe");
        chat.Messages.Add(new ChatMessage
        {
            Role = "user", Content = "Add a 5 mm hole", PrintableRecipeOwnerId = chat.Id,
            PrintableRevisionTargetId = original.MessageId
        });
        chat.Messages.Add(new ChatMessage
        {
            Role = "assistant", Content = "Where should the hole go?", PrintableRecipeOwnerId = chat.Id,
            PrintableRevisionTargetId = original.MessageId
        });

        Assert.Same(original, ChatPrintableRevisionPolicy.InspectFollowUp(chat, answer).Target);
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Make it taller").Target);
        var fork = new Conversation { Messages = [.. chat.Messages] };
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(fork, answer).Target);
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "A later reply." });
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, answer).Target);
    }

    [Theory]
    [InlineData("Aggiungi un foro da 5,5 mm", "Al centro!", 5.5, 0, 0)]
    [InlineData("Add a 5 mm hole", "in the centre", 5, 0, 0)]
    [InlineData("Aggiungi un foro da 5,5 mm", "a X=2,5 Y=-3,1 mm", 5.5, 2.5, -3.1)]
    [InlineData("Add a 5 mm hole", "X=-6 Y=3 mm", 5, -6, 3)]
    public void Short_position_reply_carries_the_exact_prior_diameter_and_owned_target(
        string incomplete, string answer, double diameter, double x, double y)
    {
        var chat = Clarification(incomplete, out ChatMessage target);
        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(chat, answer);
        Assert.Same(target, plan.Target);
        Assert.False(plan.NeedsPosition);
        Assert.True(PrintableHoleRevision.TryParse(plan.ResolvedInstruction, out var resolved));
        Assert.Equal(new PrintableHolePlacement(diameter, x, y), resolved);
        Assert.Equal(3, chat.Messages.Count);

        // A saved chat remains usable, a fork or a new turn does not inherit the short answer.
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Same(reopened.Messages[0], ChatPrintableRevisionPolicy.InspectFollowUp(reopened, answer).Target);
        var fork = new Conversation { Messages = [.. chat.Messages] };
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(fork, answer).Target);
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Other reply" });
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, answer).Target);
    }

    [Theory]
    [InlineData("Add a 5 mm hole", "x=-6 mm")]
    [InlineData("Add a 5 mm hole", "x=-6 y=3 cm")]
    [InlineData("Add a 5 mm hole", "x=-91 y=3 mm")]
    [InlineData("Add a 5 mm hole", "in the center and make it taller")]
    [InlineData("Add a 25 mm hole", "in the center")]
    public void Short_position_reply_refuses_ambiguous_or_out_of_range_edits(string incomplete, string answer)
    {
        var chat = Clarification(incomplete, out _);
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, answer).Target);
    }

    [Fact]
    public void Short_position_reply_requires_bound_uninterrupted_clarification()
    {
        var chat = Clarification("Add a 5 mm hole", out ChatMessage target);
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(
            new Conversation { Messages = [target] }, "in the center").Target);

        chat.Messages[1].TextInterruption = "restart";
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "in the center").Target);
        chat.Messages[1].TextInterruption = null;
        chat.Messages[2].PrintableRevisionTargetId = Guid.NewGuid().ToString("N");
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "in the center").Target);
    }

    [Fact]
    public async Task Resolved_position_runs_the_existing_through_hole_pipeline_without_a_model()
    {
        var chat = Clarification("Aggiungi un foro da 5 mm", out ChatMessage target);
        var recipe = new PrintableRecipe(1, "Plate", "", [new("add", "box", 3, -4, 0, 27, 21, 5)], 1);
        target.PrintableRecipeJson = recipe.Serialize();
        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Al centro");
        Assert.Same(target, plan.Target);
        var service = new PrintableDesignService((_, _) => throw new InvalidOperationException("No model needed."));
        var response = await service.ReviseAsync(plan.ResolvedInstruction!, target.PrintableRecipeJson, default);
        Assert.Empty(response.ErrorCode);
        Assert.NotEmpty(response.StlBase64);
        Assert.True(PrintableRecipe.Read(response.RecipeJson!) is { Parts.Length: 2 });
        Assert.Equal(recipe.Serialize(), target.PrintableRecipeJson);
    }

    [Theory]
    [InlineData("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", "X=0 Y=-25 mm", true)]
    [InlineData("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", "in the center", false)]
    [InlineData("Create a cable clip for a 5 mm cable", "X=1.2 Y=0 mm", false)]
    public async Task Short_same_chat_five_mm_bore_checks_the_actual_reference_geometry(
        string design, string answer, bool shouldSucceed)
    {
        var service = new PrintableDesignService((_, _) => throw new InvalidOperationException("No model needed."));
        PrintableModelResponse original = await service.DesignAsync(design, default);
        Assert.Empty(original.ErrorCode);
        var recipe = PrintableRecipe.Read(original.RecipeJson!);
        Assert.NotNull(recipe);
        var chat = Clarification("Add a 5 mm hole", out ChatMessage target);
        target.PrintableRecipeJson = original.RecipeJson;
        byte[] source = Convert.FromBase64String(original.StlBase64);
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source));
        target.PrintableStlSha256 = digest;
        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(chat, answer);
        Assert.Same(target, plan.Target);
        Assert.True(PrintableHoleRevision.TryParse(plan.ResolvedInstruction, out var placement));
        Assert.Equal(5d, placement.DiameterMm);
        PrintableModelResponse result = await service.ReviseAsync(plan.ResolvedInstruction!, target.PrintableRecipeJson!, default);

        Assert.Equal(recipe.Serialize(), target.PrintableRecipeJson);
        Assert.Equal(digest, target.PrintableStlSha256);
        Assert.Equal(digest, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(original.StlBase64))));
        if (!shouldSucceed)
        {
            Assert.Equal("hole_position_required", result.ErrorCode);
            Assert.Null(result.RecipeJson);
            Assert.Empty(result.StlBase64);
            return;
        }

        Assert.Empty(result.ErrorCode);
        var editedRecipe = PrintableRecipe.Read(result.RecipeJson!);
        Assert.NotNull(editedRecipe);
        Assert.Equal(recipe.Parts, editedRecipe.Parts[..^1]);
        var before = PrintableStlBuilder.Build(recipe.Parts, default, recipe.HeightScale).Mesh;
        var after = PrintableStlBuilder.Build(editedRecipe.Parts, default, editedRecipe.HeightScale).Mesh;
        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.Equal((original.WidthMm, original.DepthMm, original.HeightMm), (result.WidthMm, result.DepthMm, result.HeightMm));
        Assert.Equal(after.Stl, Convert.FromBase64String(result.StlBase64));
        var center = before.WorldCenter + new System.Numerics.Vector2((float)placement.XOffsetMm, (float)placement.YOffsetMm);
        Assert.True(PrintableBoreEvidence.Confirms(before, after, center, 5, 5, default));
    }

    [Fact]
    public void Printable_viewport_and_confirmation_require_the_same_sticky_card_scope()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string views = Path.Combine(root!.FullName, "src", "PaRuX.App", "Views");
        string viewport = File.ReadAllText(Path.Combine(views, "ChatView.PrintableViewport.cs"));
        // 2c9623e3a: the same scope also retires when the cached Chat is unloaded or hidden.
        Assert.Contains("!Token.IsCancellationRequested && _view.IsLoaded", viewport, StringComparison.Ordinal);
        Assert.Contains("&& _view.Visibility == Visibility.Visible && ReferenceEquals(_view.XamlRoot, Root)", viewport, StringComparison.Ordinal);
        Assert.Contains("session.ConversationChanged += Revoke;", viewport, StringComparison.Ordinal);
        Assert.Contains("view.Unloaded += OnUnloaded;", viewport, StringComparison.Ordinal);
        Assert.Contains("Session.ConversationChanged -= Revoke;", viewport, StringComparison.Ordinal);
        Assert.Contains("_view.Unloaded -= OnUnloaded;", viewport, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(_source, Message.Attachments.SingleOrDefault", viewport, StringComparison.Ordinal);
        Assert.Contains("ShowPrintableRevisionAsync(scope, hole: true, initialInstruction: instruction)", viewport, StringComparison.Ordinal);

        string confirm = File.ReadAllText(Path.Combine(views, "ChatView.PrintableRevision.cs"));
        Assert.Contains("using var scope = TryCapturePrintableRevision(message);", confirm, StringComparison.Ordinal);
        Assert.Contains("await scope.ShowAsync(dialog) != ContentDialogResult.Primary", confirm, StringComparison.Ordinal);
        // 48abe905c: an invalid instruction keeps the dialog open; the stale scope is still refused.
        Assert.Contains("|| instruction is null || !scope.IsCurrent()) return;", confirm, StringComparison.Ordinal);
        Assert.Contains("scope.Session.RevisePrintableAsync(scope.Owner, scope.Message, instruction, scope.IsCurrent)",
            confirm, StringComparison.Ordinal);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ChatSession.PrintableRevision.cs"));
        int observer = session.IndexOf("MessageAdded?.Invoke(request);", session.IndexOf("internal Task<bool> RevisePrintableAsync(", StringComparison.Ordinal),
            StringComparison.Ordinal);
        int finalAdmission = session.IndexOf("if (!CanStart()", observer, StringComparison.Ordinal);
        int dispatch = session.IndexOf("return RunPrintableRevisionAsync();", finalAdmission, StringComparison.Ordinal);
        Assert.True(observer < finalAdmission && finalAdmission < dispatch);
        Assert.Contains("ReferenceEquals(owner, Conversation)", session, StringComparison.Ordinal);
        Assert.Contains("stillOwned?.Invoke() ?? true", session, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(owner.Messages.LastOrDefault(item => item.Role == \"user\"), request)", session,
            StringComparison.Ordinal);
    }

    private static Conversation Clarification(string request, out ChatMessage target)
    {
        var chat = new Conversation();
        target = Result(chat, "original-recipe");
        chat.Messages.Add(new ChatMessage
        {
            Role = "user", Content = request, PrintableRecipeOwnerId = chat.Id,
            PrintableRevisionTargetId = target.MessageId
        });
        chat.Messages.Add(new ChatMessage
        {
            Role = "assistant", Content = "Where should the hole go?", PrintableRecipeOwnerId = chat.Id,
            PrintableRevisionTargetId = target.MessageId
        });
        return chat;
    }

    [Theory]
    [InlineData("Fallo più alto!", false)]
    [InlineData("Alzalo di 5 mm", false)]
    [InlineData("Make it 5 mm taller", false)]
    [InlineData("Make it taller", false)]
    [InlineData("Add a centered 5 mm through hole", false)]
    [InlineData("Aggiungi un foro passante centrato da 5,5 mm", false)]
    [InlineData("Aggiungi un foro passante da 5 mm a X=-6 Y=3 mm", false)]
    [InlineData("foro da 5 mm", true)]
    [InlineData("Add a 5 mm hole", true)]
    public void Natural_follow_up_selects_the_exact_immediate_result(string text, bool needsPosition)
    {
        var chat = new Conversation();
        Result(chat, "older-recipe");
        ChatMessage latest = Result(chat, "current-recipe");
        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(chat, text);
        Assert.Same(latest, plan.Target);
        Assert.Equal(needsPosition, plan.NeedsPosition);
        Assert.Equal(2, chat.Messages.Count); // The planner never edits a chat or dispatches anything.
    }

    [Theory]
    [InlineData("Make it taller in the image")]
    [InlineData("Where should a 5 mm hole go?")]
    [InlineData("Make it taller and add a hole")]
    [InlineData("Add a centered 99 mm through hole")]
    [InlineData("Add a 25 mm hole")]
    [InlineData("Do not add a 5 mm hole")]
    public void Natural_follow_up_leaves_unrelated_or_unsupported_text_alone(string text)
    {
        var chat = new Conversation();
        Result(chat, "recipe");
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, text).Target);
    }

    [Fact]
    public void Natural_follow_up_refuses_stale_cross_chat_or_ambiguous_geometry()
    {
        var chat = new Conversation();
        var original = Result(chat, "recipe");
        var latest = Result(chat, "new-recipe");
        latest.MessageId = original.MessageId;
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Make it taller").Target);
        latest.MessageId = Guid.NewGuid().ToString("N");
        latest.IsError = true;
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Make it taller").Target);
        latest.IsError = false;
        latest.IsStreaming = true;
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Make it taller").Target);
        latest.IsStreaming = false;
        latest.Attachments.Add(new ChatAttachment { MediaType = "model/stl" });
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Make it taller").Target);
        var fork = new Conversation { Messages = [original] };
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(fork, "Make it taller").Target);
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Other successful reply" });
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "Make it taller").Target);
        chat.Messages.Add(new ChatMessage { Role = "user" });
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "foro da 5 mm").Target);
    }

    private static ChatMessage Result(Conversation owner, string recipe)
    {
        var result = new ChatMessage
        {
            Role = "assistant", PrintableRecipeJson = recipe, PrintableRecipeOwnerId = owner.Id,
            MessageId = Guid.NewGuid().ToString("N"), Attachments = [new ChatAttachment { MediaType = "model/stl" }]
        };
        owner.Messages.Add(result);
        return result;
    }
}
