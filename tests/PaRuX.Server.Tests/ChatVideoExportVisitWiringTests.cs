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
        Assert.Contains("inputProof.IsComplete && CanSaveCopy()", export);
        Assert.Contains("session.CaptureAttachedVideoCopy(owner, source, selectedPath)", export);
        Assert.True(export.IndexOf("CaptureAttachedVideoCopy", StringComparison.Ordinal)
            < export.IndexOf("CreateReviewedVideoInputAsync", StringComparison.Ordinal));
        Assert.Contains("session.PublishPickedMediaCopy", export);
        Assert.Contains("session.CommitAttachedVideoCopy", export);
        Assert.Contains("HistoryStore.SaveReviewedChatVideoCopy(owner, review.History,", publication);
        Assert.Contains("ConversationRevision == review.Visit && HistoryStore.MatchesDeferredStoryboardExport(saved)", publication);
        Assert.Contains("MessageAdded?.Invoke(copy);", publication);
        Assert.Contains("? inputProof.IsComplete && visit.IsCurrent && ownsReview()", export);
        if (part == "Export")
        {
            Assert.Contains("using var heldOutput = attachedReview is not null", export);
            Assert.Contains("heldOutput?.Length ?? new FileInfo(output.Path).Length", export);
            Assert.Contains("if (attachedReview is null)\n                {\n                    try { await output.DeleteAsync", export.Replace("\r", ""));
        }
        else
        {
            Assert.Contains("if (attachedReview is null && owned && !retained && output != null)", export);
            Assert.Contains("new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None)", export);
            Assert.Contains("if (!retained) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle)", export);
        }
    }
}
