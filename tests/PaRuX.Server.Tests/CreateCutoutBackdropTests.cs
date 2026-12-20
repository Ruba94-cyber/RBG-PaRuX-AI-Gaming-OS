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
    public void The_committed_current_cutout_is_reviewable_without_project_registration()
    {
        string cutout = Read(".Cutout");
        int save = cutout.IndexOf("ReviewedCutoutClient.RemoveAndSaveAsync(exact, core, OwnsSource", StringComparison.Ordinal);
        int check = cutout.IndexOf("if (!OwnsSource())", save, StringComparison.Ordinal);
        int review = cutout.IndexOf("ShowResult(path, isCutout: true)", StringComparison.Ordinal);
        Assert.True(save >= 0 && save < check && check < review);
        Assert.DoesNotContain("ArtifactCaptureService", cutout);
        Assert.Contains("It was not added to a project or shared.", cutout);
    }

    [Fact]
    public void Result_quick_action_only_reviews_the_exact_picked_source_without_starting_cutout()
    {
        string result = Read(".Result");
        string action = result.Split("Create_Result_RemoveBackground_Button", StringSplitOptions.None)[1]
            .Split("Create_Result_Animate_Button", StringSplitOptions.None)[0];
        Assert.Contains("_resultPath is not { } path", action);
        Assert.Contains("await UseHandedOffEditSourceAsync(path)", action);
        Assert.DoesNotContain("RemoveReviewedBackgroundAsync", action);
        Assert.DoesNotContain("BeginOperation(", action);
        string cutout = Read(".Cutout");
        Assert.Contains("ReferenceEquals(_inpaintReviewedSource, exact)", cutout);
        Assert.Contains("exact.Selection == _editSelection && exact.Path == _editSourcePath", cutout);
        Assert.Contains("OwnsEditVisit(visit) && _resultVersion == resultVersion", cutout);
        Assert.Contains("TryReadReviewedCoreIdentity()", cutout);
        Assert.Contains("Wait until local setup reports ready", cutout);
        string shared = Read(".Inpaint");
        int reset = shared.IndexOf("_cutoutSourcePreview.Source = null", StringComparison.Ordinal);
        int decode = shared.IndexOf("await bitmap.SetSourceAsync(stream)", StringComparison.Ordinal);
        int prove = shared.IndexOf("_inpaintReviewedSource = reviewed", StringComparison.Ordinal);
        int preview = shared.IndexOf("_cutoutSourcePreview.Source = bitmap", StringComparison.Ordinal);
        Assert.True(reset >= 0 && reset < decode && decode < prove && prove < preview);
        Assert.DoesNotContain("EnsureRunningAsync", cutout);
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
