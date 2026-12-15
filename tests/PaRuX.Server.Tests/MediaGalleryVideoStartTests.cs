using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaGalleryVideoStartTests
{
    [Theory]
    [InlineData("good.png", "final", "image/png", true)]
    [InlineData("good.JPEG", "completed", "image/jpeg", true)]
    [InlineData("good.webp", "FINAL", "image/webp", true)]
    [InlineData("partial.png", "running", "image/png", false)]
    [InlineData("failed.png", "failed", "image/png", false)]
    [InlineData("unverified.png", "unknown", "image/png", false)]
    [InlineData("still.gif", "final", "image/gif", false)]
    [InlineData("clip.mp4", "final", "video/mp4", false)]
    [InlineData("contradictory.png", "final", "video/mp4", false)]
    public void Offers_only_finished_images_in_formats_the_video_editor_accepts(
        string name, string status, string mime, bool eligible) =>
        Assert.Equal(eligible, MediaGalleryVideoStart.CanOffer(Item(name, status, mime)));

    [Theory]
    [InlineData("mapped-root", 0, 0, false)]
    [InlineData("redirected-parent", 1, 0, false)]
    [InlineData("offline-output", 1, 0, false)]
    [InlineData("empty", 1, 1, false)]
    [InlineData("oversized", 1, 1, false)]
    [InlineData("local-image", 1, 1, true)]
    public void Known_local_root_and_ordinary_ancestors_hold_before_reading_image_metadata(
        string scenario, int observes, int sizeReads, bool retained)
    {
        var item = Item("gallery.png");
        int rootReads = 0, lengthReads = 0;
        bool leafRead = false;
        string? selected = MediaGalleryVideoStart.ObserveLocalPath(item,
            _ => { rootReads++; return scenario != "mapped-root"; },
            query =>
            {
                if (query == item.FilePath)
                {
                    leafRead = true;
                    return scenario == "offline-output" ? FileAttributes.Offline : FileAttributes.Normal;
                }
                return scenario == "redirected-parent" ? FileAttributes.ReparsePoint : FileAttributes.Directory;
            },
            _ =>
            {
                lengthReads++;
                return scenario switch { "empty" => 0, "oversized" => 100L << 20, _ => 100 };
            });
        Assert.Equal(1, rootReads);
        Assert.Equal(observes != 0 && scenario != "redirected-parent", leafRead);
        Assert.Equal(sizeReads, lengthReads);
        Assert.Equal(retained ? item.FilePath : null, selected);
    }

    [Fact]
    public void Review_bytes_remain_bound_to_the_staged_image_without_relying_on_name_or_length()
    {
        var item = Item("gallery.png");
        byte[] original = [1, 2, 3];
        var reviewed = new MediaGalleryVideoStart.StagedImage(item, item.FilePath, original);
        original[1] = 9;
        Assert.Same(item, reviewed.Item);
        Assert.True(reviewed.Matches([1, 2, 3]));
        Assert.False(reviewed.Matches(original));
    }

    [Fact]
    public void Contextual_gallery_action_captures_current_card_and_rechecks_before_adoption_and_generation()
    {
        const string store = "src/PaRuX.App/Views";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, store, "MediaGalleryView.cs"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string name) => File.ReadAllText(Path.Combine(root.FullName, store, name + ".cs"));
        string gallery = Read("MediaGalleryView");
        Assert.Contains("cardVisit == _videoHandoffCards", gallery);
        Assert.Contains("ReferenceEquals(candidate, item)", gallery);
        Assert.Contains("if (OwnsCard()) ItemReusedAsVideoStart?.Invoke(item, OwnsCard);", gallery);
        string handoff = Read("CreateWorkspaceView.VideoGallery");
        Assert.Contains("if (!Current(\"Gallery\", galleryVisit)) return;", handoff);
        Assert.Contains("if (!Current(\"Video\", unchecked(galleryVisit + 1))) return;", handoff);
        Assert.Contains("_stagedGalleryVideoStart = staged;", handoff);
        Assert.DoesNotContain("request.Prompt", handoff);
        Assert.DoesNotContain("GenerateMediaAsync", handoff);
        string create = Read("CreateWorkspaceView");
        Assert.Contains("_stagedGalleryVideoStart = null;", create);
        Assert.Contains("!galleryStart.Matches(reviewedVideoReference)", create);
        int match = create.IndexOf("!galleryStart.Matches(reviewedVideoReference)", StringComparison.Ordinal);
        int send = create.IndexOf("ApplyPromptEnhancementAsync(_enhanceVideo", StringComparison.Ordinal);
        Assert.True(match >= 0 && match < send);
    }

    private static MediaGalleryItem Item(string name, string status = "final", string mime = "image/png") => new()
    {
        Id = "fixture", Title = "Gallery fixture", ArtifactType = "image", MediaType = mime,
        FilePath = Path.Combine(Path.GetTempPath(), "local-synthetic-gallery", name),
        Prompt = "", Model = "", CreatedUtc = DateTime.UnixEpoch, Status = status
    };
}
