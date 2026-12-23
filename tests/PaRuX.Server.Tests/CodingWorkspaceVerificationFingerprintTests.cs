using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingWorkspaceVerificationFingerprintTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "parux-state-fingerprint-" + Guid.NewGuid().ToString("N"));

    private static void Git(string repository, params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = repository,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.fsmonitor=false");
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)!;
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15000) && process.ExitCode == 0,
            string.Join(" ", arguments) + ": " + stdout + stderr);
    }

    private static string CreateRepository(string path)
    {
        Directory.CreateDirectory(path);
        Git(path, "init", "-q");
        File.WriteAllText(Path.Combine(path, "program.cs"), "public class Program {}");
        Git(path, "add", "--", "program.cs");
        Git(path, "-c", "user.name=PaRuX Test",
            "-c", "user.email=test@invalid.test",
            "-c", "commit.gpgsign=false", "commit", "-q", "-m", "baseline");
        return path;
    }

    [Fact]
    public async Task Single_git_receipt_changes_after_edit_and_even_after_committing_that_edit()
    {
        string root = CreateRepository(Path.Combine(_root, "primary"));
        string? baseline = await CodingWorkspaceVerificationFingerprint.CaptureAsync(
            root, CancellationToken.None);
        Assert.NotNull(baseline);
        Assert.Matches("^[0-9a-f]{64}$", baseline!);
        File.WriteAllText(Path.Combine(root, "program.cs"), "public class Program { public int Value = 7; }");
        string? edited = await CodingWorkspaceVerificationFingerprint.CaptureAsync(
            root, CancellationToken.None);
        Assert.NotNull(edited);
        Assert.NotEqual(baseline, edited);
        Git(root, "add", "--", "program.cs");
        Git(root, "-c", "user.name=PaRuX Test",
            "-c", "user.email=test@invalid.test", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "edited");
        string? committed = await CodingWorkspaceVerificationFingerprint.CaptureAsync(
            root, CancellationToken.None);
        Assert.NotNull(committed);
        Assert.NotEqual(baseline, committed); // HEAD changed despite clean diff
        Assert.NotEqual(edited, committed);
    }

    [Fact]
    public async Task Aggregate_digest_includes_every_git_worktree_and_rejects_unknown_child()
    {
        Directory.CreateDirectory(_root);
        string backend = CreateRepository(Path.Combine(_root, "backend"));
        string frontend = CreateRepository(Path.Combine(_root, "frontend"));
        string? baseline = await CodingWorkspaceVerificationFingerprint.CaptureAsync(
            _root, CancellationToken.None);
        Assert.NotNull(baseline);

        File.WriteAllText(Path.Combine(frontend, "program.cs"), "public class Frontend { }");
        string? frontendChanged = await CodingWorkspaceVerificationFingerprint.CaptureAsync(
            _root, CancellationToken.None);
        Assert.NotNull(frontendChanged);
        Assert.NotEqual(baseline, frontendChanged);

        Directory.CreateDirectory(Path.Combine(_root, "unauthorized"));
        Assert.Null(await CodingWorkspaceVerificationFingerprint.CaptureAsync(
            _root, CancellationToken.None));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("diff --git a/src/main.cs b/src/main.cs\n+fixed", true)]
    [InlineData("new file omitted: link or junction", false)]
    [InlineData("new file omitted: 2020001 bytes exceeds the diff budget", false)]
    [InlineData("… (201 more new file(s) not shown)", false)]
    public void Git_state_fingerprint_fails_closed_when_a_diff_is_truncated_or_linked(
        string diff, bool expected)
    {
        string? hash = CodingWorkspaceVerificationFingerprint.FingerprintDiff(diff);
        Assert.Equal(expected, hash != null);
        if (expected) Assert.Matches("^[0-9a-f]{64}$", hash!);
    }

    [Fact]
    public void Different_current_file_edits_cannot_reuse_the_previous_command_fingerprint()
    {
        const string previous = "diff --git a/src/main.cs b/src/main.cs\n+old";
        const string after = "diff --git a/src/main.cs b/src/main.cs\n+new";
        string? first = CodingWorkspaceVerificationFingerprint.FingerprintDiff(previous);
        string? second = CodingWorkspaceVerificationFingerprint.FingerprintDiff(after);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Equal(first, CodingWorkspaceVerificationFingerprint.FingerprintDiff(previous));
        Assert.Null(CodingWorkspaceVerificationFingerprint.FingerprintDiff(
            new string('x', 4_000_001)));
        Assert.Null(CodingWorkspaceVerificationFingerprint.FingerprintDiff(null));
    }

    [Fact]
    public async Task Inline_review_uses_the_old_verified_bytes_even_after_the_file_changes()
    {
        string root = CreateRepository(Path.Combine(_root, "primary"));
        string file = Path.Combine(root, "program.cs");
        File.WriteAllText(file, "public class VerifiedView {}");
        var saved = Assert.IsType<CodingWorkspaceVerificationFingerprint.Snapshot>(
            await CodingWorkspaceVerificationFingerprint.CaptureSnapshotAsync(root, CancellationToken.None));
        Assert.Equal(saved.Fingerprint, await CodingWorkspaceVerificationFingerprint.CaptureAsync(root, CancellationToken.None));
        string verifiedDiff = Assert.IsType<string>(saved.SingleRepositoryDiff);
        Assert.Contains("VerifiedView", verifiedDiff);
        var proof = Assert.IsType<CodingWorkspaceVerificationFingerprint.InlineDiffProof>(
            CodingWorkspaceVerificationFingerprint.ProveInlineDiff(saved, verifiedDiff, 12_000));
        Assert.Equal(1, proof.Version);
        Assert.Equal(saved.SingleRepositoryHead, proof.Head);
        Assert.Equal(CodingWorkspaceVerificationFingerprint.FingerprintDiff(verifiedDiff), proof.DiffSha256);

        File.WriteAllText(file, "public class NewUnverifiedState {}");
        var newer = Assert.IsType<CodingWorkspaceVerificationFingerprint.Snapshot>(
            await CodingWorkspaceVerificationFingerprint.CaptureSnapshotAsync(root, CancellationToken.None));
        Assert.NotEqual(saved.Fingerprint, newer.Fingerprint);
        Assert.Contains("NewUnverifiedState", newer.SingleRepositoryDiff);
        Assert.Null(CodingWorkspaceVerificationFingerprint.ProveInlineDiff(saved, newer.SingleRepositoryDiff!, 12_000));
        Assert.Null(CodingWorkspaceVerificationFingerprint.ProveInlineDiff(saved, verifiedDiff[..^1], 12_000));
        Assert.Null(CodingWorkspaceVerificationFingerprint.ProveInlineDiff(saved, verifiedDiff, verifiedDiff.Length - 1));
        Assert.Null(CodingWorkspaceVerificationFingerprint.ProveInlineDiff(
            saved with { Fingerprint = newer.Fingerprint }, verifiedDiff, 12_000));
        Assert.Null(CodingWorkspaceVerificationFingerprint.ProveInlineDiff(
            saved with { SingleRepositoryHead = new string('b', proof.Head.Length) }, verifiedDiff, 12_000));
        Assert.Equal(proof, CodingWorkspaceVerificationFingerprint.ProveInlineDiff(saved, verifiedDiff, 12_000));
    }

    [Fact]
    public async Task Empty_and_aggregate_snapshots_do_not_advertise_one_inline_review()
    {
        string primary = CreateRepository(Path.Combine(_root, "primary"));
        var empty = Assert.IsType<CodingWorkspaceVerificationFingerprint.Snapshot>(
            await CodingWorkspaceVerificationFingerprint.CaptureSnapshotAsync(primary, CancellationToken.None));
        Assert.Equal(string.Empty, empty.SingleRepositoryDiff);
        Assert.Null(CodingWorkspaceVerificationFingerprint.ProveInlineDiff(empty, string.Empty, 12_000));
        CreateRepository(Path.Combine(_root, "secondary"));
        var aggregate = Assert.IsType<CodingWorkspaceVerificationFingerprint.Snapshot>(
            await CodingWorkspaceVerificationFingerprint.CaptureSnapshotAsync(_root, CancellationToken.None));
        Assert.Null(aggregate.SingleRepositoryHead);
        Assert.Null(aggregate.SingleRepositoryDiff);
        Assert.Null(CodingWorkspaceVerificationFingerprint.ProveInlineDiff(aggregate, "anything", 12_000));
    }

    [Fact]
    public async Task A_saved_task_can_review_its_bound_diff_without_opening_the_workspace()
    {
        string root = CreateRepository(Path.Combine(_root, "primary"));
        File.WriteAllText(Path.Combine(root, "program.cs"), "public class VerifiedView {}");
        var captured = (await CodingWorkspaceVerificationFingerprint.CaptureSnapshotAsync(root, CancellationToken.None))!;
        string diff = captured.SingleRepositoryDiff!;
        var proof = CodingWorkspaceVerificationFingerprint.ProveInlineDiff(captured, diff, 12_000)!;
        var task = new AgentTaskDto
        {
            Id = "fixture-task", Goal = "Review fixture", Role = "coding", Status = AgentTaskStatus.Completed, VerificationStatus = "pass",
            CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch,
            ResultJson = JsonSerializer.Serialize(new
            {
                goalReported = true, verifiedByCommand = true, verificationPending = false, browserPostconditionPending = false,
                checkpointSessionId = "fixture-task", verifiedWorkspaceFingerprint = captured.Fingerprint,
                workspaceMode = "single-repository", diff, verifiedInlineDiff = new { version = proof.Version, head = proof.Head, diffSha256 = proof.DiffSha256 }
            })
        };
        // Git writes its objects read-only, which Windows refuses to delete as they are.
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
        Assert.Equal(diff, CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "fixture-task"));
        Assert.Null(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "other-task"));
        string original = task.ResultJson;
        foreach (string field in new[] { "diff", "verifiedWorkspaceFingerprint", "verifiedInlineDiff", "workspaceMode" })
        {
            var row = JsonNode.Parse(original)!.AsObject();
            row[field.ToUpperInvariant()] = row[field]?.DeepClone();
            task.ResultJson = row.ToJsonString();
            Assert.Null(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "fixture-task"));
        }
        foreach (string field in new[] { "head", "diffSha256", "version" })
        {
            var row = JsonNode.Parse(original)!.AsObject();
            row["verifiedInlineDiff"]![field] = "unbound";
            task.ResultJson = row.ToJsonString();
            Assert.Null(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "fixture-task"));
        }
        task.ResultJson = original.Replace("\"diff\":", "\"diff\":\"other\",\"diff\":", StringComparison.Ordinal);
        Assert.Null(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "fixture-task"));
        task.ResultJson = original;
        task.VerificationStatus = "fail";
        Assert.Null(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "fixture-task"));
    }

    [Fact]
    public void Saved_diff_view_only_reads_an_already_running_core_and_cannot_apply_or_run_git()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private async Task ViewSavedCodingDiffAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string action = view[start..view.IndexOf("private sealed class CodingPublishedReviewRegion", start, StringComparison.Ordinal)];
        Assert.Contains("ReadReviewedDispatchTaskAsync(peer, taskId, admission.Token)", action);
        Assert.Contains("string.Equals(expectedResult, fresh.ResultJson, StringComparison.Ordinal)", action);
        Assert.Contains("string.Equals(expectedDiff, exact, StringComparison.Ordinal)", action);
        Assert.Contains("Text = exact, IsReadOnly = true", action);
        Assert.Contains("not the current working tree", action);
        Assert.Contains("session.ConversationChanged += Retire", action);
        Assert.DoesNotContain("EnsureRunningAsync", action);
        Assert.DoesNotContain("RunGit", action);
        Assert.DoesNotContain("ResolveTaskWorktree", action);
        Assert.DoesNotContain("ApplyReviewed", action);
        Assert.DoesNotContain("Process.Start", action);
    }

    [Fact]
    public async Task Missing_workspace_never_yields_a_fictitious_verified_fingerprint()
    {
        string path = Path.Combine(Path.GetTempPath(), "parux-missing-workspace-"
            + Guid.NewGuid().ToString("N"));
        Assert.Null(await CodingWorkspaceVerificationFingerprint.CaptureAsync(
            path, CancellationToken.None));
    }
}
