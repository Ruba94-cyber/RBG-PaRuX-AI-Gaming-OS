using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableClipRefitTests
{
    private static PrintableDesignService NewDesign() =>
        new((_, _) => throw new InvalidOperationException("The exact local clip edit must not call a model."));

    [Theory]
    [InlineData(4, 14, false)]
    [InlineData(14, 4, false)]
    [InlineData(7.5, 10.1, true)]
    [InlineData(11.9, 12.1, false)]
    [InlineData(8, 8.1, false)]
    public async Task Refit_preserves_original_and_changes_both_channel_and_slot(double initial, double target, bool raised)
    {
        var service = NewDesign();
        var original = await service.DesignAsync(FormattableString.Invariant($"Create a cable clip for a {initial:0.0} mm cable"), default);
        Assert.NotNull(original.StlBase64);
        if (raised)
            original = await service.ReviseAsync("Make it taller", original.RecipeJson!, default, Digest(original));
        Assert.NotNull(original.StlBase64);
        byte[] source = Convert.FromBase64String(original.StlBase64!);
        string receipt = Digest(original);
        string instruction = raised
            ? FormattableString.Invariant($"Adatta questa clip a un cavo da {target:0.0} mm").Replace('.', ',')
            : FormattableString.Invariant($"Fit this clip to a {target:0.0} mm cable");
        var revised = await service.ReviseAsync(instruction, original.RecipeJson!, default, receipt);
        Assert.True(string.IsNullOrEmpty(revised.ErrorCode), revised.Error);
        byte[] variant = Convert.FromBase64String(Assert.IsType<string>(revised.StlBase64));
        Assert.Equal(source, Convert.FromBase64String(original.StlBase64!));
        Assert.NotEqual(receipt, Digest(revised));

        PrintableRecipe prior = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(original.RecipeJson!));
        PrintableRecipe next = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(revised.RecipeJson!));
        Assert.Equal(prior.HeightScale, next.HeightScale);
        Assert.Equal(raised ? 1.1 : 1, next.HeightScale, 8);
        Assert.Equal("cylinder_y", next.Parts[1].Shape);
        Assert.Equal(target + 0.6, next.Parts[1].Width, 8);
        Assert.Equal(target * 0.75, next.Parts[2].Width, 8);
        Assert.Equal(3, next.Parts.Length);

        // Independently decode the output bounds and require all undirected
        // edges to be paired. The original source is still selectable.
        (Vector3 min, Vector3 max) = BoundsOfClosedMesh(variant);
        Assert.Equal(0, min.Z);
        Assert.InRange(max.X - min.X, (float)next.Parts[0].Width - 0.075f, (float)next.Parts[0].Width + 0.075f);
        Assert.InRange(max.Y - min.Y, (float)next.Parts[0].Depth - 0.075f, (float)next.Parts[0].Depth + 0.075f);
        Assert.InRange(max.Z, (float)(next.Parts[0].Height * next.HeightScale) - 0.075f, (float)(next.Parts[0].Height * next.HeightScale) + 0.075f);
        var undo = await service.ReviseAsync(FormattableString.Invariant($"Fit this clip to a {initial:0.0} mm cable"),
            revised.RecipeJson!, default, Digest(revised));
        Assert.Equal(receipt, Digest(undo));
    }

    [Theory]
    [InlineData("unchanged", "clip_refit_unchanged")]
    [InlineData("stale", "revision_receipt_changed")]
    [InlineData("missing", "revision_receipt_required")]
    [InlineData("phone", "clip_refit_unavailable")]
    [InlineData("unsupported-recipe", "clip_refit_unavailable")]
    [InlineData("no-units", "clip_refit_invalid_diameter")]
    [InlineData("precision", "clip_refit_invalid_diameter")]
    public async Task Refit_refuses_without_a_variant_for_unproven_inputs(string scenario, string error)
    {
        var service = NewDesign();
        var original = await service.DesignAsync(scenario == "phone"
            ? "Create a tilted phone stand for a phone 70 mm wide and 10 mm thick" : "Create a cable clip for a 8 mm cable", default);
        Assert.NotNull(original.StlBase64);
        string recipe = original.RecipeJson!;
        if (scenario == "unsupported-recipe")
        {
            PrintableRecipe parsed = Assert.IsType<PrintableRecipe>(PrintableRecipe.Read(recipe));
            recipe = (parsed with { Parts = [.. parsed.Parts, new PrintablePart("cut", "cylinder_z", 0, 0, 0, 4, 4, 7)] }).Serialize();
        }
        var result = await service.ReviseAsync(scenario switch
        {
            "unchanged" => "Fit this clip to a 8 mm cable",
            "no-units" => "Fit this clip to a 10 cable",
            "precision" => "Fit this clip to a 10.01 mm cable",
            _ => "Fit this clip to a 10 mm cable"
        }, recipe, default, scenario switch { "stale" => new string('a', 64), "missing" => null, _ => Digest(original) });
        Assert.Equal(error, result.ErrorCode);
        Assert.Empty(result.StlBase64);
        Assert.Null(result.RecipeJson);
    }

    [Fact]
    public async Task Refit_fresh_and_ambiguous_intent_do_not_create_a_generic_stl()
    {
        var service = NewDesign();
        foreach (string text in new[] { "Fit this clip to a 10 mm cable", "Fit this clip to a bigger cable", "Adatta questa clip a un cavo da 10", "Fit this clip to", "Adatta questa clip a" })
        {
            var result = await service.DesignAsync(text, default);
            Assert.Equal("revision_target_required", result.ErrorCode);
            Assert.Empty(result.StlBase64);
        }
        Assert.False(PrintableHoleRevision.IsSupportedRevision("Fit this clip to a 10 mm cable?"));
        Assert.False(PrintableHoleRevision.IsSupportedRevision("Can I fit this clip to a 10 mm cable?"));
    }

    [Fact]
    public void Refit_routes_only_to_the_exact_selectable_same_chat_source()
    {
        const string text = "Fit this clip to a 10 mm cable";
        var owner = new Conversation();
        var target = new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            PrintableRecipeOwnerId = owner.Id, PrintableRecipeJson = "synthetic recipe",
            PrintableStlSha256 = new('a', 64),
            Attachments = [new ChatAttachment { MediaType = "model/stl", LocalPath = "synthetic.stl" }]
        };
        owner.Messages.Add(target);
        var plan = ChatPrintableRevisionPolicy.InspectFollowUp(owner, text);
        Assert.Same(target, plan.Target);
        Assert.False(plan.NeedsPosition);
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(owner, text + "?").Target);
        Assert.Null(ChatPrintableRevisionPolicy.InspectFollowUp(new Conversation { Messages = [target] }, text).Target);
        ChatMessage request = new() { Role = "user", Content = text, PrintableRecipeOwnerId = owner.Id,
            PrintableRevisionTargetId = target.MessageId };
        ChatMessage reply = new() { Role = "assistant" };
        owner.Messages.Add(request);
        owner.Messages.Add(reply);
        var capture = ChatPrintableRevisionPolicy.CaptureRevisionSource(owner, 2, request, reply);
        Assert.NotNull(capture);
        Assert.True(capture.Matches(owner, 2));
        Assert.False(capture.Matches(owner, 3));
        target.PrintableStlSha256 = new('b', 64);
        Assert.False(capture.Matches(owner, 2));
    }

    private static string Digest(PrintableModelResponse response) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(Assert.IsType<string>(response.StlBase64))));

    private static (Vector3 Min, Vector3 Max) BoundsOfClosedMesh(byte[] stl)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(stl.AsSpan(80, 4));
        Assert.Equal(84 + count * 50, stl.Length);
        Dictionary<(Vector3, Vector3), int> edges = new();
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        for (int face = 0; face < count; face++)
        {
            Vector3 a = Vertex(84 + 50 * face + 12);
            Vector3 b = Vertex(84 + 50 * face + 24);
            Vector3 c = Vertex(84 + 50 * face + 36);
            Edge(a, b); Edge(b, c); Edge(c, a);
        }
        Assert.All(edges.Values, hits => Assert.Equal(2, hits));
        return (min, max);

        Vector3 Vertex(int offset)
        {
            Vector3 v = new(BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(stl.AsSpan(offset + 8, 4)));
            min = Vector3.Min(min, v);
            max = Vector3.Max(max, v);
            return v;
        }
        void Edge(Vector3 a, Vector3 b)
        {
            if (a.X > b.X || (a.X == b.X && (a.Y > b.Y || (a.Y == b.Y && a.Z > b.Z)))) (a, b) = (b, a);
            edges[(a, b)] = edges.GetValueOrDefault((a, b)) + 1;
        }
    }
}
