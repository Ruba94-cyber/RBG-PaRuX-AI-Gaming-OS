using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaPublisherListingEvidenceTests
{
    private static MediaCatalogueEntryDto Listed() => new()
    {
        Discovered = true, Repository = "publisher/catalogue", FileName = "checkpoint.safetensors",
        Revision = new string('a', 40), Sha256 = new string('b', 64), SizeBytes = 1200, SizeBasis = "exact_listing",
        DownloadUrl = "https://private.example/path?secret=hidden", Reason = "diagnostic payload not for display"
    };

    // Reflection lets the same tests run against the exact former presenter, which did not
    // provide this evidence view (rather than substituting a made-up baseline).
    private static string? Display(MediaCatalogueEntryDto entry, bool italian = false)
    {
        MethodInfo? method = typeof(MediaHubPresenter).GetMethod("PublisherListingText", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (string?)method.Invoke(null, [entry, italian]);
    }

    [Theory]
    [InlineData(true, "Metadati del publisher", "Dimensione pubblicata")]
    [InlineData(false, "does not verify local bytes", "Listed size")]
    public void Exact_publisher_artifact_can_be_reviewed_without_exposing_a_transfer_url(bool italian, string note, string size)
    {
        var row = Listed();
        string text = Assert.IsType<string>(Display(row, italian));
        Assert.Contains(note, text);
        Assert.Contains(size + ": 1200 bytes", text);
        Assert.Contains(row.Repository + " · " + row.FileName, text);
        Assert.Contains(row.Revision, text);
        Assert.Contains("SHA-256: " + row.Sha256, text);
        Assert.DoesNotContain("private.example", text);
        Assert.DoesNotContain("diagnostic payload", text);
        row.DownloadUrl = string.Empty; // Offline provenance remains separately reviewable.
        Assert.Equal(text, Display(row, italian));
    }

    [Theory]
    [InlineData("repo")]
    [InlineData("filename")]
    [InlineData("opaqueName")]
    [InlineData("revision")]
    [InlineData("hash")]
    public void Incomplete_or_ambiguous_pin_does_not_display_any_identity(string field)
    {
        var row = Listed();
        switch (field)
        {
            case "repo": row.Repository = "publisher/../catalogue"; break;
            case "filename": row.FileName = "nested/checkpoint.safetensors"; break;
            case "opaqueName": row.FileName = "invisible\u202edirection.safetensors"; break;
            case "revision": row.Revision = "main"; break;
            case "hash": row.Sha256 = string.Empty; break;
        }
        string text = Assert.IsType<string>(Display(row));
        Assert.Contains("No exact publisher record", text);
        Assert.DoesNotContain(Listed().Revision, text);
        Assert.DoesNotContain(Listed().Sha256, text);
    }

    [Fact]
    public void Derived_size_is_not_publisher_evidence_and_bundled_only_entries_need_no_extra_control()
    {
        var row = Listed();
        row.SizeBasis = "derived_from_parameters";
        Assert.DoesNotContain("Listed size", Display(row));
        row.Discovered = false;
        row.Repository = "";
        Assert.Null(Display(row));
    }

    [Fact]
    public void Catalogue_card_reviews_local_metadata_and_binds_queue_to_its_original_scope()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.MediaCatalogue.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string card = view.Split("private UIElement BuildMediaCatalogueCard(", StringSplitOptions.None)[1]
            .Split("private UIElement BuildMediaSelectionHeader(", StringSplitOptions.None)[0];
        Assert.Contains("panel.Unloaded += (_, _) => retired = true", card);
        Assert.Contains("_mediaSelectionEpoch == reviewedEpoch", card);
        Assert.Contains("_refreshGeneration == reviewedGeneration", card);
        Assert.Contains("DownloadMediaCheckpointAsync(download, get, () => OwnsListing()", card);
        Assert.Contains("SizeBasis = c.SizeBytes > 0 ? \"exact_listing\"", view);
        string evidence = card.Split("MediaHubPresenter.PublisherListingText", StringSplitOptions.None)[1]
            .Split("MediaSelectionModel selection", StringSplitOptions.None)[0];
        Assert.Contains("var details = new Expander", evidence);
        Assert.DoesNotContain("await ", evidence);
        Assert.DoesNotContain("Click", evidence);
    }
}
