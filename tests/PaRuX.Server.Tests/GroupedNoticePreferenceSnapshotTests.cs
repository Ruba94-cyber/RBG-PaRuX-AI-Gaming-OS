using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GroupedNoticePreferenceSnapshotTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-group-notice-test-").FullName;
    private static readonly DateTime Now = new(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"SchemaVersion":1}""")]
    [InlineData("""{"Rows":[]}""")]
    [InlineData("""{"SchemaVersion":1,"Rows":[null]}""")]
    [InlineData("""{"SchemaVersion":1,"Rows":[{"GroupKey":"org/alpha"}]}""")]
    [InlineData("""{"SchemaVersion":1,"Rows":[{"GroupKey":"org/alpha","Choice":"ignore"},{"GroupKey":"org/alpha","Choice":"evaluate"}]}""")]
    [InlineData("""{"SchemaVersion":1,"Rows":[{"GroupKey":"org/alpha","Choice":"ignore","Choice":"evaluate"}]}""")]
    public void Ambiguous_choices_cannot_resurface_grouped_notices(string invalid)
    {
        string path = Path.Combine(_root, "discovery-group-notices.json");
        File.WriteAllText(path, invalid);
        var catalog = Catalogue();
        Assert.Null(ModelDiscoveryGroupedNoticeBuilder.Build(catalog, false, Now, _root));
        Assert.Equal(invalid, File.ReadAllText(path));
        Assert.All(catalog.Candidates, candidate => Assert.True(candidate.NoticePending));
    }

    [Fact]
    public void An_occupied_preference_path_is_not_an_absent_store()
    {
        string path = Path.Combine(_root, "discovery-group-notices.json");
        Directory.CreateDirectory(path);
        var catalog = Catalogue();
        Assert.Null(ModelDiscoveryGroupedNoticeBuilder.Build(catalog, false, Now, _root));
        Assert.True(Directory.Exists(path));
        Assert.All(catalog.Candidates, candidate => Assert.True(candidate.NoticePending));
    }

    [Fact]
    public void Absent_store_and_valid_preferences_keep_their_distinct_meanings()
    {
        var catalog = Catalogue();
        var initial = Assert.IsType<ModelDiscoveryGroupedNotice>(
            ModelDiscoveryGroupedNoticeBuilder.Build(catalog, false, Now, _root));
        Assert.Equal(new[] { "org/alpha", "org/beta", "org/gamma" }, initial.Groups.Select(row => row.GroupKey));
        ModelDiscoveryGroupNoticeStore.Set("org/alpha", "ignore", null, _root);
        ModelDiscoveryGroupNoticeStore.Set("org/beta", "later", Now.AddMinutes(1), _root);
        ModelDiscoveryGroupNoticeStore.Set("org/gamma", "evaluate", null, _root);
        var current = Assert.IsType<ModelDiscoveryGroupedNotice>(
            ModelDiscoveryGroupedNoticeBuilder.Build(catalog, false, Now, _root));
        var ready = Assert.Single(current.Groups);
        Assert.Equal("org/gamma", ready.GroupKey);
        Assert.Equal("evaluate", ready.Choice);
        var later = Assert.IsType<ModelDiscoveryGroupedNotice>(
            ModelDiscoveryGroupedNoticeBuilder.Build(catalog, false, Now.AddMinutes(1), _root));
        Assert.Equal(new[] { "org/beta", "org/gamma" }, later.Groups.Select(row => row.GroupKey));
        Assert.Equal(Now.AddMinutes(1), later.Groups[0].LaterUntilUtc);
    }

    private static ModelDiscoveryCatalog Catalogue() => new()
    {
        Candidates = new[] { "alpha", "beta", "gamma" }.Select(name => new ModelDiscoveryCandidate
        {
            Key = name, RepoId = "org/" + name, Lifecycle = "Candidate", Disposition = "active",
            NoticePending = true, DeclaredSizeBytes = 42
        }).ToList()
    };

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
