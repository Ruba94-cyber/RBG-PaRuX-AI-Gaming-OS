using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelStorageLiteralPathTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-storage-path-" + Guid.NewGuid().ToString("N"));
    private string State => Path.Combine(_root, "état; modèles");
    private string Snapshot(string name) => Path.Combine(_root, name + "; archive.db");

    [Fact]
    public void Engine_evidence_snapshots_preserve_literal_paths_and_failed_validation_preserves_the_store()
    {
        var store = new EngineRaceEvidenceStore(State);
        EngineRaceEvidenceDto before = SaveRace(store, "offline fixture");
        string snapshot = Snapshot("engine");
        store.BackupDatabaseTo(snapshot);
        EngineRaceEvidenceDto later = SaveRace(store, "later fixture");

        string unrelated = Snapshot("unrelated");
        using (var database = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(unrelated, pooling: false)))
        {
            database.Open();
            using SqliteCommand command = database.CreateCommand();
            command.CommandText = "CREATE TABLE unrelated(value TEXT);";
            command.ExecuteNonQuery();
        }

        Assert.Throws<SqliteException>(() => store.ReplaceDatabaseFile(unrelated));
        Assert.Equal(2, store.List().Count);
        Assert.Contains(store.List(), r => r.Id == later.Id);
        Assert.Empty(Directory.GetFiles(State, "*.restore-*"));
        store.ReplaceDatabaseFile(snapshot);
        Assert.Equal(before.Id, Assert.Single(new EngineRaceEvidenceStore(State).List()).Id);
        Assert.True(File.Exists(snapshot));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void Local_ledger_reopens_and_adapter_and_skill_backups_land_at_literal_names()
    {
        var ledger = new VirtualContextLedgerStore(State);
        var item = ledger.Append(new AppendVirtualContextLedgerRequest
        {
            Scope = "conversation", ScopeId = "path-fixture", Kind = VirtualContextLedgerKind.Note,
            Text = "Saved in this exact directory.", Source = "fixture"
        });
        Assert.Equal(item.Id, new VirtualContextLedgerStore(State).Get(item.Id)?.Id);

        var adapters = new AdapterStore(State);
        var skills = new SkillRegistryService(State);
        string adapterBackup = Snapshot("adapters");
        string skillBackup = Snapshot("skills");
        adapters.BackupDatabaseTo(adapterBackup);
        skills.BackupDatabaseTo(skillBackup);

        Assert.True(File.Exists(adapterBackup));
        Assert.True(File.Exists(skillBackup));
        foreach (string file in new[] { "virtual-context-v2.db", "adapters.db", "skills.db" })
            Assert.True(File.Exists(Path.Combine(State, file)));
    }

    private static EngineRaceEvidenceDto SaveRace(EngineRaceEvidenceStore store, string reason) =>
        store.RecordMedia(new MediaEngineRaceResult
        {
            Status = "completed", WinnerEngineId = "fixture",
            SelectionReason = reason,
            Measurements = [new MediaEngineRaceMeasurement { EngineId = "fixture", Success = true }]
        });

    public void Dispose()
    {
        foreach (string name in new[] { "virtual-context-v2.db", "adapters.db", "skills.db", "engine-race-evidence.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, name));
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
