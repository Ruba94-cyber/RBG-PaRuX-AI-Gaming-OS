using System.Numerics;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Server;
using PaRuX.Services;
using PaRuX.UITests.Infrastructure;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableStandWidthBoreLineageTests
{
    private static PrintableDesignService NoModel() =>
        new((_, _) => throw new InvalidOperationException("The selected reference cannot fall back to a model."));

    [Fact]
    public async Task Same_chat_width_only_revision_keeps_both_prior_holes_in_order_and_exact_original_bytes()
    {
        var service = NoModel();
        var owner = new Conversation();
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-stand-width-lineage-");
        try
        {
            var original = await service.DesignAsync("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", default);
            ChatMessage originalCard = await SaveCardAsync(original);
            var raised = await FollowAsync("Make it 2.25 mm taller", originalCard);
            ChatMessage raisedCard = await SaveCardAsync(raised);
            var first = await FollowAsync("Add a 5 mm through hole at X=0 Y=-25 mm", raisedCard);
            ChatMessage firstCard = await SaveCardAsync(first);
            var bored = await FollowAsync("Add a 5 mm through hole at X=16 Y=-25 mm", firstCard);
            ChatMessage boredCard = await SaveCardAsync(bored);
            var oldRecipe = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(bored.RecipeJson!));

            var refit = await FollowAsync("Adatta questo supporto a un telefono largo 55 mm", boredCard);
            var revised = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(refit.RecipeJson!));
            Assert.Equal(oldRecipe.HeightScale, revised.HeightScale);
            Assert.Equal(oldRecipe.Parts[3..], revised.Parts[3..]);
            Assert.Equal(new[] { 65d, 55d, 47d }, revised.Parts[..3].Select(p => p.Width));
            for (int i = 0; i < 3; i++)
                Assert.Equal(oldRecipe.Parts[i] with { Width = revised.Parts[i].Width }, revised.Parts[i]);

            byte[] boredBytes = Convert.FromBase64String(bored.StlBase64);
            Assert.Null(PrintableStlAcceptance.CheckStandWidthWithHoles(boredBytes, Convert.FromBase64String(refit.StlBase64),
                82, 65, [(new Vector2(0, -25), 5), (new Vector2(16, -25), 5)]));
            Assert.Equal(boredBytes, await File.ReadAllBytesAsync(boredCard.Attachments[0].LocalPath));

            ChatMessage revisedCard = await SaveCardAsync(refit);
            var undone = await FollowAsync("Fit this stand to a phone 72 mm wide", revisedCard);
            Assert.Equal(bored.StlBase64, undone.StlBase64);
            Assert.Equal(Convert.FromBase64String(original.StlBase64),
                await File.ReadAllBytesAsync(originalCard.Attachments[0].LocalPath));
        }
        finally { temp.Delete(true); }

        async Task<ChatMessage> SaveCardAsync(PrintableModelResponse model)
        {
            Assert.True(string.IsNullOrEmpty(model.ErrorCode), model.Error);
            string id = Guid.NewGuid().ToString("N");
            string path = Path.Combine(temp.FullName, id + ".stl");
            await File.WriteAllBytesAsync(path, Convert.FromBase64String(model.StlBase64));
            var card = new ChatMessage
            {
                Role = "assistant", MessageId = id, PrintableRecipeOwnerId = owner.Id,
                PrintableRecipeJson = model.RecipeJson, PrintableStlSha256 = Digest(model),
                Attachments = [new ChatAttachment { LocalPath = path, MediaType = "model/stl" }]
            };
            owner.Messages.Add(card);
            return card;
        }

        async Task<PrintableModelResponse> FollowAsync(string command, ChatMessage expected)
        {
            Assert.Same(expected, ChatPrintableRevisionPolicy.InspectFollowUp(owner, command).Target);
            var request = new ChatMessage
            {
                Role = "user", Content = command, PrintableRecipeOwnerId = owner.Id,
                PrintableRevisionTargetId = expected.MessageId
            };
            var reply = new ChatMessage { Role = "assistant" };
            owner.Messages.AddRange([request, reply]);
            const long visit = 3;
            var selected = Assert.IsType<ChatPrintableRevisionPolicy.RevisionSource>(
                ChatPrintableRevisionPolicy.CaptureRevisionSource(owner, visit, request, reply));
            Assert.Same(expected, selected.Target);
            Assert.True(await selected.VerifyAsync(() => selected.Matches(owner, visit), async (path, digest, ct) =>
                string.Equals(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, ct))),
                    digest, StringComparison.Ordinal), default));
            var result = await service.ReviseBoundAsync(selected.Instruction, selected.Recipe, selected.Sha256, default);
            Assert.True(string.IsNullOrEmpty(result.ErrorCode), result.Error);
            Assert.True(selected.Matches(owner, visit));
            owner.Messages.RemoveAt(owner.Messages.Count - 1); // The next fixture card carries the verified bytes.
            return result;
        }
    }

    [Fact]
    public async Task Narrower_width_refuses_an_existing_edge_hole_and_a_stale_receipt()
    {
        var service = NoModel();
        var original = await service.DesignAsync("Create a tilted phone stand for a phone 72 mm wide and 8 mm thick", default);
        var bored = await service.ReviseBoundAsync("Add a 5 mm through hole at X=34 Y=-25 mm",
            original.RecipeJson!, Digest(original), default);
        Assert.True(string.IsNullOrEmpty(bored.ErrorCode), bored.Error);
        const string refit = "Fit this stand to a phone 55 mm wide";
        var edge = await service.ReviseBoundAsync(refit, bored.RecipeJson!, Digest(bored), default);
        Assert.Equal("stand_width_hole_clearance", edge.ErrorCode);
        Assert.Empty(edge.StlBase64);
        Assert.Null(edge.RecipeJson);
        var stale = await service.ReviseBoundAsync(refit, bored.RecipeJson!, Digest(original), default);
        Assert.Equal("revision_receipt_changed", stale.ErrorCode);
        Assert.Empty(stale.StlBase64);
        Assert.Null(stale.RecipeJson);
    }

    private static string Digest(PrintableModelResponse model) => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(model.StlBase64)));
}
