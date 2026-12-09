using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComfyCalibrationOutputTests : IDisposable
{
    private const string Node = "19";
    private const string Prefix = "run-0123456789abcdef0123456789abcdef";
    private const string FileName = Prefix + "_00001_.png";
    private readonly string _output = Path.Combine(Path.GetTempPath(), "parux-cal-sample-" + Guid.NewGuid().ToString("N"));

    public ComfyCalibrationOutputTests() => Directory.CreateDirectory(Path.Combine(_output, "calibration"));
    public void Dispose() => Directory.Delete(_output, recursive: true);

    [Fact]
    public void Exact_owned_saved_image_is_attributed_to_the_current_sample()
    {
        string path = Create();
        Assert.Equal(path, ComfyCalibrationHarness.RequireCalibrationImage(History(), Node, _output, Prefix));
    }

    [Theory]
    [InlineData("temp", "calibration", FileName)]
    [InlineData("input", "calibration", FileName)]
    [InlineData(null, "calibration", FileName)]
    [InlineData("output", "another-candidate", FileName)]
    [InlineData("output", "calibration", "run-previous_00001_.png")]
    [InlineData("output", "calibration", Prefix + "_.png")]
    [InlineData("output", "calibration", Prefix + "_00001_.jpg")]
    [InlineData("output", "calibration", Prefix + "_sample_.png")]
    public void A_report_cannot_substitute_an_unowned_or_non_save_image(string? kind, string folder, string filename)
    {
        Create();
        Assert.Throws<InvalidDataException>(() =>
            ComfyCalibrationHarness.RequireCalibrationImage(History(kind, folder, filename), Node, _output, Prefix));
    }

    [Fact]
    public void Missing_empty_wrong_node_and_ambiguous_outputs_do_not_complete_the_sample()
    {
        Assert.Throws<InvalidDataException>(() =>
            ComfyCalibrationHarness.RequireCalibrationImage(History(), Node, _output, Prefix));
        string path = Create(empty: true);
        Assert.Throws<InvalidDataException>(() =>
            ComfyCalibrationHarness.RequireCalibrationImage(History(), Node, _output, Prefix));
        File.WriteAllBytes(path, new byte[] { 1 });
        Assert.Throws<InvalidDataException>(() =>
            ComfyCalibrationHarness.RequireCalibrationImage(History(), "23", _output, Prefix));
        JsonObject history = History();
        var images = (JsonArray)history[Node]!["images"]!;
        images.Add(images[0]!.DeepClone());
        Assert.Throws<InvalidDataException>(() =>
            ComfyCalibrationHarness.RequireCalibrationImage(history, Node, _output, Prefix));
    }

    [Fact]
    public void Calibration_graph_requires_one_unambiguous_save_node()
    {
        static JsonObject Save() => new() { ["inputs"] = new JsonObject(), ["class_type"] = "SaveImage" };

        Assert.Throws<InvalidDataException>(() =>
            ComfyCalibrationHarness.PatchWorkflowForRun(new JsonObject(), 7, Prefix, _output));
        var ambiguous = new JsonObject { ["19"] = Save(), ["23"] = Save() };
        Assert.Throws<InvalidDataException>(() =>
            ComfyCalibrationHarness.PatchWorkflowForRun(ambiguous, 7, Prefix, _output));
    }

    private string Create(bool empty = false)
    {
        string path = Path.Combine(_output, "calibration", FileName);
        File.WriteAllBytes(path, empty ? Array.Empty<byte>() : new byte[] { 1 });
        return path;
    }

    private static JsonObject History(string? kind = "output", string folder = "calibration", string file = FileName) =>
        new() { [Node] = new JsonObject
        {
            ["images"] = new JsonArray(new JsonObject
            {
                ["type"] = kind, ["subfolder"] = folder, ["filename"] = file
            })
        } };
}
