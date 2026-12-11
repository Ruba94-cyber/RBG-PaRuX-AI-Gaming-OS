using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaCatalogueDownloadUrlTests
{
    private static readonly string Revision = new('a', 40);

    private static MediaCatalogueVariant Variant(bool discovered, string? repository, string? revision, string? path) =>
        new("fixture", "Fixture", "standard", null, "bf16", repository, path, "fixture.safetensors",
            32, "exact_listing", "apache-2.0", 1, true, false, "fixture", Array.Empty<string>(), revision,
            new string('b', 64), Discovery: discovered ? new MediaDiscoveryMeta(1, 0, null, "fixture") : null);

    [Theory]
    [InlineData("split 1/model (v2).safetensors", "split%201/model%20%28v2%29.safetensors")]
    [InlineData("weights/modèle+1.safetensors", "weights/mod%C3%A8le%2B1.safetensors")]
    [InlineData("weights/model.safetensors", "weights/model.safetensors")]
    public void Discovery_uses_the_canonical_escaped_publisher_path(string path, string escaped)
    {
        MediaCatalogueVariant variant = Variant(true, "fixture/reviewed", Revision, path);
        Assert.Equal($"https://huggingface.co/fixture/reviewed/resolve/{Revision}/{escaped}", variant.DownloadUrl);
        Assert.Equal(ModelDiscoveryIdentity.PinnedUrl("fixture/reviewed", Revision, path), variant.DownloadUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("main")]
    [InlineData("refs/heads/main")]
    public void Discovery_never_substitutes_a_mutable_revision(string? revision) =>
        Assert.Null(Variant(true, "fixture/reviewed", revision, "fixture.safetensors").DownloadUrl);

    [Theory]
    [InlineData("fixture/reviewed", "../fixture.safetensors")]
    [InlineData("fixture/reviewed", "weights/file#1.safetensors")]
    [InlineData("fixture/reviewed", "weights/f%2F1.safetensors")]
    [InlineData("fixture/reviewed", null)]
    [InlineData("fixture/reviewed/other", "fixture.safetensors")]
    public void Discovery_with_no_canonical_publisher_file_has_no_download_url(string repo, string? path) =>
        Assert.Null(Variant(true, repo, Revision, path).DownloadUrl);

    [Fact]
    public void Undiscovered_legacy_catalogue_keeps_existing_url_behavior() =>
        Assert.Equal("https://huggingface.co/fixture/curated/resolve/main/fixture.safetensors",
            Variant(false, "fixture/curated", null, "fixture.safetensors").DownloadUrl);
}
