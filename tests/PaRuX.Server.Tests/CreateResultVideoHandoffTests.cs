using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateResultVideoHandoffTests
{
    [Theory]
    [InlineData("generated.PNG", true)]
    [InlineData("generated.jpg", true)]
    [InlineData("generated.JPEG", true)]
    [InlineData("generated.webp", true)]
    [InlineData("generated.bmp", false)]
    [InlineData("generated.png.mp4", false)]
    [InlineData("generated.webp ", false)]
    [InlineData(null, false)]
    public void Result_offers_only_formats_supported_by_the_start_image_loader(string? path, bool eligible) =>
        Assert.Equal(eligible, VideoStartImageUpload.IsSupportedGeneratedFileName(path));

    [Fact]
    public void A_result_cannot_override_a_new_picker_clear_or_replacement_and_never_dispatches_media()
    {
        const string target = "src/PaRuX.App/Views/CreateWorkspaceView.Result.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, target)))
            root = root.Parent;
        Assert.NotNull(root);
        string result = File.ReadAllText(Path.Combine(root.FullName, target));
        const string start = "private async void UseResultAsVideoStart_Click";
        string handoff = result.Split(start)[1].Split("private static Button ResultButton")[0];
        Assert.Contains("_resultPath is not { } result", handoff);
        Assert.Contains("VideoStartImageUpload.IsSupportedGeneratedFileName(result)", handoff);
        Assert.Contains("long handoff = ++_videoStartPickerRequest;", handoff);
        Assert.Contains("SelectMode(\"Video\");", handoff);
        Assert.Contains("handoff != _videoStartPickerRequest", handoff);
        Assert.Contains("!string.Equals(result, _resultPath, StringComparison.Ordinal)", handoff);
        Assert.Contains("await SetVideoStartImageAsync(result);", handoff);
        Assert.DoesNotContain("_videoStartImagePath =", result);
        Assert.DoesNotContain("GenerateMediaAsync", handoff);
        Assert.DoesNotContain("MediaJob", handoff);
        Assert.DoesNotContain("Prewarm", handoff);
    }

    [Fact]
    public void The_shared_picker_path_retires_old_advice_and_pins_generation_to_the_same_revision()
    {
        const string target = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, target)))
            root = root.Parent;
        Assert.NotNull(root);
        string create = File.ReadAllText(Path.Combine(root.FullName, target));
        string selection = create.Split("private async Task SetVideoStartImageAsync")[1]
            .Split("private void RenderVideoStartImageAspect")[0];
        Assert.Contains("long selection = ++_videoStartImageRevision;", selection);
        Assert.Contains("_videoStartImageHeader = null;", selection);
        Assert.Contains("_videoStartCheck.Text = string.Empty;", selection);
        Assert.Contains("if (selection != _videoStartImageRevision) return;", selection);
        Assert.Contains("RenderVideoStartImageAspect();", selection);
        Assert.Contains("if (picker == _videoStartPickerRequest && !string.IsNullOrEmpty(picked)", create);
        string generation = create.Split("private async Task GenerateMediaAsync")[1];
        int optional = generation.IndexOf("if (!string.IsNullOrEmpty(selectedStartImage))", StringComparison.Ordinal);
        Assert.True(optional >= 0);
        int read = generation.IndexOf("VideoStartImageUpload.ReadPickedFileAsync(selectedStartImage, ticket.Token)", optional, StringComparison.Ordinal);
        int before = generation.IndexOf("if (selectedStartImageRevision != _videoStartImageRevision)", StringComparison.Ordinal);
        int after = generation.LastIndexOf("if (selectedStartImageRevision != _videoStartImageRevision)", StringComparison.Ordinal);
        Assert.True(before >= 0 && read > before && after > read);
    }
}
