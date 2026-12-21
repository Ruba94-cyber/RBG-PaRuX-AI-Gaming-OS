using System.Numerics;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStandRefitTests
{
    private static PrintableDesignService NoModel() =>
        new((_, _) => throw new InvalidOperationException("The selected reference cannot fall back to a model."));

    private const string Refit = "Fit this stand to a phone 12 mm thick";
    private const string Restore = "Adatta questo supporto a un telefono spesso 8,0 mm";

    [Fact]
    public async Task Thickness_refit_moves_only_the_front_lip_and_inverse_reproduces_raised_source_bytes()
    {
        var service = NoModel();
        var original = await service.DesignAsync("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", default);
        Assert.Equal("reference_template", original.GenerationKind);
        var raised = await service.ReviseBoundAsync("Make it taller", original.RecipeJson!, Digest(original), default);
        Assert.True(string.IsNullOrEmpty(raised.ErrorCode), raised.Error);
        var after = await service.ReviseBoundAsync(Refit, raised.RecipeJson!, Digest(raised), default);
        Assert.True(string.IsNullOrEmpty(after.ErrorCode), after.Error);
        var beforeRecipe = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(raised.RecipeJson!));
        var afterRecipe = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(after.RecipeJson!));
        Assert.Equal(beforeRecipe.Parts[0], afterRecipe.Parts[0]);
        Assert.Equal(beforeRecipe.Parts[1], afterRecipe.Parts[1]);
        Assert.Equal(beforeRecipe.Parts[2] with { Y = beforeRecipe.Parts[2].Y - 4 }, afterRecipe.Parts[2]);
        Assert.Equal(beforeRecipe.HeightScale, afterRecipe.HeightScale);
        Assert.Equal(raised.WidthMm, after.WidthMm);
        Assert.Equal(raised.DepthMm, after.DepthMm);
        Assert.Equal(raised.HeightMm, after.HeightMm);
        Assert.Equal("deterministic_revision", after.GenerationKind);
        Assert.NotEqual(Digest(raised), Digest(after));

        var reversed = await service.ReviseBoundAsync(Restore, after.RecipeJson!, Digest(after), default);
        Assert.True(string.IsNullOrEmpty(reversed.ErrorCode), reversed.Error);
        Assert.Equal(raised.StlBase64, reversed.StlBase64);
    }

    [Fact]
    public async Task Disjoint_lip_locations_can_still_prove_a_changed_opening()
    {
        var service = NoModel();
        var original = await service.DesignAsync("Create a tilted phone stand for a phone 72 mm wide and 5 mm thick", default);
        Assert.Equal("reference_template", original.GenerationKind);
        var revised = await service.ReviseBoundAsync("Fit this stand to a phone 18 mm thick",
            original.RecipeJson!, Digest(original), default);
        Assert.True(string.IsNullOrEmpty(revised.ErrorCode), revised.Error);
        var beforeParts = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(original.RecipeJson!)).Parts;
        var afterParts = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(revised.RecipeJson!)).Parts;
        Assert.Equal(beforeParts[2].Y - 13, afterParts[2].Y, 8);
        Assert.Equal(original.WidthMm, revised.WidthMm);
        Assert.Equal(original.DepthMm, revised.DepthMm);
        Assert.Equal(original.HeightMm, revised.HeightMm);
    }

    [Fact]
    public async Task Missing_changed_and_noncanonical_sources_cannot_refit_or_start_a_fresh_design()
    {
        var service = NoModel();
        Assert.Equal("revision_target_required", (await service.DesignAsync(Refit, default)).ErrorCode);
        var original = await service.DesignAsync("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", default);
        var source = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(original.RecipeJson!));
        PrintablePart cutter = Assert.IsType<PrintablePart>(PrintableStlBuilder.PlanThroughHole(source.Parts, new Vector2(0, -29), 5));
        var extra = source with { Parts = [..source.Parts, cutter] };
        var unavailable = source with { Parts = [source.Parts[0], source.Parts[1], source.Parts[2] with { Width = 51 }] };

        foreach (var (instruction, recipe, receipt, error) in new[]
        {
            (Refit, source, (string?)null, "revision_receipt_required"),
            (Refit, source, new string('a', 64), "revision_receipt_changed"),
            (Restore, source, Digest(original), "stand_refit_unchanged"),
            (Refit, extra, Digest(original), "stand_refit_unavailable"),
            (Refit, unavailable, Digest(original), "stand_refit_unavailable"),
            ("Fit this stand to a phone 12 mm thick and taller", source, Digest(original), "stand_refit_invalid_thickness"),
            ("Adatta questo supporto a un telefono spesso 25 mm", source, Digest(original), "stand_refit_invalid_thickness")
        })
        {
            var refused = await service.ReviseBoundAsync(instruction, recipe.Serialize(), receipt, default);
            Assert.Equal(error, refused.ErrorCode);
            Assert.Empty(refused.StlBase64);
            Assert.Null(refused.RecipeJson);
        }
    }

    [Theory]
    [InlineData(Refit, true)]
    [InlineData(Restore, true)]
    [InlineData("Fit this stand to 11 mm", false)]
    [InlineData("Fit this stand to a phone 12 mm thick and taller", false)]
    [InlineData("Fit this stand to a phone 12 mm thick?", false)]
    [InlineData("Fit this stand to a phone 12.01 mm thick", false)]
    public void Ordinary_chat_selects_only_the_immediate_unambiguous_reference(string prompt, bool exact)
    {
        Assert.Equal(exact, PrintableHoleRevision.IsSupportedRevision(prompt));
        var owner = new Conversation { Id = "ordinary-synthetic" };
        var target = new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), PrintableRecipeOwnerId = owner.Id,
            PrintableRecipeJson = "synthetic-structure-only", PrintableStlSha256 = new string('a', 64),
            Attachments = [new ChatAttachment { LocalPath = "synthetic.stl", MediaType = "model/stl" }]
        };
        owner.Messages.Add(target);
        Assert.Same(exact ? target : null, ChatPrintableRevisionPolicy.InspectFollowUp(owner, prompt).Target);
        owner.IsIncognito = true;
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(owner, prompt).Target);
        owner.IsIncognito = false;
        owner.Messages.Add(new ChatMessage { Role = "assistant", Content = "Later reply" });
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(owner, prompt).Target);
    }

    [Fact]
    public async Task Refit_file_verification_rejects_a_retired_visit_or_replaced_attachment()
    {
        var owner = new Conversation();
        var target = new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), PrintableRecipeOwnerId = owner.Id,
            PrintableRecipeJson = "synthetic-structure-only", PrintableStlSha256 = new string('a', 64),
            Attachments = [new ChatAttachment { LocalPath = "synthetic.stl", MediaType = "model/stl" }]
        };
        var request = new ChatMessage { Role = "user", Content = Refit,
            PrintableRecipeOwnerId = owner.Id, PrintableRevisionTargetId = target.MessageId };
        var reply = new ChatMessage { Role = "assistant" };
        owner.Messages.AddRange([target, request, reply]);
        long visit = 7;
        var source = Assert.IsType<ChatPrintableRevisionPolicy.RevisionSource>(
            ChatPrintableRevisionPolicy.CaptureRevisionSource(owner, visit, request, reply));
        Assert.True(await source.VerifyAsync(() => source.Matches(owner, visit), (path, hash, _) =>
        {
            Assert.Equal(target.Attachments[0].LocalPath, path);
            Assert.Equal(target.PrintableStlSha256, hash);
            return Task.FromResult(true);
        }, default));
        Assert.False(await source.VerifyAsync(() => source.Matches(owner, visit), (_, _, _) =>
        {
            visit++;
            return Task.FromResult(true);
        }, default));

        source = Assert.IsType<ChatPrintableRevisionPolicy.RevisionSource>(
            ChatPrintableRevisionPolicy.CaptureRevisionSource(owner, visit, request, reply));
        Assert.False(await source.VerifyAsync(() => source.Matches(owner, visit), (_, _, _) =>
        {
            target.Attachments[0] = new ChatAttachment { LocalPath = "synthetic.stl", MediaType = "model/stl" };
            return Task.FromResult(true);
        }, default));
    }

    private static string Digest(PrintableModelResponse result) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(result.StlBase64)));
}
