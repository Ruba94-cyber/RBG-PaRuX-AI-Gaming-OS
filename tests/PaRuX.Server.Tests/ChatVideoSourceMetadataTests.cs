using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoSourceMetadataTests
{
    private static readonly string Parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fixture-video", "media"));
    private static readonly string Source = Path.Combine(Parent, "fixture.mp4");

    [Theory]
    [InlineData(0x00001000)] // Offline
    [InlineData(0x00040000)] // RecallOnOpen
    [InlineData(0x00400000)] // RecallOnDataAccess
    [InlineData(0x00000400)] // ReparsePoint
    [InlineData(0x00000040)] // Device
    public void Refused_ancestor_is_observed_before_any_descendant_or_video(int flag)
    {
        string refused = Path.GetDirectoryName(Parent)!;
        var observed = new List<string>();
        Assert.False(ChatVideoRangePolicy.HasOrdinarySourceMetadata(Source, path =>
        {
            observed.Add(path);
            return FileAttributes.Directory | (path == refused ? (FileAttributes)flag : 0);
        }));
        Assert.Equal(refused, observed[^1]);
        Assert.DoesNotContain(Parent, observed);
        Assert.DoesNotContain(Source, observed);
    }

    [Theory]
    [InlineData(0x00001000)]
    [InlineData(0x00040000)]
    [InlineData(0x00400000)]
    [InlineData(0x00000400)]
    [InlineData(0x00000040)]
    [InlineData(0x00000010)] // Directory with an MP4-looking name
    public void A_previously_ordinary_video_is_refused_when_a_new_read_observes_unavailable_metadata(int flag)
    {
        FileAttributes source = FileAttributes.Archive;
        FileAttributes Read(string path) => path == Source ? source : FileAttributes.Directory;

        Assert.True(ChatVideoRangePolicy.HasOrdinarySourceMetadata(Source, Read));
        source = (FileAttributes)flag;
        Assert.False(ChatVideoRangePolicy.HasOrdinarySourceMetadata(Source, Read));
    }

    [Fact]
    public void All_ordinary_sources_admit_metadata_once_before_the_held_file_and_both_decoders_avoid_reopening()
    {
        DirectoryInfo? root = new(Directory.GetCurrentDirectory());
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.VideoRange.cs"));
        int admit = view.IndexOf("|| !ChatVideoRangePolicy.HasOrdinarySourceMetadata(path)", StringComparison.Ordinal);
        int open = view.IndexOf("using var checkedSource = new FileStream(path", StringComparison.Ordinal);
        int stream = view.IndexOf("using var previewStream = checkedSource.AsRandomAccessStream()", StringComparison.Ordinal);
        int decoder = view.IndexOf("MediaSource.CreateFromStream(previewStream,", StringComparison.Ordinal);
        Assert.True(admit >= 0 && open > admit && stream > open && decoder > stream);
        Assert.DoesNotContain("MediaSource.CreateFromStorageFile", view);
        foreach (string part in new[] { "VideoFrame", "VideoExport" })
        {
            string export = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", $"ChatView.{part}.cs"));
            int current = export.IndexOf("panel = ShowProgressAsync();", StringComparison.Ordinal);
            int admitExport = export.IndexOf("CreateReviewedVideoInputAsync(held, inputProof, cts.Token)", StringComparison.Ordinal);
            int openExport = export.IndexOf("MediaClip.CreateFromFileAsync(input)", StringComparison.Ordinal);
            int confirmed = export.IndexOf("await inputProof.RequireCompleteAsync()", StringComparison.Ordinal);
            Assert.True(current >= 0 && admitExport > current && openExport > admitExport && confirmed > openExport);
            Assert.Contains("bool OwnsExportPublication() => attachedReview is null", export);
            Assert.Contains("? inputProof.IsComplete && visit.IsCurrent && ownsReview()", export);
            Assert.Contains(": !cts.IsCancellationRequested && inputProof.IsComplete && CanSaveCopy();", export);
            Assert.DoesNotContain("input.Path", export);
        }
    }
}
