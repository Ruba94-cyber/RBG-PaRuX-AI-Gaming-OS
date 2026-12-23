using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyRepoIndexInventoryTests
{
    [Fact]
    public void Complete_legacy_rescan_updates_symbols_and_removes_confirmed_old_edges()
    {
        WithGraph((root, path, index, graph) =>
        {
            File.Delete(path);
            File.WriteAllText(Path.Combine(root, "independent.js"), "export function afterRefresh() { return 7; }");
            Assert.Equal(2, index.IndexRepository(root).FilesIndexed);
            var current = graph.ExportSnapshot();
            Assert.Contains(current.Entities, entity => entity.Name == "afterRefresh");
            Assert.DoesNotContain(current.Entities, entity => entity.Name == "priorIndexTarget");
            Assert.DoesNotContain(current.Relations, relation => relation.RelationType == "DEPENDS_ON");
        });
    }

    private sealed class UnixPermissionFactAttribute : FactAttribute
    {
        public UnixPermissionFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Requires Linux filesystem permission denial; Windows ACL acceptance is separate.";
        }
    }

    [UnixPermissionFact]
    public void Incomplete_legacy_rescan_keeps_the_old_graph_and_retry_can_remove_confirmed_absence()
    {
        // This fixture uses real directory permissions, not data from a real repository.
        WithGraph((root, path, index, graph) =>
        {
            string child = Path.GetDirectoryName(path)!;
            UnixFileMode mode = File.GetUnixFileMode(child);
            var prior = graph.ExportSnapshot();
            File.WriteAllText(Path.Combine(root, "independent.js"), "export function notYetIndexed() { return 7; }");
            try
            {
                File.SetUnixFileMode(child, UnixFileMode.None);
                Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(child));
                var error = Assert.Throws<RepoIndexService.IncompleteLegacyRepoInventoryException>(() => index.IndexRepository(root));
                Assert.Equal("Repository scan was incomplete. Its previous index was kept.", error.Message);
                Assert.DoesNotContain(root, error.Message);
                var after = graph.ExportSnapshot();
                Assert.Equal(prior.Entities.Select(entity => entity.Id).Order(), after.Entities.Select(entity => entity.Id).Order());
                Assert.Equal(prior.Relations.Select(EdgeIdentity).Order(), after.Relations.Select(EdgeIdentity).Order());
                Assert.DoesNotContain(after.Entities, entity => entity.Name == "notYetIndexed");
            }
            finally { File.SetUnixFileMode(child, mode); }

            File.Delete(path);
            Assert.Equal(2, index.IndexRepository(root).FilesIndexed);
            var recovered = graph.ExportSnapshot();
            Assert.Contains(recovered.Entities, entity => entity.Name == "notYetIndexed");
            Assert.DoesNotContain(recovered.Entities, entity => entity.Name == "priorIndexTarget");
            Assert.DoesNotContain(recovered.Relations, relation => relation.RelationType == "DEPENDS_ON");
        });
    }

    private static (string From, string To, string Type) EdgeIdentity(ContextRelationDto edge) =>
        (edge.FromEntityId, edge.ToEntityId, edge.RelationType);

    private static void WithGraph(Action<string, string, RepoIndexService, ContextGraphStore> check)
    {
        var temp = Directory.CreateTempSubdirectory("parux-legacy-inventory-");
        try
        {
            // Deliberately use an unattested synthetic worktree: production Git admission
            // refuses it before any subprocess can start.
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            string child = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
            string target = Path.Combine(child, "target.js");
            File.WriteAllText(target, "export function priorIndexTarget() { return 1; }");
            File.WriteAllText(Path.Combine(root, "caller.js"), "import { priorIndexTarget } from './nested/target.js';\nexport function priorIndexCaller() { return priorIndexTarget(); }");
            var graph = new ContextGraphStore(Path.Combine(temp.FullName, "db"));
            var index = new RepoIndexService(graph);
            Assert.Equal(2, index.IndexRepository(root).FilesIndexed);
            var prior = graph.ExportSnapshot();
            Assert.Contains(prior.Entities, entity => entity.Name == "priorIndexTarget");
            Assert.Contains(prior.Relations, relation => relation.RelationType == "DEPENDS_ON");
            check(root, target, index, graph);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
