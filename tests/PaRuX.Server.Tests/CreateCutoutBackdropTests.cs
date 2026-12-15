using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateCutoutBackdropTests
{
    [Fact]
    public void Backdrop_is_scoped_to_the_exact_opened_result_and_resets_for_each_new_result()
    {
        string result = Read(".Result");
        Assert.Contains("Create_Result_CutoutBackdrop_ComboBox", result);
        Assert.Contains("if (!isCutout || !Path.GetExtension(path).Equals(\".png\"", result);
        Assert.Contains("ReferenceEquals(preview, _cutoutPreviewImage) && ReferenceEquals(preview, _resultImage.Source)", result);
        Assert.Contains("ReferenceEquals(exact, _resultImage.Source)", result);
        string show = result.Split("private void ShowResult(string path, bool isCutout)")[1].Split("private void OpenInlineAudioPreview")[0];
        Assert.True(show.IndexOf("RetireCutoutPreviewBackdrop();", StringComparison.Ordinal)
            < show.IndexOf("_resultPath = path;", StringComparison.Ordinal));
        string backdrop = result.Split("private void ApplyCutoutPreviewBackdrop")[1].Split("private void ShowResult")[0];
        Assert.Contains("Microsoft.UI.Colors.White", backdrop);
        Assert.Contains("Microsoft.UI.Colors.Black", backdrop);
        Assert.DoesNotContain("Save", backdrop);
        Assert.DoesNotContain("SetSource", backdrop);
    }

    [Fact]
    public void A_captured_workspace_record_is_not_required_to_review_the_saved_png()
    {
        string cutout = Read(".Cutout");
        Assert.Contains("registered = await ArtifactCaptureService.Current.CaptureFileAsync(", cutout);
        Assert.Contains("markFinal: true, CancellationToken.None) is not null", cutout);
        int save = cutout.IndexOf("CutoutClient.SaveAsync(asset", StringComparison.Ordinal);
        int registration = cutout.IndexOf("registered = await ArtifactCaptureService", StringComparison.Ordinal);
        int review = cutout.IndexOf("ShowResult(path, isCutout: true)", StringComparison.Ordinal);
        Assert.True(save >= 0 && save < registration && registration < review);
        Assert.Contains("Artifact Workspace registration could not be confirmed.", cutout);
    }

    private static string Read(string suffix)
    {
        string path = "src/PaRuX.App/Views/CreateWorkspaceView" + suffix + ".cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
