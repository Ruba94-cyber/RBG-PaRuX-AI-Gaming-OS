using PaRuX.Contracts;
using PaRuX.Server.ArtifactWorkspace;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Backup must release only its own destination handle. The store used to call SqliteConnection.ClearAllPools(), which also
/// invalidated pools belonging to unrelated databases in the same process. These tests pin the scoped behaviour: the backup
/// file is released (deletable straight after the backup) and a second, unrelated store keeps working through it.
/// </summary>
public sealed class ArtifactStoreBackupPoolScopeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-artifact-pool-scope-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Backup_releases_its_destination_so_the_copy_can_be_deleted_immediately()
    {
        var store = new ArtifactStore(Path.Combine(_root, "source"));
        ArtifactDto artifact = store.Create(new CreateArtifactRequest { ArtifactType = "report", Title = "Scoped backup", ContentRef = "v1.md" });

        string backupPath = Path.Combine(_root, "backup-copy.db");
        store.BackupDatabaseTo(backupPath);
        Assert.True(File.Exists(backupPath));

        // A lingering pooled handle on the destination would make this delete fail on Windows.
        File.Delete(backupPath);
        Assert.False(File.Exists(backupPath));

        // The source store is untouched by the backup and still serves its data.
        Assert.Single(store.ListVersions(artifact.Id));
    }

    [Fact]
    public void Backup_does_not_disturb_an_unrelated_store_in_the_same_process()
    {
        var source = new ArtifactStore(Path.Combine(_root, "source"));
        var unrelated = new ArtifactStore(Path.Combine(_root, "unrelated"));
        ArtifactDto other = unrelated.Create(new CreateArtifactRequest { ArtifactType = "report", Title = "Unrelated", ContentRef = "u1.md" });
        source.Create(new CreateArtifactRequest { ArtifactType = "report", Title = "Source", ContentRef = "s1.md" });

        source.BackupDatabaseTo(Path.Combine(_root, "backup-copy.db"));

        // Writes to the unrelated database still succeed after another store's backup ran.
        ArtifactDto added = unrelated.Create(new CreateArtifactRequest { ArtifactType = "report", Title = "After backup", ContentRef = "u2.md" });
        Assert.NotEqual(other.Id, added.Id);
        Assert.Single(unrelated.ListVersions(other.Id));
        Assert.Single(unrelated.ListVersions(added.Id));
    }
}
