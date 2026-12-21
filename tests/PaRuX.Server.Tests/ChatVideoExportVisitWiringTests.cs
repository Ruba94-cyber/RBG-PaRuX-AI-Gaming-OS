using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoExportVisitWiringTests
{
    [Theory]
    [InlineData("Export", "Clip", "reviewed")]
    [InlineData("Frame", "Frame", "frame")]
    public void The_review_visit_and_exact_attachment_survive_into_the_copy_checkpoint(string part, string kind, string review)
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string export = File.ReadAllText(Path.Combine(root.FullName, $"src/PaRuX.App/Views/ChatView.Video{part}.cs"));
        string publication = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ImageCrop.cs"));

        Assert.Contains($"ExportChatVideo{kind}Async(owner, attachment, selectedPath, checkedSource, sourceBytes, {review}, visit, StillInChat)", view);
        Assert.Contains("attachment.Id == selectedId && attachment.FileName == selectedName", view);
        Assert.Contains("attachment.MediaJobId == selectedJob && attachment.SizeBytes == selectedSize", view);
        Assert.Contains("using var checkedSource = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)", view);
        Assert.Contains("visit.ReleaseOnRetire(CancelRetiredExport);", export);
        Assert.Contains("inputProof.IsComplete && visit.IsCurrent && ownsReview()", export);
        Assert.Contains("session.PublishPickedMediaCopy(owner, copy, notice, OwnsExportPublication)", export);
        Assert.Contains("requireGamingIdle: true, ownsReview: OwnsExportPublication", export);
        Assert.Contains("if (ownsReview?.Invoke() == false || !stillOwned()) return false;", publication);
        Assert.Contains("if (ownsReview?.Invoke() != false) MessageAdded?.Invoke(result);", publication);
    }
}
