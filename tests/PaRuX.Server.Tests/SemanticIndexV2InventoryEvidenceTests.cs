using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexV2InventoryEvidenceTests
{
    private sealed class UnixPermissionFactAttribute : FactAttribute
    {
        public UnixPermissionFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires Linux filesystem permission denial; Windows ACL acceptance is separate.";
        }
    }

    [Theory]
    [InlineData("growth")]
    [InlineData("same-length-change")]
    [InlineData("cancellation")]
    public void Interrupted_fingerprint_preserves_published_index(string interruption)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-fingerprint-");
        try
        {
            DirectoryInfo repo = temp.CreateSubdirectory("repo");
            DirectoryInfo state = temp.CreateSubdirectory("state");
            string path = Path.Combine(repo.FullName, "target.cs");
            const string original = "public class Original {}";
            const string updated = "public class Updated {}";
            File.WriteAllText(path, original);

            var graph = new ContextGraphStore(state.FullName);
            var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
                new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
            int publishes = 0;
            var service = new SemanticIndexV2Service(state.FullName, index) { BeforePublishForTests = () => publishes++ };
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo.FullName });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"] };
            var initial = Assert.Single(service.Sync(request).Repositories);
            var originalSymbol = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Original");

            File.WriteAllText(path, updated + new string(' ', 128 * 1024));
            using var cancellation = new CancellationTokenSource();
            int chunks = 0;
            publishes = 0;
            service.BeforeFingerprintOpenForTests = () =>
            {
                if (interruption == "growth")
                {
                    using var stream = File.OpenWrite(path);
                    stream.SetLength(SemanticIndexV2Service.MaximumIndexedFileBytes + 1);
                }
                else if (interruption == "same-length-change")
                {
                    File.SetLastWriteTimeUtc(path, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                }
            };
            service.AfterFingerprintChunkForTests = () =>
            {
                chunks++;
                if (interruption == "cancellation") cancellation.Cancel();
            };

            if (interruption == "cancellation")
                Assert.ThrowsAny<OperationCanceledException>(() => service.Sync(request, cancellationToken: cancellation.Token));
            else
                Assert.Equal("Repository scan was incomplete. Its previous index was kept.",
                    Assert.Throws<IOException>(() => service.Sync(request)).Message);
            Assert.Equal(interruption == "cancellation" ? 1 : 0, chunks);
            Assert.Equal(0, publishes);
            Assert.Equal(initial.SyncedUtc, Assert.Single(service.ListRepositories()).LastSyncedUtc);
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == originalSymbol.Id);
            Assert.DoesNotContain(graph.ListEntities("symbol"), row => row.Name == "Updated");

            service.BeforeFingerprintOpenForTests = null;
            service.AfterFingerprintChunkForTests = null;
            File.WriteAllText(path, updated);
            var settled = Assert.Single(service.Sync(request).Repositories);
            Assert.Equal(1, settled.ChangedFiles);
            Assert.False(settled.FullRebuild);
            Assert.Contains(graph.ListEntities("symbol"), row => row.Name == "Updated");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(recursive: true); }
    }

    [UnixPermissionFact]
    public void Unreadable_subtree_is_not_removal_evidence_and_a_complete_retry_can_remove_files()
    {
        // This fixture uses real POSIX permissions. Native NTFS ACL acceptance is separate.
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-inventory-");
        try
        {
            DirectoryInfo repo = temp.CreateSubdirectory("repo");
            DirectoryInfo state = temp.CreateSubdirectory("state");
            DirectoryInfo child = repo.CreateSubdirectory("subtree");
            string targetPath = Path.Combine(child.FullName, "target.js");
            File.WriteAllText(targetPath, "export function IndexedTarget() {}");
            File.WriteAllText(Path.Combine(child.FullName, "worker.rb"), "class IndexedWorker\nend\n");
            File.WriteAllText(Path.Combine(repo.FullName, "from.mjs"),
                "import { IndexedTarget } from './subtree/target.js';\nexport function Caller() {}");

            var graph = new ContextGraphStore(state.FullName);
            var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
                new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
            int publishes = 0;
            var service = new SemanticIndexV2Service(state.FullName, index) { BeforePublishForTests = () => publishes++ };
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = repo.FullName });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"] };
            var initial = Assert.Single(service.Sync(request).Repositories);
            Assert.Equal(3, initial.IndexedFiles);
            publishes = 0;
            var importer = Assert.Single(graph.ListEntities("file"), row => row.Name == "from.mjs");
            var target = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "IndexedTarget");
            var worker = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "IndexedWorker");
            var edge = Assert.Single(graph.GetNeighborhood(importer.Id)!.OutgoingRelations, row => row.RelationType == "DEPENDS_ON");

            UnixFileMode original = File.GetUnixFileMode(child.FullName);
            try
            {
                File.SetUnixFileMode(child.FullName, UnixFileMode.None);
                Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(child.FullName));
                IOException refused = Assert.Throws<IOException>(() => service.Sync(request));
                Assert.Equal("Repository scan was incomplete. Its previous index was kept.", refused.Message);
            }
            finally { File.SetUnixFileMode(child.FullName, original); }

            Assert.Equal(0, publishes);
            Assert.Equal(initial.SyncedUtc, Assert.Single(service.ListRepositories()).LastSyncedUtc);
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == target.Id);
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == worker.Id);
            Assert.Contains(graph.GetNeighborhood(importer.Id)!.OutgoingRelations, row => row.Id == edge.Id);
            var settled = Assert.Single(service.Sync(request).Repositories);
            Assert.Equal(0, settled.AddedFiles + settled.ChangedFiles + settled.RemovedFiles);
            Assert.Equal(3, settled.IndexedFiles);

            File.Delete(targetPath);
            var removed = Assert.Single(service.Sync(request).Repositories);
            Assert.Equal(1, removed.RemovedFiles);
            Assert.DoesNotContain(graph.ListEntities("symbol"), row => row.Id == target.Id);
            Assert.DoesNotContain(graph.GetNeighborhood(importer.Id)!.OutgoingRelations, row => row.Id == edge.Id);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(recursive: true); }
    }
}
