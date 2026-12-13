using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LtxSamplingLinkTests
{
    [Theory]
    [InlineData(true, "sampler-port")]
    [InlineData(false, "sampler-class")]
    [InlineData(true, "sigma-source")]
    [InlineData(false, "sigma-port")]
    [InlineData(true, "scheduler-latent")]
    [InlineData(false, "scheduler-latent")]
    [InlineData(true, "scheduler-class")]
    public void Ltx_receipts_refuse_changed_sampling_control_topology(bool image, string change)
    {
        JsonObject request = Load(image ? "ltxv-i2v-api.json" : "ltxv-t2v-api.json");
        var graph = request["prompt"]!.AsObject();
        var contract = VideoFamilyContracts.Ltx;
        var original = Assert.IsType<VideoSubmissionModels.Checkpoints>(VideoSubmissionModels.ReadContinuation(request, contract));
        const string frame = "reference.png";
        if (image)
        {
            contract.ApplyStartImage(request, frame);
            VideoSubmissionModels.RequireStartImage(request, contract, frame);
        }
        JsonObject Inputs(string id) => graph[id]!["inputs"]!.AsObject();
        switch (change)
        {
            case "sampler-port": Inputs("8")["sampler"] = new JsonArray("13", 1); break;
            case "sampler-class": graph["13"]!["class_type"] = "UnexpectedSampler"; break;
            case "sigma-source": Inputs("8")["sigmas"] = new JsonArray("13", 0); break;
            case "sigma-port": Inputs("8")["sigmas"] = new JsonArray("12", 1); break;
            case "scheduler-latent": Inputs("12")["latent"] = new JsonArray("6", image ? 0 : 2); break;
            case "scheduler-class": graph["12"]!["class_type"] = "UnexpectedScheduler"; break;
        }
        Assert.Equal(original.Primary, VideoSubmissionModels.Read(request, contract)?.Primary);
        Assert.Throws<VideoContinuationLoaderException>(() => VideoSubmissionModels.RequireSameContinuationLoaders(request, contract, original));
        if (image)
            Assert.Throws<InvalidDataException>(() => VideoSubmissionModels.RequireStartImage(request, contract, frame));
    }

    [Fact]
    public void Shipped_ltx_text_and_image_graphs_keep_one_receipt_with_their_own_latent_port()
    {
        var contract = VideoFamilyContracts.Ltx;
        JsonObject text = Load("ltxv-t2v-api.json");
        JsonObject image = Load("ltxv-i2v-api.json");
        var original = Assert.IsType<VideoSubmissionModels.Checkpoints>(VideoSubmissionModels.ReadContinuation(text, contract));
        contract.ApplyStartImage(image, "reference.png");
        VideoSubmissionModels.RequireStartImage(image, contract, "reference.png");
        VideoSubmissionModels.RequireSameContinuationLoaders(image, contract, original);
    }

    private static JsonObject Load(string template) => JsonNode.Parse(ConfigAssets.ReadEmbedded(template)!)!.AsObject();
}
