using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedDiffusersResidentProtocolTests
{
    [Fact]
    public void Python_worker_resets_command_before_each_input_frame()
    {
        string source = ManagedDiffusersResidentSession.PythonWorker;
        int loop = source.IndexOf("for raw in sys.stdin:", StringComparison.Ordinal);
        Assert.True(loop >= 0);
        string protocolLoop = source[loop..];

        int reset = protocolLoop.IndexOf("command = {}", StringComparison.Ordinal);
        int parse = protocolLoop.IndexOf("parsed = json.loads(raw, object_pairs_hook=distinct_object)", StringComparison.Ordinal);
        Assert.True(reset >= 0 && parse > reset,
            "Each protocol iteration must clear command before parsing so malformed JSON cannot inherit a previous request id.");
        Assert.DoesNotContain("if \"command\" in locals()", protocolLoop, StringComparison.Ordinal);
    }

    [Fact]
    public void Resident_worker_is_forced_offline_and_uses_the_pinned_local_model_directory()
    {
        string source = ManagedDiffusersResidentSession.PythonWorker;
        Assert.Contains("HF_HUB_OFFLINE", source, StringComparison.Ordinal);
        Assert.Contains("TRANSFORMERS_OFFLINE", source, StringComparison.Ordinal);
        Assert.Contains("local_files_only=True", source, StringComparison.Ordinal);
        Assert.Contains(ManagedDiffusersImageEngine.ModelRevision, source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Embedded_bootstrap_is_one_line_on_the_owned_pipe_and_not_a_script_argument()
    {
        string worker = ManagedDiffusersResidentSession.PythonWorker;
        var prepared = DiffusersResidentBootstrap.Prepare(worker);
        Assert.Equal(worker, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(prepared.Frame)));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(worker))).ToLowerInvariant(), prepared.Sha256);
        Assert.InRange(prepared.Frame.Length, 1, DiffusersResidentBootstrap.MaximumFrameCharacters);
        using var writer = new StringWriter { NewLine = "\r\n" };
        await DiffusersResidentBootstrap.WriteAsync(writer, prepared, default);
        Assert.Equal(prepared.Frame + "\r\n", writer.ToString());

        var info = new System.Diagnostics.ProcessStartInfo();
        DiffusersResidentBootstrap.AddArguments(info, "fixture-model-root", prepared);
        Assert.Equal(new[] { "-I", "-c", DiffusersResidentBootstrap.Loader, "fixture-model-root", prepared.Sha256 }, info.ArgumentList);
        Assert.DoesNotContain(prepared.Frame, info.ArgumentList);
        Assert.DoesNotContain(worker, info.ArgumentList);
        Assert.Contains("exec(compile(worker", DiffusersResidentBootstrap.Loader);
        Assert.Contains("base64.b64decode(encoded, validate=True)", DiffusersResidentBootstrap.Loader);
        Assert.Contains("hashlib.sha256(worker).hexdigest() != sys.argv.pop()", DiffusersResidentBootstrap.Loader);
        Assert.Contains("sys.stdin.readline(16387)", DiffusersResidentBootstrap.Loader);
    }

    [Fact]
    public async Task Bootstrap_never_writes_on_prior_cancellation_and_refuses_unbounded_or_invalid_source()
    {
        Assert.Throws<InvalidDataException>(() => DiffusersResidentBootstrap.Prepare(new string('π', 7_000)));
        Assert.Throws<InvalidDataException>(() => DiffusersResidentBootstrap.Prepare("bad\0source"));
        Assert.Throws<System.Text.EncoderFallbackException>(() => DiffusersResidentBootstrap.Prepare("\uD800"));
        var largest = DiffusersResidentBootstrap.Prepare(new string('a', DiffusersResidentBootstrap.MaximumSourceBytes));
        Assert.Equal(DiffusersResidentBootstrap.MaximumFrameCharacters, largest.Frame.Length);
        using var writer = new StringWriter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DiffusersResidentBootstrap.WriteAsync(writer, largest, new CancellationToken(canceled: true)));
        Assert.Equal(string.Empty, writer.ToString());
    }

    [Fact]
    public void Production_starts_the_bootstrap_after_owning_the_child_and_keeps_benchmark_only_admission()
    {
        const string relative = "src/PaRuX.Server/ManagedDiffusersResidentSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("IsCurrentMediaWriter(mediaLease, \"benchmark:diffusers-cold-warm\")", source);
        int start = source.IndexOf("private async Task StartWorkerAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string launch = source[start..source.IndexOf("public ValueTask DisposeAsync()", start, StringComparison.Ordinal)];
        int job = launch.IndexOf("ChildProcessJob.Assign(process)", StringComparison.Ordinal);
        int transport = launch.IndexOf("DiffusersResidentBootstrap.WriteAsync(_stdin, bootstrap, readyCts.Token)", StringComparison.Ordinal);
        int readiness = launch.IndexOf("ReadEventAsync(_stdout, readyCts.Token)", StringComparison.Ordinal);
        Assert.True(job >= 0 && transport > job && readiness > transport);
        Assert.DoesNotContain("File.WriteAllText", launch);
        Assert.DoesNotContain("WorkerPath", launch);
        Assert.Contains("HF_HUB_OFFLINE", launch);
        int send = source.IndexOf("workload = WorkerWorkload", StringComparison.Ordinal);
        int firstCommand = source.IndexOf("WriteCommandAsync(_stdin, command, linked.Token)", StringComparison.Ordinal);
        int terminal = source.IndexOf("ReadRenderEvent(document.RootElement, requestId)", StringComparison.Ordinal);
        int artifact = source.IndexOf("ManagedDiffusersImageArtifact.ReadBoundedAsync(outputPath", StringComparison.Ordinal);
        Assert.True(send >= 0 && firstCommand > send && terminal > firstCommand && artifact > terminal);
        Assert.Contains("supports text-to-image jobs only", source);
    }

    [Fact]
    public async Task Protocol_reads_separate_complete_lines_and_rejects_unterminated_or_oversized_frames()
    {
        using var valid = new StringReader("first\r\nsecond\n");
        Assert.Equal("first", await ManagedDiffusersResidentSession.ReadEventAsync(valid, default));
        Assert.Equal("second", await ManagedDiffusersResidentSession.ReadEventAsync(valid, default));
        using var truncated = new StringReader("incomplete");
        await Assert.ThrowsAsync<IOException>(() => ManagedDiffusersResidentSession.ReadEventAsync(truncated, default));
        using var oversized = new StringReader(new string('x', ManagedDiffusersResidentSession.MaximumReplyCharacters + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedDiffusersResidentSession.ReadEventAsync(oversized, default));
    }

    [Fact]
    public async Task Shutdown_bounds_even_an_uncooperative_writer_and_confirms_exact_exit_after_kill()
    {
        using var writer = new UncooperativeWriter();
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await ManagedDiffusersResidentSession.StopAndConfirmAsync(
            () => exited.Task.IsCompleted, _ => exited.Task, () => exited.TrySetResult(true), writer,
            TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await writer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        writer.Release.TrySetResult(true);
    }

    [Fact]
    public async Task Graceful_shutdown_uses_the_same_exact_image_workload_contract()
    {
        bool exited = false;
        using var writer = new StringWriter();
        Assert.True(await ManagedDiffusersResidentSession.StopAndConfirmAsync(
            () => exited, _ => { exited = true; return Task.CompletedTask; },
            () => throw new InvalidOperationException("unexpected termination"), writer, TimeSpan.FromSeconds(1)));
        using var command = JsonDocument.Parse(writer.ToString());
        var root = command.RootElement;
        Assert.Equal("2", root.GetProperty("apiVersion").GetString());
        Assert.Equal("text-to-image", root.GetProperty("workload").GetString());
        Assert.Equal("image/png", root.GetProperty("artifact").GetString());
        Assert.Equal("shutdown", root.GetProperty("op").GetString());
    }

    [Fact]
    public async Task A_kill_request_without_confirmed_exit_is_not_considered_a_stop()
    {
        int kills = 0;
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(await ManagedDiffusersResidentSession.StopAndConfirmAsync(
            () => false, _ => exited.Task, () => Interlocked.Increment(ref kills), null,
            TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, kills);
        exited.TrySetResult(true);
    }

    [Fact]
    public async Task Unconfirmed_stop_retains_exact_writer_and_refuses_new_gpu_admission()
    {
        var coordinator = new MediaExecutionCoordinator();
        await using var exact = await coordinator.AcquireAsync("benchmark:diffusers-cold-warm", default);
        await using var unrelated = await new MediaExecutionCoordinator().AcquireAsync(exact.Name, default);
        Assert.Throws<InvalidOperationException>(() => coordinator.QuarantineMediaWriter(unrelated));
        Task<MediaExecutionCoordinator.Lease> waiting = coordinator.AcquireTextAsync("queued text", default).AsTask();
        coordinator.QuarantineMediaWriter(exact);
        await exact.DisposeAsync();
        Assert.Equal("benchmark:diffusers-cold-warm", coordinator.Snapshot().ActiveOwner);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await waiting.WaitAsync(TimeSpan.FromSeconds(5)); });
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await coordinator.AcquireAsync("new media", default); });
        Assert.False(coordinator.TryAcquireMaintenance("maintenance", out _));
    }

    [Fact]
    public async Task Quarantine_recovers_only_after_exact_worker_exit_and_protocol_drain()
    {
        var coordinator = new MediaExecutionCoordinator();
        await using var exact = await coordinator.AcquireAsync("benchmark:diffusers-cold-warm", default);
        await using var sameLabel = await new MediaExecutionCoordinator().AcquireAsync(exact.Name, default);
        coordinator.QuarantineMediaWriter(exact);
        await exact.DisposeAsync();
        Assert.False(coordinator.RecoverQuarantinedMediaWriter(sameLabel));

        var exitSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var requestGate = new SemaphoreSlim(0, 1);
        bool expectedProcessExited = false;
        int recoveries = 0;
        Task recovery = ManagedDiffusersResidentSession.RecoverAfterExitAndDrainAsync(
            () => exitSignal.Task, requestGate, () => expectedProcessExited,
            () =>
            {
                Assert.True(coordinator.RecoverQuarantinedMediaWriter(exact));
                Interlocked.Increment(ref recoveries);
            });
        Assert.False(recovery.IsCompleted);
        Assert.NotNull(coordinator.Snapshot().ActiveOwner);

        expectedProcessExited = true;
        exitSignal.TrySetResult(true);
        Assert.False(recovery.IsCompleted);
        Assert.False(coordinator.TryAcquireMaintenance("while draining", out _));

        requestGate.Release();
        await recovery.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, recoveries);
        Assert.Null(coordinator.Snapshot().ActiveOwner);
        Assert.False(coordinator.RecoverQuarantinedMediaWriter(exact));
        await using var next = await coordinator.AcquireAsync("next writer", default);
        Assert.Equal("next writer", coordinator.Snapshot().ActiveOwner);
    }

    [Fact]
    public async Task Wrong_process_exit_never_clears_quarantine_and_recovery_does_not_dispose_live_owner()
    {
        var coordinator = new MediaExecutionCoordinator();
        await using var exact = await coordinator.AcquireAsync("benchmark:diffusers-cold-warm", default);
        coordinator.QuarantineMediaWriter(exact);
        using var requestGate = new SemaphoreSlim(1, 1);
        bool attemptedRelease = false;
        await ManagedDiffusersResidentSession.RecoverAfterExitAndDrainAsync(
            () => Task.CompletedTask, requestGate, () => false, () => attemptedRelease = true);
        Assert.False(attemptedRelease);
        Assert.NotNull(coordinator.Snapshot().ActiveOwner);
        Assert.True(coordinator.RecoverQuarantinedMediaWriter(exact));
        Assert.NotNull(coordinator.Snapshot().ActiveOwner);
        await exact.DisposeAsync();
        Assert.Null(coordinator.Snapshot().ActiveOwner);
    }

    [Theory]
    [InlineData(true, 0, 0, 0)]
    [InlineData(false, 0, 0, 0)]
    [InlineData(true, 27, 540, 700)]
    [InlineData(false, 63, 8589934592L, 9663676416L)]
    public void Exact_worker_telemetry_preserves_explicit_zeros_and_long_values(
        bool ready, long time, long allocated, long reserved)
    {
        string fields = $"\"{TimeKey(ready)}\":{time},\"{AllocatedKey(ready)}\":{allocated},\"{ReservedKey(ready)}\":{reserved}";
        using var document = MakeEvent(ready, fields + ""","worker_note":{"ReservedBytes":false}""");
        var result = ReadWorkerEvent(ready, document.RootElement);
        Assert.Equal(time, result.Milliseconds);
        Assert.Equal(allocated, result.AllocatedBytes);
        Assert.Equal(reserved, result.ReservedBytes);
    }

    [Theory]
    [InlineData(true, "missing")]
    [InlineData(false, "missing")]
    [InlineData(true, "negative")]
    [InlineData(false, "negative")]
    [InlineData(true, "quoted")]
    [InlineData(false, "quoted")]
    [InlineData(true, "fraction")]
    [InlineData(false, "fraction")]
    [InlineData(true, "overflow")]
    [InlineData(false, "overflow")]
    [InlineData(true, "duplicate")]
    [InlineData(false, "duplicate")]
    [InlineData(true, "alias")]
    [InlineData(false, "alias")]
    [InlineData(true, "incoherent")]
    [InlineData(false, "incoherent")]
    [InlineData(true, "error")]
    [InlineData(false, "error")]
    public void Missing_or_ambiguous_worker_numbers_do_not_certify_an_event(bool ready, string defect)
    {
        string clock = TimeKey(ready);
        string time = defect switch
        {
            "missing" => "",
            "negative" => $"\"{clock}\":-1,",
            "quoted" => $"\"{clock}\":\"1\",",
            "fraction" => $"\"{clock}\":1.0,",
            "overflow" => $"\"{clock}\":9223372036854775808,",
            "duplicate" => $"\"{clock}\":0,\"{clock}\":1,",
            "alias" => $"\"{clock}\":0,\"{clock.ToUpperInvariant()}\":0,",
            _ => $"\"{clock}\":1,"
        };
        string fields = time + $"\"{AllocatedKey(ready)}\":87,\"{ReservedKey(ready)}\":" +
            (defect == "incoherent" ? "86" : "90");
        if (defect == "error") fields += ",\"error\":\"not actually done\"";
        using var document = MakeEvent(ready, fields);
        Assert.Throws<InvalidDataException>(() => ReadWorkerEvent(ready, document.RootElement));
    }

    [Theory]
    [InlineData(true, """{"type":"ready","Type":"ready","modelRevision":"fixture","loadMilliseconds":0,"allocatedBytes":0,"reservedBytes":0}""")]
    [InlineData(true, """{"type":"ready","modelRevision":"other","loadMilliseconds":0,"allocatedBytes":0,"reservedBytes":0}""")]
    [InlineData(false, """{"type":"done","id":"other","generationMilliseconds":0,"peakAllocatedBytes":0,"peakReservedBytes":0}""")]
    [InlineData(false, """{"type":"done","id":"reviewed","id":"reviewed","generationMilliseconds":0,"peakAllocatedBytes":0,"peakReservedBytes":0}""")]
    [InlineData(false, """{"id":"reviewed","type":1,"generationMilliseconds":0,"peakAllocatedBytes":0,"peakReservedBytes":0}""")]
    [InlineData(true, """[]""")]
    public void Wrong_or_ambiguous_event_identity_is_never_certified(bool ready, string body)
    {
        string scoped = body.StartsWith('{')
            ? "{" + ValidProtocolFields + "," + body[1..] : body;
        using var document = JsonDocument.Parse(scoped.Replace("\"fixture\"", JsonSerializer.Serialize(ManagedDiffusersImageEngine.ModelRevision), StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => ReadWorkerEvent(ready, document.RootElement));
    }

    [Fact]
    public void Exact_worker_error_remains_an_ordinary_generation_failure()
    {
        using var document = JsonDocument.Parse("{" + ValidProtocolFields + ""","id":"reviewed","type":"error","error":"renderer stopped"}""");
        var exception = Assert.Throws<InvalidOperationException>(() => ReadWorkerEvent(false, document.RootElement));
        Assert.Equal("Resident Diffusers generation failed: renderer stopped", exception.Message);
    }

    [Theory]
    [InlineData("ready", "legacy")]
    [InlineData("done", "legacy")]
    [InlineData("error", "legacy")]
    [InlineData("ready", "old")]
    [InlineData("done", "old")]
    [InlineData("error", "old")]
    [InlineData("ready", "video")]
    [InlineData("done", "video")]
    [InlineData("error", "video")]
    [InlineData("ready", "artifact")]
    [InlineData("done", "artifact")]
    [InlineData("error", "artifact")]
    [InlineData("ready", "quoted")]
    [InlineData("done", "quoted")]
    [InlineData("ready", "workload-alias")]
    [InlineData("done", "duplicate")]
    [InlineData("error", "duplicate")]
    public void Readiness_and_terminal_evidence_require_the_exact_image_worker_dialect(string kind, string mode)
    {
        string evidence = kind switch
        {
            "ready" => "\"type\":\"ready\",\"modelRevision\":" + JsonSerializer.Serialize(ManagedDiffusersImageEngine.ModelRevision)
                + ",\"loadMilliseconds\":0,\"allocatedBytes\":0,\"reservedBytes\":0",
            "done" => "\"type\":\"done\",\"id\":\"reviewed\",\"generationMilliseconds\":0,\"peakAllocatedBytes\":0,\"peakReservedBytes\":0",
            _ => "\"type\":\"error\",\"id\":\"reviewed\",\"error\":\"native detail\""
        };
        string header = mode switch
        {
            "legacy" => "",
            "old" => ValidProtocolFields.Replace("\"2\"", "\"1\"", StringComparison.Ordinal),
            "video" => ValidProtocolFields.Replace("text-to-image", "text-to-video", StringComparison.Ordinal),
            "artifact" => ValidProtocolFields.Replace("image/png", "video/mp4", StringComparison.Ordinal),
            "quoted" => ValidProtocolFields.Replace("\"2\"", "2", StringComparison.Ordinal),
            "workload-alias" => ValidProtocolFields + ",\"Workload\":\"text-to-image\"",
            _ => ValidProtocolFields + ",\"artifact\":\"image/png\""
        };
        using var document = JsonDocument.Parse("{" + (header.Length == 0 ? "" : header + ",") + evidence + "}");
        Assert.Throws<InvalidDataException>(() => ReadWorkerEvent(kind == "ready", document.RootElement));
    }

    private const string ValidProtocolFields = "\"apiVersion\":\"2\",\"workload\":\"text-to-image\",\"artifact\":\"image/png\"";

    private static ManagedDiffusersResidentSession.WorkerTelemetry ReadWorkerEvent(bool ready, JsonElement root) =>
        ready ? ManagedDiffusersResidentSession.ReadReadyEvent(root) : ManagedDiffusersResidentSession.ReadRenderEvent(root, "reviewed");

    private static JsonDocument MakeEvent(bool ready, string fields)
    {
        string prefix = ready
            ? "{\"type\":\"ready\",\"modelRevision\":" + JsonSerializer.Serialize(ManagedDiffusersImageEngine.ModelRevision)
            : "{\"type\":\"done\",\"id\":\"reviewed\"";
        return JsonDocument.Parse(prefix + "," + ValidProtocolFields + "," + fields + "}");
    }

    private static string TimeKey(bool ready) => ready ? "loadMilliseconds" : "generationMilliseconds";
    private static string AllocatedKey(bool ready) => ready ? "allocatedBytes" : "peakAllocatedBytes";
    private static string ReservedKey(bool ready) => ready ? "reservedBytes" : "peakReservedBytes";

    private sealed class UncooperativeWriter : StringWriter
    {
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(true);
            return Release.Task;
        }
    }
}
