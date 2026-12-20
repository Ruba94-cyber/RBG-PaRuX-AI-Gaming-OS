using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JvmTopologyReadPathTests
{
    [Theory]
    [InlineData(FileAttributes.Offline)]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Device)]
    [InlineData((FileAttributes)0x00040000)] // RECALL_ON_OPEN without Offline.
    [InlineData((FileAttributes)0x00400000)] // RECALL_ON_DATA_ACCESS without Offline.
    public void Refused_ancestor_ends_metadata_walk_before_repository_or_file(FileAttributes unavailable)
    {
        string ancestor = Path.Combine(Path.GetTempPath(), "fixture-outer");
        string repo = Path.Combine(ancestor, "fixture-root");
        var inspected = new List<string>();
        FileAttributes Observed(string path)
        {
            inspected.Add(path);
            if (path == ancestor) return FileAttributes.Directory | unavailable;
            if (path.StartsWith(repo, StringComparison.Ordinal)) throw new InvalidOperationException("Inspected through refused ancestor.");
            return FileAttributes.Directory;
        }

        Assert.False(RepoIndexService.IsOrdinaryRepositoryPath(repo, "src/Types.kt", default, Observed));
        Assert.Equal(ancestor, inspected.Last());
        Assert.DoesNotContain(repo, inspected);
    }

    [Theory]
    [InlineData(FileAttributes.Offline)]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Device)]
    [InlineData(FileAttributes.Directory)]
    [InlineData((FileAttributes)0x00040000)]
    [InlineData((FileAttributes)0x00400000)]
    public void Refuses_leaf_even_when_all_directory_metadata_is_normal(FileAttributes unavailable)
    {
        string repo = Path.Combine(Path.GetTempPath(), "fixture-root");
        string leaf = Path.Combine(repo, "src", "Types.kt");
        var inspected = new List<string>();
        FileAttributes Observed(string path)
        {
            inspected.Add(path);
            return path == leaf ? unavailable : FileAttributes.Directory;
        }

        Assert.False(RepoIndexService.IsOrdinaryRepositoryPath(repo, "src/Types.kt", default, Observed));
        Assert.Equal(leaf, inspected.Last());
        Assert.True(inspected.IndexOf(repo) < inspected.IndexOf(Path.GetDirectoryName(leaf)!));
    }

    [Fact]
    public void Accepts_an_ordinary_local_file_but_never_inspects_a_traversal_or_cancelled_path()
    {
        string repo = Path.Combine(Path.GetTempPath(), "fixture-root");
        string leaf = Path.Combine(repo, "src", "Types.java");
        var inspected = new List<string>();
        FileAttributes Observed(string path)
        {
            inspected.Add(path);
            return path == leaf ? FileAttributes.Archive : FileAttributes.Directory;
        }

        Assert.True(RepoIndexService.IsOrdinaryRepositoryPath(repo, "src/Types.java", default, Observed));
        Assert.Equal(leaf, inspected.Last());
        inspected.Clear();
        Assert.False(RepoIndexService.IsOrdinaryRepositoryPath(repo, "../Types.java", default, Observed));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RepoIndexService.IsOrdinaryRepositoryPath(repo, "src/Types.java", cancelled.Token, Observed));
        Assert.Empty(inspected);
    }
}
