using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.ArtifactWorkspace;
using PaRuX.Server.Orchestration;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>VerifierService PASS/FAIL/inconclusive/repair behavior against an isolated fake local
/// model and an injected Execution Profile. Tests never read or mutate the workstation's real
/// execution-profiles.json.</summary>
public sealed class VerifierServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "parux-verifier-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static ExecutionProfileStatus Profile(int verificationPasses = 1) => new()
    {
        ActiveQualityProfile = verificationPasses >= 3
            ? ExecutionQualityProfile.Overnight
            : verificationPasses == 2
                ? ExecutionQualityProfile.MaximumQuality
                : ExecutionQualityProfile.Balanced,
        Effective = new ModelExecutionProfile
        {
            ModelKey = "test-model",
            ToolObservationCharacters = 12_000,
            Budget = new ExecutionResourceBudget
            {
                MaxWallClockMinutes = 60,
                MaxToolSteps = 1_000,
                MaxDirectSubagents = 4,
                MaxDelegationDepth = 3,
                VerificationPasses = verificationPasses
            }
        }
    };

    private static VerifierService NewVerifier(
        TaskStore store,
        ILocalCompletionClient client,
        ArtifactStore artifacts,
        int verificationPasses = 1,
        VisualContextV2Store? visualSnapshots = null,
        Func<string, Guid, string, int?, bool>? verifyComputerUseAttestation = null) =>
        new(store, client, artifacts, _ => Profile(verificationPasses),
            visualSnapshots: visualSnapshots, verifyComputerUseAttestation: verifyComputerUseAttestation);

    private static AgentTaskDto CreateVerifyingTask(
        TaskStore store,
        string goal = "Plan the settings feature",
        string result = "Step 1, step 2.",
        string? executionModelKey = null)
    {
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = goal, Role = "planner" });
        string modelJson = executionModelKey == null ? string.Empty : ",\"executionModelKey\":\"" + executionModelKey + "\"";
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            ResultJson = "{\"response\":\"" + result + "\"" + modelJson + "}"
        });
        return store.Get(task.Id)!;
    }

    [Fact]
    public async Task A_review_does_not_consume_a_result_bound_to_a_different_computer_use_attempt()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Testa questa applicazione e verifica la sua interfaccia",
            Role = "computer-use"
        });
        Guid expected = Assert.IsType<Guid>(task.ComputerUseRunId);
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            ExpectedComputerUseRunId = expected,
            ResultJson = ComputerUseResultVerifierGateTests.AttestedFixture(Guid.NewGuid())
        }));

        await verifier.ReviewAsync(store.Get(task.Id)!, CancellationToken.None);

        Assert.Empty(client.Calls);
        var failed = Assert.IsType<AgentTaskDto>(store.Get(task.Id));
        Assert.Equal(expected, failed.ComputerUseRunId);
        Assert.Equal(AgentTaskStatus.Failed, failed.Status);
        Assert.Equal(0, failed.RepairAttemptsUsed);
        Assert.Contains("current run", failed.Error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AgentTaskStatus.Verifying)]
    [InlineData(AgentTaskStatus.Completed)]
    public async Task Historical_unbound_computer_use_remains_readable_but_cannot_be_newly_verified(string status)
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        var artifacts = new ArtifactStore(_tempDir);
        var verifier = NewVerifier(store, client, artifacts, verifyComputerUseAttestation: (_, _, _, _) =>
            throw new InvalidOperationException("A historical result has no run to authenticate."));
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Review an existing local observation",
            Role = "computer-use"
        });

        // Represents persisted history from before the run ID was introduced.
        const string archived = """{"response":"Historical local observation."}""";
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_tempDir, "orchestrator.db"),
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            using SqliteCommand update = connection.CreateCommand();
            update.CommandText = """
                UPDATE agent_tasks SET computer_use_run_id = NULL, status = $status, result_json = $result
                WHERE id = $id;
                """;
            update.Parameters.AddWithValue("$status", status);
            update.Parameters.AddWithValue("$result", archived);
            update.Parameters.AddWithValue("$id", task.Id);
            Assert.Equal(1, update.ExecuteNonQuery());
        }

        await verifier.ReviewAsync(store.Get(task.Id)!, CancellationToken.None);

        AgentTaskDto retained = Assert.IsType<AgentTaskDto>(store.Get(task.Id));
        Assert.Equal(archived, retained.ResultJson);
        Assert.Null(retained.ComputerUseRunId);
        Assert.Equal(0, retained.RepairAttemptsUsed);
        Assert.Empty(client.Calls);
        Assert.Empty(artifacts.List("agent-task-result"));
        if (status == AgentTaskStatus.Completed)
        {
            Assert.Equal(AgentTaskStatus.Completed, retained.Status);
            Assert.Null(retained.Error);
        }
        else
        {
            Assert.Equal(AgentTaskStatus.Failed, retained.Status);
            Assert.Contains("without a current run ID", retained.Error!, StringComparison.Ordinal);
        }
    }

    private sealed class DelayedVerifierReply : ILocalCompletionClient
    {
        internal readonly TaskCompletionSource<string> Submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<CompletionResult> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CompletionResult> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken)
        {
            Submitted.TrySetResult(userPrompt);
            return Reply.Task.WaitAsync(cancellationToken);
        }
    }

    [Theory]
    [InlineData("PASS - synthetic retained observation", false)]
    [InlineData("FAIL - synthetic retained observation", false)]
    [InlineData("unparseable synthetic observation", false)]
    [InlineData("PASS - synthetic retained observation", true)]
    public async Task A_late_computer_use_verdict_cannot_dispose_or_archive_another_retained_result(
        string verdict, bool providerFailure)
    {
        var store = new TaskStore(_tempDir);
        var artifacts = new ArtifactStore(_tempDir);
        var client = new DelayedVerifierReply();
        // This fixture isolates the concurrent snapshot fence. The real
        // cryptographic primitive is exercised with ephemeral keys below.
        var verifier = NewVerifier(store, client, artifacts, verifyComputerUseAttestation: (_, _, _, _) => true);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Testa questa applicazione e verifica la sua interfaccia",
            Role = "computer-use"
        });
        Guid run = Assert.IsType<Guid>(task.ComputerUseRunId);
        string first = ComputerUseResultVerifierGateTests.AttestedFixture(run);
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ExpectedComputerUseRunId = run, ResultJson = first
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task review = verifier.ReviewAsync(store.Get(task.Id)!, timeout.Token);
        string submitted = await client.Submitted.Task.WaitAsync(timeout.Token);
        string projection = Assert.IsType<string>(
            ComputerUseResultVerifierGate.Evaluate(task.Role, task.Goal, first, run).ReviewReceiptJson);
        Assert.Contains(projection, submitted, StringComparison.Ordinal);
        Assert.DoesNotContain("the model says PASS", submitted, StringComparison.Ordinal);
        Assert.DoesNotContain("guiRunAttestation", submitted, StringComparison.Ordinal);

        // Same authorized run, different retained evidence. Checking only the
        // run ID at disposition would still let the earlier verdict win.
        string replacement = first + " ";
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ExpectedComputerUseRunId = run, ResultJson = replacement
        }));
        client.Reply.SetResult(providerFailure ? CompletionResult.Failure("synthetic transport error") : CompletionResult.Ok(verdict));
        await review.WaitAsync(timeout.Token);

        AgentTaskDto current = Assert.IsType<AgentTaskDto>(store.Get(task.Id));
        Assert.Equal(AgentTaskStatus.Verifying, current.Status);
        Assert.Equal(replacement, current.ResultJson);
        Assert.Equal(run, current.ComputerUseRunId);
        Assert.Empty(artifacts.List("agent-task-result"));
    }

    [Theory]
    [InlineData("trusted", true)]
    [InlineData("wrong-key", false)]
    [InlineData("unsigned", false)]
    [InlineData("run-only-null", false)]
    [InlineData("run-only-omitted", false)]
    [InlineData("unsigned-action", false)]
    public async Task Current_computer_use_requires_an_independently_trusted_signature_before_model_review(string signerKind, bool admitted)
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        var artifacts = new ArtifactStore(_tempDir);
        client.EnqueueOk("PASS - synthetic independent goal review.");
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa unrelated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa trusted = ECDsa.Create();
        trusted.ImportSubjectPublicKeyInfo(signer.ExportSubjectPublicKeyInfo(), out _);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var verifiedCounts = new List<int?>();
        var profileKeys = new List<string?>();
        var verifier = new VerifierService(store, client, artifacts, key =>
        {
            profileKeys.Add(key);
            return Profile();
        }, verifyComputerUseAttestation: (id, run, body, count) =>
        {
            verifiedCounts.Add(count);
            return ComputerUseRunAttestation.VerifyAcceptedEnvelope(trusted, id, run, body, now, count);
        });
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Open Calculator.", Role = "computer-use" });
        Guid runId = Assert.IsType<Guid>(task.ComputerUseRunId);
        var trace = new ComputerUseGuiRunTrace();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        ComputerUseGuiRunReceipt receipt = trace.Build(false, false, true, false, false, false, 0, 1);
        ECDsa producer = signerKind == "wrong-key" ? unrelated : signer;
        var signature = signerKind == "unsigned" ? null : ComputerUseRunAttestation.Sign(producer, task.Id, runId, now, receipt);
        bool runOnly = signerKind.StartsWith("run-only", StringComparison.Ordinal);
        var actions = signature is null || runOnly ? null : ComputerUseRunAttestation.SignActions(producer, task.Id, signature, receipt);
        if (signerKind == "unsigned-action")
        {
            Assert.NotNull(actions);
            actions[0] = actions[0] with { Signature = Convert.ToBase64String(new byte[64]) };
        }
        var result = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new
            {
                response = "Synthetic observation only",
                executionModelKey = "sample-model",
                guiRunReceipt = receipt,
                guiRunAttestation = signature,
                guiActionAttestations = actions,
                goalReported = true,
                guiTestProofRequired = false,
                guiTestProofSatisfied = false,
                guiFinalReadbackVerified = false,
                uiAssertionsPassed = 0,
                stepsTaken = 1
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject();
        if (signerKind == "run-only-omitted") result.Remove("guiActionAttestations");
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ExpectedComputerUseRunId = runId, ResultJson = result.ToJsonString()
        }));

        AgentTaskDto retained = Assert.IsType<AgentTaskDto>(store.Get(task.Id));
        await verifier.ReviewAsync(retained, CancellationToken.None);

        if (signerKind == "unsigned" || runOnly) Assert.Empty(verifiedCounts);
        else Assert.Equal(1, Assert.Single(verifiedCounts));
        var reviewed = Assert.IsType<AgentTaskDto>(store.Get(task.Id));
        if (runOnly) Assert.Contains("no complete signed action dispatch set", reviewed.Error!, StringComparison.Ordinal);
        if (admitted)
        {
            string prompt = Assert.Single(client.Calls).UserPrompt;
            Assert.Contains(JsonSerializer.Serialize(receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web)), prompt);
            Assert.Contains("does not independently establish operating-system effects or goal completion", prompt);
            Assert.DoesNotContain("Synthetic observation only", prompt);
            Assert.DoesNotContain("sample-model", prompt);
            Assert.DoesNotContain(signature!.Signature, prompt);
            Assert.Null(Assert.Single(profileKeys));
            Assert.Equal(retained.ResultJson, reviewed.ResultJson);
            Assert.Equal(AgentTaskStatus.Completed, reviewed.Status);
        }
        else
        {
            Assert.Empty(client.Calls);
            Assert.Empty(profileKeys);
            Assert.Empty(artifacts.List("agent-task-result"));
            Assert.Equal(AgentTaskStatus.Failed, reviewed.Status);
            Assert.Equal(0, reviewed.RepairAttemptsUsed);
        }
    }

    [Fact]
    public void The_final_store_compare_rejects_replaced_result_and_nonverifying_status()
    {
        var store = new TaskStore(_tempDir);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Synthetic desktop evidence only",
            Role = "computer-use"
        });
        string evidence = "{\"response\":\"A\"}";
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ResultJson = evidence
        }));
        AgentTaskDto stale = store.Get(task.Id)!;
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ResultJson = evidence.ToLowerInvariant()
        }));
        var completed = new UpdateAgentTaskStatusRequest { Status = AgentTaskStatus.Completed, VerificationStatus = "pass" };
        Assert.False(store.UpdateStatus(task.Id, completed));
        Assert.False(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            VerificationStatus = "PASS"
        }));
        Assert.False(store.UpdateComputerUseReview(stale, completed));
        AgentTaskDto fresh = store.Get(task.Id)!;
        Assert.True(store.UpdateComputerUseReview(fresh, completed));
        Assert.False(store.UpdateComputerUseReview(fresh, completed));
    }

    [Fact]
    public async Task A_PASS_verdict_completes_the_task_and_records_the_verification_status()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - the plan directly addresses the goal.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = CreateVerifyingTask(store);
        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Completed, fetched.Status);
        Assert.Equal("pass", fetched.VerificationStatus);
        Assert.Equal(100, fetched.ProgressPercent);
    }

    [Fact]
    public async Task A_PASS_verdict_records_the_result_as_a_real_final_artifact()
    {
        var store = new TaskStore(_tempDir);
        var artifacts = new ArtifactStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - solid plan.");
        var verifier = NewVerifier(store, client, artifacts);

        AgentTaskDto task = CreateVerifyingTask(store, result: "Step 1, step 2.");
        await verifier.ReviewAsync(task, CancellationToken.None);

        ArtifactDto artifact = Assert.Single(artifacts.List("agent-task-result"));
        Assert.Equal("final", artifact.Status);
        Assert.Equal(task.Id, artifact.CreatedByTaskId);
        Assert.Equal("orchestrator:planner", artifact.Source);
        ArtifactVersionDto version = Assert.Single(artifacts.ListVersions(artifact.Id));
        Assert.Equal("Step 1, step 2.", version.ContentRef);
    }

    [Fact]
    public async Task An_unverified_coding_result_is_archived_without_a_verified_artifact_claim()
    {
        var store = new TaskStore(_tempDir);
        var artifacts = new ArtifactStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - the diff appears to address the goal.");
        var verifier = NewVerifier(store, client, artifacts);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Fix a coding issue", Role = "coding" });
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            ResultJson = JsonSerializer.Serialize(new
            {
                summary = "changed source",
                executedChecks = Array.Empty<object>(),
                verificationPending = false,
                browserPostconditionPending = false,
                verifiedByCommand = false,
                goalReported = true,
                checkpointSessionId = task.Id,
                verifiedWorkspaceFingerprint = new string('a', 64)
            })
        });
        task = store.Get(task.Id)!;

        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto completed = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Completed, completed.Status);
        Assert.Equal("unverified", completed.VerificationStatus);
        List<AgentTaskLogEntryDto> logs = store.GetLogs(task.Id);
        Assert.Contains(logs, entry => entry.Message.StartsWith("Recorded task result as artifact ", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, entry => entry.Message.StartsWith("Recorded verified result as artifact ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_FAIL_or_unparseable_verdict_never_creates_an_artifact()
    {
        var store = new TaskStore(_tempDir);
        var artifacts = new ArtifactStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("FAIL - off topic.");
        client.EnqueueOk("Not sure, looks okay I guess.");
        var verifier = NewVerifier(store, client, artifacts);

        AgentTaskDto failedTask = CreateVerifyingTask(store, goal: "Task A");
        await verifier.ReviewAsync(failedTask, CancellationToken.None);
        AgentTaskDto unparseableTask = CreateVerifyingTask(store, goal: "Task B");
        await verifier.ReviewAsync(unparseableTask, CancellationToken.None);

        Assert.Empty(artifacts.List("agent-task-result"));
    }

    [Fact]
    public async Task A_FAIL_verdict_fails_the_task_with_the_reason_as_the_error()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("FAIL - the result does not mention the goal at all.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = CreateVerifyingTask(store);
        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Failed, fetched.Status);
        Assert.Equal("fail", fetched.VerificationStatus);
        Assert.Contains("does not mention the goal", fetched.Error);
    }

    [Fact]
    public async Task A_provider_error_fails_the_task_with_verification_status_error()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueFailure("Could not reach the local model provider: connection refused");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = CreateVerifyingTask(store);
        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Failed, fetched.Status);
        Assert.Equal("error", fetched.VerificationStatus);
    }

    [Fact]
    public async Task A_client_that_throws_during_verification_still_fails_the_task_not_strands_it()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient
        {
            ThrowOnNextCall = new InvalidOperationException("simulated verifier crash")
        };
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = CreateVerifyingTask(store);
        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Failed, fetched.Status);
        Assert.Equal("error", fetched.VerificationStatus);
        Assert.Contains("simulated verifier crash", fetched.Error);
    }

    [Fact]
    public async Task An_unparseable_verdict_blocks_the_task_instead_of_defaulting_to_pass()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("I think this looks pretty good overall, nice work!");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = CreateVerifyingTask(store);
        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Blocked, fetched.Status);
        Assert.Equal("inconclusive", fetched.VerificationStatus);
    }

    [Fact]
    public async Task Two_required_verification_passes_must_both_PASS_before_completion()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - first independent review is satisfied.");
        client.EnqueueOk("PASS - second independent review is satisfied.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir), verificationPasses: 2);

        AgentTaskDto task = CreateVerifyingTask(store, executionModelKey: "model-from-worker");
        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Completed, fetched.Status);
        Assert.Equal("pass", fetched.VerificationStatus);
        Assert.Contains("2 passes", fetched.Stage);
    }

    [Fact]
    public async Task A_later_FAIL_in_multi_pass_verification_prevents_completion()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - first review passed.");
        client.EnqueueOk("FAIL - second review found missing evidence.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir), verificationPasses: 2);

        AgentTaskDto task = CreateVerifyingTask(store);
        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Failed, fetched.Status);
        Assert.Equal("fail", fetched.VerificationStatus);
        Assert.Contains("pass 2/2", fetched.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing evidence", fetched.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_FAIL_verdict_on_a_repair_eligible_task_restarts_it_instead_of_failing()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("FAIL - the plan is missing concrete steps.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Plan it", Role = "planner", MaxRepairAttempts = 2 });
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ResultJson = "{\"response\":\"vague plan\"}"
        });
        task = store.Get(task.Id)!;

        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Running, fetched.Status);
        Assert.Equal(1, fetched.RepairAttemptsUsed);
        Assert.Contains("missing concrete steps", fetched.RepairContext);
        Assert.Null(fetched.Error);
    }

    [Fact]
    public async Task A_FAIL_verdict_after_the_repair_budget_is_exhausted_fails_the_task_normally()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("FAIL - still missing steps.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Plan it", Role = "planner", MaxRepairAttempts = 1 });
        store.TryBeginRepair(task.Id, "first failure");
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ResultJson = "{\"response\":\"still vague\"}"
        });
        task = store.Get(task.Id)!;

        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Failed, fetched.Status);
        Assert.Equal("fail", fetched.VerificationStatus);
        Assert.Equal(1, fetched.RepairAttemptsUsed);
    }

    [Fact]
    public async Task A_FAIL_verdict_on_coding_task_enters_repair_now_that_desktop_worker_reclaims_running_tasks()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("FAIL - the change does not compile.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Fix the bug", Role = "coding", MaxRepairAttempts = 3
        });
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ResultJson = JsonSerializer.Serialize(new { response = "changed a file", verificationPending = false, browserPostconditionPending = false, verifiedByCommand = true, goalReported = true, checkpointSessionId = task.Id, verifiedWorkspaceFingerprint = new string('a', 64) })
        });
        task = store.Get(task.Id)!;

        await verifier.ReviewAsync(task, CancellationToken.None);

        AgentTaskDto fetched = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Running, fetched.Status);
        Assert.Equal(1, fetched.RepairAttemptsUsed);
        Assert.Contains("does not compile", fetched.RepairContext);
    }

    [Theory]
    [InlineData("{\"verificationPending\":true,\"verifiedByCommand\":false,\"goalReported\":true}", "require")]
    [InlineData("{\"verificationPending\":false,\"browserPostconditionPending\":false,\"verifiedByCommand\":true,\"goalReported\":true}", "checkpoint")]
    [InlineData("{\"response\":\"a plausible code diff\"}", "missing")]
    public async Task Server_never_asks_model_to_approve_a_coding_result_without_valid_test_metadata(
        string metadata, string expectedReason)
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient(); // no PASS is queued
        var artifacts = new ArtifactStore(_tempDir);
        var verifier = NewVerifier(store, client, artifacts);

        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Fix the bug", Role = "coding", MaxRepairAttempts = 0
        });
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ResultJson = metadata
        });

        await verifier.ReviewAsync(store.Get(task.Id)!, CancellationToken.None);

        AgentTaskDto after = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Failed, after.Status);
        Assert.Equal("fail", after.VerificationStatus);
        Assert.Contains("Coding verification evidence rejected", after.Error);
        Assert.Contains(expectedReason, after.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(artifacts.List("agent-task-result"));
    }

    [Fact]
    public async Task Server_can_verify_a_coding_result_with_explicit_nonpending_state()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - reviewed source diff and command result.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Inspect and repair the coding component", Role = "coding"
        });
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            ResultJson = JsonSerializer.Serialize(new { executedChecks = new[] { new { command = "dotnet build", exitCode = 0, scope = "." } }, verificationPending = false, browserPostconditionPending = false, verifiedByCommand = true, goalReported = true, checkpointSessionId = task.Id, verifiedWorkspaceFingerprint = new string('a', 64) })
        });

        await verifier.ReviewAsync(store.Get(task.Id)!, CancellationToken.None);
        AgentTaskDto after = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Completed, after.Status);
        Assert.Equal("pass", after.VerificationStatus);
    }

    private static string UiResult(string snapshotId) =>
        JsonSerializer.Serialize(new
        {
            response = "A visible application control was observed.",
            evidenceMode = "screen-plus-bounded-predecessors",
            uiaStatus = "winapp_not_configured",
            foregroundWindowStable = true,
            uiTreeMatchedCapture = false,
            visualSnapshotId = snapshotId
        });

    [Fact]
    public async Task UI_verification_requires_an_existing_task_owned_snapshot_before_model_PASS()
    {
        var store = new TaskStore(_tempDir);
        var visual = new VisualContextV2Store(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - reviewed persisted screenshot evidence.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir),
            visualSnapshots: visual);

        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Review a native application window", Role = "ui-verification",
            MaxRepairAttempts = 0
        });
        VisualSnapshotDto snapshot = visual.CreateSnapshot(new CreateVisualSnapshotRequest
        {
            Scope = "task", ScopeId = task.Id,
            Source = "ui-verification", FileName = "screen.png",
            MediaType = "image/png",
            Base64Data = Convert.ToBase64String(
                new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })
        });
        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            ResultJson = UiResult(snapshot.Id)
        });

        await verifier.ReviewAsync(store.Get(task.Id)!, CancellationToken.None);
        AgentTaskDto after = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Completed, after.Status);
        Assert.Equal("pass", after.VerificationStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Forged_or_other_task_screenshot_cannot_authorize_UI_verification(
        bool otherTaskSnapshot)
    {
        var store = new TaskStore(_tempDir);
        var visual = new VisualContextV2Store(_tempDir);
        var client = new FakeLocalCompletionClient(); // no verdict queued
        var artifacts = new ArtifactStore(_tempDir);
        var verifier = NewVerifier(store, client, artifacts,
            visualSnapshots: visual);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Verify the UI state", Role = "ui-verification",
            MaxRepairAttempts = 0
        });

        string snapshotId = "1234567890abcdef1234567890abcdef";
        if (otherTaskSnapshot)
        {
            VisualSnapshotDto other = visual.CreateSnapshot(new CreateVisualSnapshotRequest
            {
                Scope = "task", ScopeId = "not-this-task",
                Source = "ui-verification", FileName = "screen.png",
                MediaType = "image/png",
                Base64Data = Convert.ToBase64String(
                    new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })
            });
            snapshotId = other.Id;
        }

        store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            ResultJson = UiResult(snapshotId)
        });

        await verifier.ReviewAsync(store.Get(task.Id)!, CancellationToken.None);
        AgentTaskDto after = store.Get(task.Id)!;
        Assert.Equal(AgentTaskStatus.Failed, after.Status);
        Assert.Equal("fail", after.VerificationStatus);
        Assert.Contains("UI verification snapshot rejected", after.Error);
        Assert.Empty(artifacts.List("agent-task-result"));
    }

    [Fact]
    public void TryExtractExecutionModelKey_reads_worker_metadata_without_guessing()
    {
        Assert.Equal("C:/models/model.gguf",
            VerifierService.TryExtractExecutionModelKey("{\"response\":\"x\",\"executionModelKey\":\"C:/models/model.gguf\"}"));
        Assert.Null(VerifierService.TryExtractExecutionModelKey("{\"response\":\"x\"}"));
        Assert.Null(VerifierService.TryExtractExecutionModelKey("not json"));
    }

    [Fact]
    public void RunVerifierPass_only_reviews_tasks_awaiting_verification()
    {
        var store = new TaskStore(_tempDir);
        var client = new FakeLocalCompletionClient();
        client.EnqueueOk("PASS - fine.");
        var verifier = NewVerifier(store, client, new ArtifactStore(_tempDir));

        AgentTaskDto verifying = CreateVerifyingTask(store);
        AgentTaskDto queued = store.Create(new CreateAgentTaskRequest { Goal = "Not ready yet" });

        List<string> started = verifier.RunVerifierPass(CancellationToken.None);

        Assert.Contains(verifying.Id, started);
        Assert.DoesNotContain(queued.Id, started);
    }
}
