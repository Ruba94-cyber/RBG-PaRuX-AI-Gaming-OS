using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbCameraContinuityWiringTests
{
    [Fact]
    public void Replacing_a_review_reads_only_the_current_view_and_returns_it_to_the_original()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));

        int review = source.IndexOf("review.Click +=", StringComparison.Ordinal);
        Assert.True(review >= 0);
        int verified = source.IndexOf("if (!InputsStillMatch())", review, StringComparison.Ordinal);
        int camera = source.IndexOf("initialCamera: activePreview.ReadCamera()", review, StringComparison.Ordinal);
        int adoption = source.IndexOf("activePreview = nextPreview;", review, StringComparison.Ordinal);
        Assert.True(verified > review && camera > verified && adoption > camera);

        int restore = source.IndexOf("originalPreview.ApplyCamera(activePreview.ReadCamera());", StringComparison.Ordinal);
        Assert.True(restore > adoption);
        int original = source.IndexOf("activePreview = originalPreview;", restore, StringComparison.Ordinal);
        int retire = source.IndexOf("matchesReview = null;", restore, StringComparison.Ordinal);
        Assert.True(original > restore && retire > original);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = false;", source[original..]);
    }
}
