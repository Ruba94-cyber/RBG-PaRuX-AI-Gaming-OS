using System;
using System.IO;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaGalleryPreviewPolicyTests
{
    [Fact]
    public void Preview_accepts_existing_local_media_without_decoding_it()
    {
        string folder = Path.Combine(Path.GetTempPath(), "parux-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string image = Path.Combine(folder, "sample.png");
        string video = Path.Combine(folder, "sample.mp4");
        try
        {
            // Preview admission only checks identity and local extension; it does
            // not decode bytes or launch a player during a background gallery scan.
            File.WriteAllBytes(image, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(video, new byte[] { 4, 5, 6 });
            Assert.Equal(MediaGalleryPreviewKind.Image,
                MediaGalleryPreviewPolicy.KindFor(MediaGalleryItemMapper.FromFile(image)));
            Assert.Equal(MediaGalleryPreviewKind.Video,
                MediaGalleryPreviewPolicy.KindFor(MediaGalleryItemMapper.FromFile(video)));
            Assert.InRange(MediaGalleryPreviewPolicy.PreviewDecodeWidth, 1, 1280);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Preview_rejects_executables_even_if_metadata_claims_image()
    {
        string folder = Path.Combine(Path.GetTempPath(), "parux-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string executable = Path.Combine(folder, "not-an-image.exe");
        try
        {
            File.WriteAllBytes(executable, new byte[] { 1, 2 });
            MediaGalleryItem untrusted = Item(executable, "image", "image/png");
            Assert.Equal(MediaGalleryPreviewKind.Unavailable, MediaGalleryPreviewPolicy.KindFor(untrusted));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Gallery_can_normalize_missing_local_file_without_probing_it_for_refresh()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png");
        MediaGalleryItem item = Item(missing);
        Assert.False(File.Exists(missing));
        Assert.True(MediaGalleryPreviewPolicy.TryGetLocalMediaPath(item, out string full));
        Assert.Equal(Path.GetFullPath(missing), full);
        // Recognizing a path for deduplication never grants preview or
        // deletion admission for a missing file.
        Assert.Equal(MediaGalleryPreviewKind.Unavailable, MediaGalleryPreviewPolicy.KindFor(item));
        Assert.False(MediaGalleryBrowser.CanDelete(item, Path.GetDirectoryName(missing)));
    }

    [Fact]
    public void Path_only_normalizer_rejects_unsupported_remote_and_relative_refs()
    {
        Assert.False(MediaGalleryPreviewPolicy.TryGetLocalMediaPath(
            Item("https://example.org/image.png"), out _));
        Assert.False(MediaGalleryPreviewPolicy.TryGetLocalMediaPath(
            Item(@"\\server\share\movie.mp4", "video", "video/mp4"), out _));
        Assert.False(MediaGalleryPreviewPolicy.TryGetLocalMediaPath(Item("local.png"), out _));
        Assert.False(MediaGalleryPreviewPolicy.TryGetLocalMediaPath(
            Item(Path.Combine(Path.GetTempPath(), "script.ps1")), out _));
    }

    [Fact]
    public void Preview_rejects_missing_relative_and_remote_references()
    {
        Assert.Equal(MediaGalleryPreviewKind.Unavailable, MediaGalleryPreviewPolicy.KindFor(null));
        Assert.Equal(MediaGalleryPreviewKind.Unavailable,
            MediaGalleryPreviewPolicy.KindFor(Item("media.png")));
        Assert.Equal(MediaGalleryPreviewKind.Unavailable,
            MediaGalleryPreviewPolicy.KindFor(Item("invalid" + '\0' + ".png")));
        Assert.Equal(MediaGalleryPreviewKind.Unavailable,
            MediaGalleryPreviewPolicy.KindFor(Item("https://example.org/clip.mp4", "video", "video/mp4")));
        Assert.Equal(MediaGalleryPreviewKind.Unavailable,
            MediaGalleryPreviewPolicy.KindFor(Item(@"\\server\share\clip.mp4", "video", "video/mp4")));
        Assert.Equal(MediaGalleryPreviewKind.Unavailable,
            MediaGalleryPreviewPolicy.KindFor(Item(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4"),
                "video", "video/mp4")));
    }

    [Fact]
    public void Preview_rejects_incomplete_or_unsupported_media_without_changing_file()
    {
        string folder = Path.Combine(Path.GetTempPath(), "parux-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string unsupported = Path.Combine(folder, "document.html");
        try
        {
            File.WriteAllText(unsupported, "<test>local content</test>");
            long sizeBefore = new FileInfo(unsupported).Length;
            Assert.Equal(MediaGalleryPreviewKind.Unavailable,
                MediaGalleryPreviewPolicy.KindFor(Item(unsupported, "image", "image/png")));
            Assert.Equal(sizeBefore, new FileInfo(unsupported).Length);
            Assert.True(File.Exists(unsupported));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, FileAttributes.ReparsePoint)]
    [InlineData(true, FileAttributes.Offline)]
    [InlineData(true, (FileAttributes)0x00040000)]
    [InlineData(true, (FileAttributes)0x00400000)]
    [InlineData(false, FileAttributes.Offline)]
    [InlineData(false, (FileAttributes)0x00040000)]
    [InlineData(false, (FileAttributes)0x00400000)]
    public void Video_preview_never_certifies_an_unavailable_source(bool flagParent, FileAttributes flag)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-gallery-video-");
        try
        {
            string path = Path.Combine(temp.FullName, "sample.MP4");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            int leafReads = 0;
            FileAttributes Attributes(string observed)
            {
                if (observed == path) leafReads++;
                bool flagged = flagParent ? observed == temp.FullName : observed == path;
                return flagged ? File.GetAttributes(observed) | flag : File.GetAttributes(observed);
            }

            MediaGalleryItem item = Item(path, "video", "video/mp4");
            Assert.True(MediaGalleryPreviewPolicy.TryGetLocalMediaPath(item, out _));
            Assert.Equal(MediaGalleryPreviewKind.Unavailable, MediaGalleryPreviewPolicy.KindFor(item, Attributes));
            Assert.Equal(flagParent ? 0 : 1, leafReads);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void On_a_host_supporting_links_a_video_through_a_linked_directory_is_not_ready()
    {
        // Windows CI may not grant symbolic-link creation. Above synthetic
        // attribute cases still exercise the same Windows metadata decisions.
        if (OperatingSystem.IsWindows()) return;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-gallery-video-");
        try
        {
            string target = Directory.CreateDirectory(Path.Combine(temp.FullName, "ordinary")).FullName;
            string link = Path.Combine(temp.FullName, "redirect");
            Directory.CreateSymbolicLink(link, target);
            File.WriteAllBytes(Path.Combine(target, "sample.mp4"), new byte[] { 1, 2, 3 });
            MediaGalleryItem item = Item(Path.Combine(link, "sample.mp4"), "video", "video/mp4");
            Assert.True(MediaGalleryPreviewPolicy.TryGetLocalMediaPath(item, out _));
            Assert.Equal((MediaGalleryPreviewKind.Unavailable, MediaGalleryOutputState.Unsupported),
                (MediaGalleryPreviewPolicy.KindFor(item), MediaGalleryOutputRecovery.Inspect(item)));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Shell_thumbnail_reobserves_video_metadata_after_opening_the_storage_file()
    {
        const string relative = "src/PaRuX.App/Services/MediaGalleryVideoThumbnailService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        const string admission = "MediaGalleryPreviewPolicy.KindFor(item) != MediaGalleryPreviewKind.Video";
        int decoderGate = view.IndexOf("await _decoderGate.WaitAsync(cancellationToken)", StringComparison.Ordinal);
        int first = view.IndexOf(admission, decoderGate, StringComparison.Ordinal);
        int metadata = view.IndexOf("var fileInfo = new FileInfo(source);", decoderGate, StringComparison.Ordinal);
        int open = view.IndexOf("await StorageFile.GetFileFromPathAsync(source)", decoderGate, StringComparison.Ordinal);
        int check = view.IndexOf(admission, open, StringComparison.Ordinal);
        int decode = view.IndexOf("await file.GetThumbnailAsync(", open, StringComparison.Ordinal);
        Assert.True(decoderGate >= 0 && first > decoderGate && metadata > first
            && open > metadata && check > open && decode > check);
    }

    private static MediaGalleryItem Item(string path, string type = "image", string mediaType = "image/png") => new()
    {
        Id = "preview-test", Title = "Test output", ArtifactType = type,
        MediaType = mediaType, FilePath = path, Prompt = "test",
        Model = "Local", CreatedUtc = DateTime.UtcNow, Status = "final"
    };
}
