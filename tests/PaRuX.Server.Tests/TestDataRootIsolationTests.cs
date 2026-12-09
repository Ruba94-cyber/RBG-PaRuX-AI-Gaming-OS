using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TestDataRootIsolationTests
{
    [Fact]
    public void Normal_exit_cleanup_removes_only_the_exact_owned_root()
    {
        using var sandbox = new Fixture();
        string owned = sandbox.Create("owned");
        string unrelated = sandbox.Create("parux-old-checkout");
        string product = sandbox.Create("parux-avatar-job");
        string token = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(owned, ".parux-test-root"), token);
        Directory.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-2));
        Directory.SetLastWriteTimeUtc(product, DateTime.UtcNow.AddDays(-2));

        TestDataRootIsolation.CleanupOwnedDirectory(owned, token);

        Assert.False(Directory.Exists(owned));
        Assert.True(File.Exists(Path.Combine(unrelated, "fixture.txt")));
        Assert.True(File.Exists(Path.Combine(product, "fixture.txt")));
    }

    [Fact]
    public void Missing_mismatched_and_overlong_ownership_receipts_preserve_data()
    {
        using var sandbox = new Fixture();
        string directory = sandbox.Create("parux-suite-test");
        string marker = Path.Combine(directory, ".parux-test-root");
        string token = Guid.NewGuid().ToString("N");
        TestDataRootIsolation.CleanupOwnedDirectory(directory, token);
        Assert.True(File.Exists(Path.Combine(directory, "fixture.txt")));

        File.WriteAllText(marker, Guid.NewGuid().ToString("N"));
        TestDataRootIsolation.CleanupOwnedDirectory(directory, token);
        Assert.True(File.Exists(Path.Combine(directory, "fixture.txt")));

        File.WriteAllText(marker, token + "\n");
        TestDataRootIsolation.CleanupOwnedDirectory(directory, token);
        Assert.True(File.Exists(Path.Combine(directory, "fixture.txt")));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("cleanup-probe-");

        internal string Create(string name)
        {
            string path = Directory.CreateDirectory(Path.Combine(_root.FullName, name)).FullName;
            File.WriteAllText(Path.Combine(path, "fixture.txt"), "fixture");
            return path;
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
