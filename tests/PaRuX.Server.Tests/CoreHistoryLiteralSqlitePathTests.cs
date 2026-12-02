using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.AutoLab;
using PaRuX.Server.Autopilot;
using PaRuX.Server.CapabilityProfiler;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CoreHistoryLiteralSqlitePathTests
{
    [Theory]
    [InlineData("model-benchmark", "model-benchmarks.db")]
    [InlineData("autolab", "autolab.db")]
    [InlineData("capability-profiler", "capability-profiles.db")]
    [InlineData("autopilot", "autopilot.db")]
    [InlineData("goal-mode", "goal-mode-v2.db")]
    [InlineData("workflow", "workflows.db")]
    public void Live_history_and_supported_backups_use_literal_paths(string kind, string fileName)
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-history-paths-" + Guid.NewGuid().ToString("N"));
        string liveDirectory = Path.Combine(root, "History; édition Ω");
        string backupDirectory = Path.Combine(root, "Snapshots; 夜");
        string liveDatabase = Path.Combine(liveDirectory, fileName);
        string backupDatabase = Path.Combine(backupDirectory, "Archive; résumé.db");
        string modelLabel = Path.Combine(root, "inert-model-path.gguf");
        const string label = "PaRuX storage fixture";
        Directory.CreateDirectory(liveDirectory);
        Directory.CreateDirectory(backupDirectory);
        try
        {
            // Call only storage classes: no schedulers, inference, model files or workflow execution.
            string id;
            string lookup;
            Action<string>? backup;
            switch (kind)
            {
                case "model-benchmark":
                    var benchmarkStore = new ModelBenchmarkStore(liveDirectory);
                    id = benchmarkStore.Create(modelLabel, label, automatic: false).Id;
                    Assert.Equal(label, new ModelBenchmarkStore(liveDirectory).Get(id)!.Label);
                    lookup = "SELECT label FROM benchmark_runs WHERE id = $id;";
                    backup = benchmarkStore.BackupDatabaseTo;
                    break;
                case "autolab":
                    var labStore = new AutoLabStore(liveDirectory);
                    id = labStore.Create(new ExperimentDto
                    {
                        Id = "fixture-experiment", Name = label, DatasetId = "fixture-dataset", EvalRunId = "fixture-run",
                        ModelProfile = "STANDARD", ModelPath = modelLabel, CreatedUtc = DateTime.UtcNow
                    }).Id;
                    Assert.Equal(label, new AutoLabStore(liveDirectory).Get(id)!.Name);
                    lookup = "SELECT name FROM autolab_experiments WHERE id = $id;";
                    backup = labStore.BackupDatabaseTo;
                    break;
                case "capability-profiler":
                    var profileStore = new CapabilityProfilerStore(liveDirectory);
                    id = profileStore.CreateRun(new CapabilityProfileRunDto
                    {
                        Id = "fixture-profile", ModelPath = modelLabel, Role = label,
                        Status = CapabilityProfileRunStatus.Completed, StartedUtc = DateTime.UtcNow
                    }).Id;
                    Assert.Equal(label, new CapabilityProfilerStore(liveDirectory).GetRun(id)!.Role);
                    lookup = "SELECT role FROM profile_runs WHERE id = $id;";
                    backup = profileStore.BackupDatabaseTo;
                    break;
                case "autopilot":
                    var autopilotStore = new AutopilotStore(liveDirectory);
                    id = autopilotStore.Create(label, "supervised", "fixture-project", [], "completed").Id;
                    Assert.Equal(label, new AutopilotStore(liveDirectory).Get(id)!.Goal);
                    lookup = "SELECT goal FROM autopilot_runs WHERE id = $id;";
                    backup = autopilotStore.BackupDatabaseTo;
                    break;
                case "goal-mode":
                    var goalStore = new GoalModeV2Store(liveDirectory);
                    id = goalStore.Create(new CreateGoalSpecificationRequest
                    {
                        Goal = label, AcceptanceCriteria = ["Fixture criterion"]
                    }).GoalId;
                    Assert.Equal(label, new GoalModeV2Store(liveDirectory).Get(id)!.Goal);
                    lookup = "SELECT goal FROM goal_spec_versions WHERE goal_id = $id AND version = 1;";
                    backup = null; // GoalModeV2Store has no separate backup method.
                    break;
                case "workflow":
                    var workflowStore = new WorkflowStore(liveDirectory);
                    id = workflowStore.Create(new CreateWorkflowRequest { Name = label, Steps = [] }).Id;
                    Assert.Equal(label, new WorkflowStore(liveDirectory).Get(id)!.Name);
                    lookup = "SELECT name FROM workflows WHERE id = $id;";
                    backup = workflowStore.BackupDatabaseTo;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }

            Assert.True(File.Exists(liveDatabase));
            string readDatabase = liveDatabase;
            if (backup is not null)
            {
                backup(backupDatabase);
                Assert.True(File.Exists(backupDatabase));
                readDatabase = backupDatabase;
            }

            using var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = readDatabase, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ConnectionString);
            snapshot.Open();
            using var command = snapshot.CreateCommand();
            command.CommandText = lookup;
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(label, command.ExecuteScalar());
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(liveDatabase);
            Directory.Delete(root, recursive: true);
        }
    }
}
