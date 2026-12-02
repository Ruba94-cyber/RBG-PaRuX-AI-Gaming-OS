using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ArtifactWorkspace;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.EvalLab;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkspaceLiteralSqlitePathTests
{
    [Theory]
    [InlineData("artifacts")]
    [InlineData("eval")]
    [InlineData("context")]
    public void Live_store_and_backup_keep_ordinary_punctuation_in_literal_paths(string kind)
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-workspace-paths-" + Guid.NewGuid().ToString("N"));
        string liveDirectory = Path.Combine(root, "Workspace; édition Ω");
        string backupDirectory = Path.Combine(root, "Snapshots; 夜");
        string backupPath = Path.Combine(backupDirectory, "Archive; résumé.db");
        string? databasePath = null;
        const string label = "PaRuX fixture snapshot";
        Directory.CreateDirectory(liveDirectory);
        Directory.CreateDirectory(backupDirectory);
        try
        {
            string id, verifySnapshot;
            Action<string> backup;
            switch (kind)
            {
                case "artifacts":
                    databasePath = Path.Combine(liveDirectory, "artifacts.db");
                    var artifactStore = new ArtifactStore(liveDirectory);
                    id = artifactStore.Create(new CreateArtifactRequest
                    {
                        ArtifactType = "document", Title = label, ContentRef = "inert fixture reference"
                    }).Id;
                    Assert.Equal(label, new ArtifactStore(liveDirectory).Get(id)!.Title);
                    verifySnapshot = "SELECT title FROM artifacts WHERE id = $id;";
                    backup = artifactStore.BackupDatabaseTo;
                    break;
                case "eval":
                    databasePath = Path.Combine(liveDirectory, "eval.db");
                    var evalStore = new EvalStore(liveDirectory);
                    id = evalStore.CreateDataset(new CreateEvalDatasetRequest { Name = label }).Id;
                    Assert.Equal(label, new EvalStore(liveDirectory).GetDataset(id)!.Name);
                    verifySnapshot = "SELECT name FROM eval_datasets WHERE id = $id;";
                    backup = evalStore.BackupDatabaseTo;
                    break;
                case "context":
                    databasePath = Path.Combine(liveDirectory, "context-graph.db");
                    var contextGraphStore = new ContextGraphStore(liveDirectory);
                    id = contextGraphStore.CreateEntity(new CreateContextEntityRequest
                    {
                        EntityType = "project", Name = label
                    }).Id;
                    Assert.Equal(label, new ContextGraphStore(liveDirectory).GetEntity(id)!.Name);
                    verifySnapshot = "SELECT name FROM context_entities WHERE id = $id;";
                    backup = contextGraphStore.BackupDatabaseTo;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }

            Assert.True(File.Exists(databasePath));
            backup(backupPath);
            Assert.True(File.Exists(backupPath));

            using var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backupPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ConnectionString);
            snapshot.Open();
            using var command = snapshot.CreateCommand();
            command.CommandText = verifySnapshot;
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(label, command.ExecuteScalar());
        }
        finally
        {
            if (databasePath is not null) SqlitePoolIsolation.ClearDatabasePools(databasePath);
            Directory.Delete(root, recursive: true);
        }
    }
}
