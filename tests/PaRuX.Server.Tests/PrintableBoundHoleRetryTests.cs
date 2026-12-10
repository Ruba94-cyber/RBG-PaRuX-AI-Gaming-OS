using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableBoundHoleRetryTests
{
    [Theory]
    [InlineData("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", "X=0 Y=-25 mm", 0.0, -25.0, true)]
    [InlineData("Create a cable clip for a 5 mm cable", "X=1.2 Y=0 mm", 1.2, 0.0, false)]
    public async Task Same_chat_corrected_coordinates_retry_only_the_original_five_mm_bore(
        string design, string answer, double x, double y, bool possible)
    {
        Assert.True(PrintableReferenceTemplates.TryInterpret(design, out PrintableRecipe? recipe, out _));
        Assert.NotNull(recipe);
        var original = Assert.IsType<PrintableMesh>(PrintableStlBuilder.Build(recipe.Parts).Mesh);
        byte[] source = original.Stl.ToArray();
        var (chat, target, request, reply) = Fixture();
        target.PrintableRecipeJson = recipe.Serialize();
        target.PrintableStlSha256 = Convert.ToHexString(SHA256.HashData(source));
        var captured = ChatPrintableRevisionPolicy.CaptureHoleRetryInputs(chat, request);
        var designer = new PrintableDesignService((_, _) => throw new InvalidOperationException("The model is not used."));

        var refused = await designer.ReviseAsync(request.Content, target.PrintableRecipeJson, default);
        Assert.Equal("hole_position_required", refused.ErrorCode);
        Assert.True(ChatPrintableRevisionPolicy.RememberHolePositionRefusal(chat, request, reply, refused, captured));
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(reopened, answer);
        Assert.Same(reopened.Messages[0], plan.Target);
        Assert.False(plan.NeedsPosition);
        Assert.True(PrintableHoleRevision.TryParse(plan.ResolvedInstruction, out var hole));
        Assert.Equal(new PrintableHolePlacement(5, x, y), hole);

        var revised = await designer.ReviseAsync(plan.ResolvedInstruction!, plan.Target!.PrintableRecipeJson!, default);
        if (possible)
        {
            Assert.Empty(revised.ErrorCode);
            Assert.Equal("deterministic_revision", revised.GenerationKind);
            var revisedRecipe = PrintableRecipe.Read(revised.RecipeJson!);
            Assert.NotNull(revisedRecipe);
            Assert.Equal(recipe.Parts, revisedRecipe.Parts[..^1]);
            Vector2 expectedCenter = original.WorldCenter + new Vector2((float)x, (float)y);
            Assert.Equal((expectedCenter.X, expectedCenter.Y, 5d),
                ((float)revisedRecipe.Parts[^1].X, (float)revisedRecipe.Parts[^1].Y, revisedRecipe.Parts[^1].Width));
            Assert.Equal((original.WidthMm, original.DepthMm, original.HeightMm), (revised.WidthMm, revised.DepthMm, revised.HeightMm));
        }
        else
        {
            Assert.Equal("hole_position_required", revised.ErrorCode);
            Assert.Null(revised.RecipeJson);
            Assert.Empty(revised.StlBase64);
        }
        Assert.Equal(source, original.Stl);
        Assert.Equal(recipe.Serialize(), target.PrintableRecipeJson);
        Assert.Equal(3, reopened.Messages.Count);
    }

    [Theory]
    [InlineData("unrelated-error")]
    [InlineData("unexpected-file")]
    [InlineData("changed-request")]
    [InlineData("changed-source")]
    [InlineData("changed-recipe")]
    public void Refusal_does_not_arm_a_retry_for_a_different_or_successful_result(string change)
    {
        var (chat, target, request, reply) = Fixture();
        var captured = ChatPrintableRevisionPolicy.CaptureHoleRetryInputs(chat, request);
        var refusal = new PrintableModelResponse { ErrorCode = "hole_position_required" };
        switch (change)
        {
            case "unrelated-error": refusal.ErrorCode = "invalid_recipe"; break;
            case "unexpected-file": refusal.StlBase64 = "fixture"; break;
            case "changed-request": request.Content = "Add a centered 7 mm through hole"; break;
            case "changed-source": target.PrintableStlSha256 = new('b', 64); break;
            case "changed-recipe": target.PrintableRecipeJson = "other fixture"; break;
        }
        Assert.False(ChatPrintableRevisionPolicy.RememberHolePositionRefusal(chat, request, reply, refusal, captured));
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat, "X=0 Y=-25 mm").Target);
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("new-message")]
    [InlineData("changed-recipe")]
    [InlineData("changed-request")]
    [InlineData("partial-reply")]
    [InlineData("duplicate-request")]
    [InlineData("unchanged-position")]
    public void A_position_retry_needs_the_same_exact_live_exchange_and_a_new_position(string change)
    {
        var (chat, target, request, reply) = Fixture();
        var captured = ChatPrintableRevisionPolicy.CaptureHoleRetryInputs(chat, request);
        Assert.True(ChatPrintableRevisionPolicy.RememberHolePositionRefusal(chat, request, reply,
            new PrintableModelResponse { ErrorCode = "hole_position_required" }, captured));
        const string answer = "X=0 Y=-25 mm";
        switch (change)
        {
            case "fork": chat = new Conversation { Messages = [.. chat.Messages] }; break;
            case "new-message": chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Other reply" }); break;
            case "changed-recipe": target.PrintableRecipeJson = "different fixture"; break;
            case "changed-request": request.Content = "Add a centered 7 mm through hole"; break;
            case "partial-reply": reply.TextInterruption = "restart"; break;
            case "duplicate-request": chat.Messages.Insert(0, new ChatMessage { MessageId = request.MessageId }); break;
        }
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(chat,
            change == "unchanged-position" ? "in the center" : answer).Target);
    }

    private static (Conversation, ChatMessage, ChatMessage, ChatMessage) Fixture()
    {
        var chat = new Conversation();
        var target = new ChatMessage { Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            PrintableRecipeOwnerId = chat.Id, PrintableRecipeJson = "fixture recipe", PrintableStlSha256 = new('a', 64),
            Attachments = [new ChatAttachment { MediaType = "model/stl" }] };
        var request = new ChatMessage { Role = "user", Content = "Add a centered 5 mm through hole",
            PrintableRecipeOwnerId = chat.Id, PrintableRevisionTargetId = target.MessageId };
        var reply = new ChatMessage { Role = "assistant", IsError = true };
        chat.Messages.AddRange([target, request, reply]);
        return (chat, target, request, reply);
    }
}
