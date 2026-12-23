using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Automation;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AutomationGamingScheduleTests
{
    [Theory]
    [InlineData("already-gaming")]
    [InlineData("gaming-at-dispatch")]
    [InlineData("gaming-pulse")]
    [InlineData("universal-stop")]
    public async Task Due_timer_does_not_consume_its_slot_until_the_next_authorized_tick(string intervention)
    {
        string work = Path.Combine(Path.GetTempPath(), "parux-schedule-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var automations = new AutomationStore(work);
            var tasks = new TaskStore(work);
            bool playing = intervention == "already-gaming";
            bool transitionPending = intervention is "gaming-at-dispatch" or "gaming-pulse";
            int admissionReads = 0;
            using var gaming = new CancellationTokenSource();
            CancellationToken currentGaming = gaming.Token;
            var engine = new AutomationEngine(automations, tasks, new ModelDownloadService(),
                new ComponentInventoryService(new RuntimeManagerService(new LocalAiProcessManager())),
                () =>
                {
                    if (transitionPending && ++admissionReads == 4)
                    {
                        transitionPending = false;
                        gaming.Cancel();
                        playing = intervention == "gaming-at-dispatch";
                        if (!playing) currentGaming = default; // Started and returned between admission observations.
                    }
                    return playing;
                },
                () => { CancellationToken captured = currentGaming; return () => captured.IsCancellationRequested; });
            engine.IsPaused = intervention == "universal-stop";

            AutomationDto due = automations.Create(new()
            {
                Name = "Scheduled local draft", TriggerType = AutomationTriggerType.Schedule,
                TriggerConfigJson = "{\"intervalSeconds\":3600}", ActionType = AutomationActionType.CreateAgentTask,
                ActionConfigJson = "{\"goalTemplate\":\"Draft a short local note\",\"role\":\"documentation\"}"
            });
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(work, "automations.db"), Pooling = false
            }.ToString()))
            {
                db.Open();
                using var update = db.CreateCommand();
                update.CommandText = "UPDATE automations SET created_utc = $created WHERE id = $id;";
                update.Parameters.AddWithValue("$created", DateTime.UtcNow.AddHours(-2).ToString("O"));
                update.Parameters.AddWithValue("$id", due.Id);
                Assert.Equal(1, update.ExecuteNonQuery());
            }

            await engine.RunTickAsync(default);
            Assert.Empty(tasks.List());
            Assert.Null(automations.Get(due.Id)!.LastTriggeredUtc);
            Assert.Empty(automations.ListRuns(due.Id, 10));

            playing = false;
            currentGaming = default;
            engine.IsPaused = false;
            await engine.RunTickAsync(default);
            await engine.RunTickAsync(default);

            AgentTaskDto task = Assert.Single(tasks.List());
            Assert.Equal(AgentTaskStatus.Queued, task.Status); // No scheduler/worker or actual model is invoked.
            Assert.Equal("Draft a short local note", task.Goal);
            Assert.Equal(task.Id, automations.Get(due.Id)!.LastCreatedTaskId);
            Assert.NotNull(automations.Get(due.Id)!.LastTriggeredUtc);
            Assert.Single(automations.ListRuns(due.Id, 10));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }
}
