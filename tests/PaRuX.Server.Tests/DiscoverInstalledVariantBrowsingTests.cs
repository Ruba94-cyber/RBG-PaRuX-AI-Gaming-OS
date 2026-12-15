using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverInstalledVariantBrowsingTests
{
    [Fact]
    public void Same_repository_quant_and_title_keep_two_exact_local_chat_files_browsable()
    {
        DiscoverEntry first = Installed("previous", DiscoverFit.FitsGpu);
        DiscoverEntry second = Installed("current", DiscoverFit.FitsGpu);
        DiscoverEntry catalogue = Catalogue();
        var entries = Assert.Single(ModelDiscoverPolicy.Group([first, second, catalogue], DiscoverTask.Chat)).Entries;

        Assert.Equal(new[] { second.Id, first.Id }, entries.Select(e => e.Id));
        Assert.Same(second.LocalFile, entries[0].LocalFile);
        Assert.Same(first.LocalFile, entries[1].LocalFile);
        Assert.All(entries, entry => Assert.Equal(ModelDiscoverPolicy.CardAction.Use,
            ModelDiscoverPolicy.DescribeCard(entry, null, false, null, false).Primary));
    }

    [Fact]
    public void Search_matches_a_visible_exact_filename_without_searching_the_folder()
    {
        DiscoverEntry first = Installed("previous", DiscoverFit.FitsGpu);
        DiscoverEntry second = Installed("current", DiscoverFit.FitsGpu);

        Assert.Same(first, Assert.Single(ModelDiscoverPolicy.Search([first, second], "common PREVIOUS.gguf")));
        Assert.Empty(ModelDiscoverPolicy.Search([first, second], "fixturefolder"));
    }

    [Fact]
    public void Repeated_projection_of_one_windows_filename_does_not_duplicate_the_local_card()
    {
        DiscoverEntry first = Installed("previous", DiscoverFit.FitsGpu);
        DiscoverEntry repeated = first with { LocalFile = first.LocalFile! with { FileName = "PREVIOUS.GGUF" } };

        Assert.Same(first, Assert.Single(Assert.Single(ModelDiscoverPolicy.Group([first, repeated])).Entries));
    }

    [Fact]
    public void No_exact_local_binding_keeps_the_existing_catalogue_representative()
    {
        DiscoverEntry curated = Catalogue();
        DiscoverEntry online = curated with { Id = "rec:other", Curated = false, Online = true };

        Assert.Same(curated, Assert.Single(Assert.Single(ModelDiscoverPolicy.Group([online, curated])).Entries));
        Assert.Empty(ModelDiscoverPolicy.Search([online], "previous.gguf"));
    }

    private static DiscoverEntry Catalogue() =>
        new("rec:common", "Common model", "", "org/common", DiscoverTask.Chat, true, 100, "Q4_K_M", "", 0,
            DiscoverFit.FitsGpu, null, false, false, false);

    private static DiscoverEntry Installed(string leaf, DiscoverFit fit) => Catalogue() with
    {
        Id = "local:" + leaf, SourceKind = "installed", Installed = true, Fit = fit,
        LocalFile = new DiscoverLocalFile(leaf + ".gguf", "fixturefolder/" + leaf + ".gguf", 100, DateTime.UnixEpoch)
    };
}
