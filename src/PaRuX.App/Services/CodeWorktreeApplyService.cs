using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services
{
    public sealed record CodeApplyResult(
        bool Success,
        string Message,
        int ChangedFiles = 0,
        string DiffStat = "",
        // Set only when a non-Git apply was refused because an unresolved recovery journal exists; names that folder.
        string? UnresolvedRecoveryDirectory = null,
        // Set when the applied patch was kept so the owner can reverse exactly these changes (Git targets only).
        string? UndoId = null);

    /// <summary>Snapshot kept in memory when a conversation rewind reverses an applied worktree patch so "Undo last rewind" can re-apply it safely.</summary>
    public sealed record CodeWorktreeRewindUndo(
        string TaskId,
        string Repository,
        byte[] PatchBytes,
        bool NormalizeLineEndings,
        string? Head,
        string? OriginalUndoId,
        string? UndoStateDirectory);

    public sealed record CodeWorktreeRewindResult(
        bool Success,
        string Message,
        IReadOnlyList<string>? ChangedPaths = null,
        bool RefusedModifiedByUser = false,
        bool RefusedHeadChanged = false,
        CodeWorktreeRewindUndo? Undo = null);

    /// <summary>
    /// Explicit user-driven bridge from an isolated PaRuX task worktree back to the user's original
    /// repository. It never commits, pushes or rebases. The complete binary-capable patch must pass
    /// git apply --check against the current target before any file is changed; unrelated local
    /// changes are preserved and conflicting hunks are refused. The patch itself lives only under
    /// PaRuX state while applying. This keeps autonomous mutation and user-owned integration as two
    /// different trust decisions.
    /// </summary>
    public static class CodeWorktreeApplyService
    {
        public static async Task<CodeApplyResult> ApplyAsync(
            string repositoryRoot, string worktreeRoot, CancellationToken ct,
            string? approvedWorkspaceFingerprint = null, string? verifiedWorkspaceFingerprint = null,
            IReadOnlyList<string>? acceptedFiles = null,
            string? undoStateDirectory = null,
            string? taskId = null,
            string? reviewedOriginalPath = null)
        {
            if (acceptedFiles != null && acceptedFiles.Count == 0) return new CodeApplyResult(false, "No accepted files to apply. Nothing was applied."); string repository = CanonicalDirectory(repositoryRoot, "repository");
            string worktree = CanonicalDirectory(worktreeRoot, "worktree");
            if (PathEquals(repository, worktree))
                return new CodeApplyResult(false, "The review worktree and target repository are the same directory; there is nothing isolated to apply.");
            // The reviewed diff must be exactly the Git state that Core verified. A verified state paired with a
            // different reviewed state, or with no reviewed state, is refused before anything is read or written.
            if (verifiedWorkspaceFingerprint != null
                && !string.Equals(approvedWorkspaceFingerprint, verifiedWorkspaceFingerprint, StringComparison.Ordinal))
                return new CodeApplyResult(false,
                    "The reviewed changes are not the exact state verified for this task. Nothing was applied; verify and review the task again.");
            if (!CodingAgentTools.IsTrustedGitWorkingDirectory(worktree, out string untrustedReason))
                return new CodeApplyResult(false, "The task worktree cannot be reviewed safely: " + untrustedReason
                    + ". Nothing was applied; inspect the worktree manually.");

            if (approvedWorkspaceFingerprint != null)
            {
                string? current = await CodingWorkspaceVerificationFingerprint.CaptureAsync(
                    worktree, ct).ConfigureAwait(false);
                if (!string.Equals(current, approvedWorkspaceFingerprint, StringComparison.Ordinal)
                    || string.IsNullOrWhiteSpace(current))
                    return new CodeApplyResult(false,
                        "The review worktree differs from the exact Git state the user approved. "
                        + "Nothing was applied; review the changes again.");
            }

            if (ShadowWorkspaceService.IsShadowRepository(repository))
            {
                return await ShadowWorkspaceService.ApplyToOriginalAsync(
                    repository, worktree, ct, approvedWorkspaceFingerprint, acceptedFiles,
                    reviewedOriginalPath).ConfigureAwait(false);
            }

            if (reviewedOriginalPath != null &&
                !string.Equals(Path.GetFullPath(reviewedOriginalPath), repository, StringComparison.Ordinal))
                return new CodeApplyResult(false, "The original repository differs from the reviewed destination. Nothing was applied.");

            GitResult targetProbe = await GitAsync(repository, ct, "rev-parse", "--is-inside-work-tree").ConfigureAwait(false);
            GitResult sourceProbe = await GitAsync(worktree, ct, "rev-parse", "--is-inside-work-tree").ConfigureAwait(false);
            if (!targetProbe.Ok || !sourceProbe.Ok)
                return new CodeApplyResult(false, "Both the target and PaRuX review worktree must be valid Git working trees.");

            GitResult targetStatus = await GitAsync(repository, ct, "status", "--porcelain=v1").ConfigureAwait(false);
            if (!targetStatus.Ok) return new CodeApplyResult(false, "Could not inspect the target repository: " + Bound(targetStatus.Error, 600));

            List<string> untracked = ParseUntracked(await GitAsync(worktree, ct, "status", "--porcelain=v1", "-z").ConfigureAwait(false));
            var intentAdded = new List<string>();
            try
            {
                foreach (string relative in untracked)
                {
                    ct.ThrowIfCancellationRequested();
                    GitResult addIntent = await GitAsync(worktree, ct, "add", "-N", "--", relative).ConfigureAwait(false);
                    if (!addIntent.Ok)
                        return new CodeApplyResult(false, "Could not include new task file in the review patch: " + relative + ". " + Bound(addIntent.Error, 500));
                    intentAdded.Add(relative);
                }

                if (acceptedFiles != null && acceptedFiles.Count > 0)
                {
                    // Every accepted entry must be a real changed path. A display-only or abbreviated
                    // name (for example ".../File.cs" from `git diff --stat`) is not a Git pathspec;
                    // it would match nothing and silently drop that file while the apply reported success.
                    GitResult changed = await GitAsync(worktree, ct, "diff", "--name-only", "-z", "HEAD", "--").ConfigureAwait(false);
                    if (!changed.Ok)
                        return new CodeApplyResult(false, "Could not list the task's changed files: " + Bound(changed.Error, 600));
                    var changedPaths = new HashSet<string>(
                        changed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
                    List<string> unknown = acceptedFiles
                        .Where(file => !changedPaths.Contains(file.Replace('\\', '/')))
                        .ToList();
                    if (unknown.Count > 0)
                        return new CodeApplyResult(false,
                            "These accepted files are not part of the task's changes: " + string.Join(", ", unknown)
                            + ". Nothing was applied; re-open the review and apply again.");
                }

                AppPaths.EnsureCreated();
                string patchDir = Path.Combine(AppPaths.CodingAgentStateDir, "apply-patches");
                Directory.CreateDirectory(patchDir);
                string patch = Path.Combine(patchDir, "apply-" + Guid.NewGuid().ToString("N") + ".patch");
                int changedFiles = 0;
                GitResult stat = new(0, string.Empty, string.Empty);
                try
                {
                    // Git writes the patch bytes itself: decoding stdout with the console code page and
                    // re-encoding it corrupted non-ASCII hunk context and made the preflight fail.
                    var diffArgs = new List<string> { "diff", "--binary", "--no-ext-diff", "--output", patch, "HEAD", "--" };
                    if (acceptedFiles != null && acceptedFiles.Count > 0)
                    {
                        diffArgs.AddRange(acceptedFiles);
                    }
                    GitResult diff = await GitAsync(worktree, ct, diffArgs.ToArray()).ConfigureAwait(false);
                    if (!diff.Ok) return new CodeApplyResult(false, "Could not create the task patch: " + Bound(diff.Error, 600));
                    if (!File.Exists(patch) || new FileInfo(patch).Length == 0)
                        return new CodeApplyResult(false, "The PaRuX task worktree has no changes to apply.");

                    var statArgs = new List<string> { "diff", "--stat", "HEAD", "--" }; if (acceptedFiles != null) statArgs.AddRange(acceptedFiles); stat = await GitAsync(worktree, ct, statArgs.ToArray()).ConfigureAwait(false);
                    changedFiles = CountChangedFiles(await GitAsync(worktree, ct, "status", "--porcelain=v1").ConfigureAwait(false));

                    if (approvedWorkspaceFingerprint != null)
                    {
                        // git add -N is needed to construct the full binary
                        // patch, but temporarily alters Git's intent-to-add
                        // view. Restore it, then verify the ORIGINAL reviewed
                        // state after patch construction and before applying.
                        foreach (string relative in intentAdded)
                        {
                            GitResult reset = await GitAsync(worktree, ct,
                                "reset", "--", relative).ConfigureAwait(false);
                            if (!reset.Ok)
                                return new CodeApplyResult(false,
                                    "Could not restore staging after patch preparation. Nothing was applied.");
                        }
                        string? beforeApply = await CodingWorkspaceVerificationFingerprint
                            .CaptureAsync(worktree, ct).ConfigureAwait(false);
                        if (!string.Equals(beforeApply, approvedWorkspaceFingerprint,
                                StringComparison.Ordinal) || string.IsNullOrWhiteSpace(beforeApply))
                            return new CodeApplyResult(false,
                                "The reviewed Git state changed while constructing the patch. "
                                + "Nothing was applied; review again.");
                    }
                    // Byte-exact first: when the patch applies with core.autocrlf=false (LF working files), Git writes the patched
                    // lines with their own line endings. Windows Git's default autocrlf=true would turn them into CRLF and leave
                    // a phantom "modified" file that also makes an exact undo impossible. CRLF targets fail this probe and keep
                    // the previous behaviour below.
                    bool exactLineEndings = (await GitAsync(repository, ct, "-c", "core.autocrlf=false",
                        "apply", "--check", "--binary", "--whitespace=nowarn", patch).ConfigureAwait(false)) is { Ok: true, TimedOut: false };
                    GitResult check = await GitAsync(repository, ct,
                        "apply", "--check", "--binary", "--whitespace=nowarn", patch).ConfigureAwait(false);
                    if (exactLineEndings && !check.Ok) check = new GitResult(0, string.Empty, string.Empty);
                    // The reviewed patch is built from LF blobs. A target whose working files are CRLF while
                    // its Git has no core.autocrlf (isolated or sandboxed Git environments) rejects every
                    // hunk although nothing conflicts. Retry the same preflight with Git's own line-ending
                    // normalization; the patch must still apply cleanly, so real conflicts stay refused.
                    bool normalizeLineEndings = false;
                    if (!check.Ok && !check.TimedOut)
                    {
                        GitResult normalized = await GitAsync(repository, ct, NormalizedApplyArguments(
                            "apply", "--check", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false);
                        if (normalized.Ok)
                        {
                            check = normalized;
                            normalizeLineEndings = true;
                        }
                    }
                    if (check.TimedOut)
                        return new CodeApplyResult(false,
                            "Git apply preflight timed out before changing the target repository. Retry after checking that Git is responsive.",
                            changedFiles, Bound(stat.Output.Trim(), 2_000));
                    // Live Chat check: a second "Apply" click reported "patch does not apply" although
                    // the reviewed changes were exactly what the repository already contained.
                    if (!check.Ok && (await IsPatchAppliedAsync(repository, patch).ConfigureAwait(false)
                        || await IsPatchAppliedAsync(repository, patch, normalizeLineEndings: true).ConfigureAwait(false)))
                        return new CodeApplyResult(true,
                            "The reviewed changes are already present in the repository. Nothing was changed.",
                            changedFiles, Bound(stat.Output.Trim(), 2_000));
                    if (!check.Ok)
                        return new CodeApplyResult(false,
                            "The task patch does not apply cleanly to the current repository. Nothing was changed. " + Bound(check.Error, 900),
                            changedFiles, Bound(stat.Output.Trim(), 2_000));

                    GitResult apply = await GitAsync(repository, ct, exactLineEndings
                        ? new[] { "-c", "core.autocrlf=false", "apply", "--binary", "--whitespace=nowarn", patch }
                        : normalizeLineEndings
                        ? NormalizedApplyArguments("apply", "--binary", "--whitespace=nowarn", patch)
                        : new[] { "apply", "--binary", "--whitespace=nowarn", patch }).ConfigureAwait(false);
                    if (apply.TimedOut)
                        return new CodeApplyResult(false,
                            "git apply timed out and was stopped after the successful preflight check. The repository may be partially changed; "
                            + "inspect it before retrying. Do not assume integration succeeded or was rolled back.",
                            changedFiles, Bound(stat.Output.Trim(), 2_000));
                    if (!apply.Ok)
                        return new CodeApplyResult(false,
                            "git apply failed after the successful preflight check. Inspect the repository before retrying: " + Bound(apply.Error, 900),
                            changedFiles, Bound(stat.Output.Trim(), 2_000));

                    // The target may already carry unrelated local changes, so a non-empty status
                    // proves nothing. Confirm the exact patch is present by checking it reverses.
                    if (!await IsPatchAppliedAsync(repository, patch, normalizeLineEndings).ConfigureAwait(false))
                        return new CodeApplyResult(false,
                            "The patch command returned success but PaRuX could not verify the exact task changes in the target. Do not assume integration succeeded.",
                            changedFiles, Bound(stat.Output.Trim(), 2_000));

                    // Keep the exact applied patch so the owner can reverse these changes later (never automatic).
                    string? head = (await GitAsync(repository, CancellationToken.None, "rev-parse", "HEAD").ConfigureAwait(false)) is { Ok: true } h ? h.Output.Trim() : null;
                    string? undoId = TryRecordUndo(undoStateDirectory, repository, patch, normalizeLineEndings, head, taskId);
                    return new CodeApplyResult(true,
                        "Applied the reviewed PaRuX task changes to the original repository as uncommitted local changes. No commit, push or rebase was performed."
                        + (undoId == null ? string.Empty : " You can undo exactly these changes while the applied lines are still in the files and the commit has not changed."),
                        changedFiles, Bound(stat.Output.Trim(), 2_000), UndoId: undoId);
                }
                finally
                {
                    try { if (File.Exists(patch)) File.Delete(patch); } catch { }
                }
            }
            finally
            {
                foreach (string relative in intentAdded)
                {
                    try { _ = await GitAsync(worktree, CancellationToken.None, "reset", "--", relative).ConfigureAwait(false); }
                    catch { }
                }
            }
        }


        // ---- Undo of an applied task patch -------------------------------------------------------------------------
        // The applied patch is kept under PaRuX state. Undo reverses exactly that patch, only when `git apply --reverse --check`
        // proves the files still hold the applied content; otherwise nothing is touched. It never commits or discards other edits.

        private const int MaxUndoRecordsPerRepository = 5;
        private const int MaxUndoRecords = 40;
        private const long MaxKeptPatchBytes = 32L * 1024 * 1024;
        private static readonly TimeSpan UndoRetention = TimeSpan.FromDays(30);

        private sealed record UndoRecord(string Id, string Repository, DateTime AppliedUtc, bool NormalizeLineEndings, string? Head = null, string? TaskId = null);

        private static string UndoDirectory(string? stateDirectory) =>
            Path.Combine(stateDirectory ?? AppPaths.CodingAgentStateDir, "apply-undo");

        private static string? TryRecordUndo(string? stateDirectory, string repository, string patchPath, bool normalize, string? head, string? taskId = null)
        {
            try
            {
                // A patch above the cap is not kept (the apply itself already succeeded); the card then simply offers no undo.
                if (new FileInfo(patchPath).Length > MaxKeptPatchBytes) return null;
                string dir = UndoDirectory(stateDirectory);
                Directory.CreateDirectory(dir);
                string id = Guid.NewGuid().ToString("N");
                string temp = Path.Combine(dir, id + ".patch.tmp");
                File.Copy(patchPath, temp, overwrite: true);
                File.Move(temp, Path.Combine(dir, id + ".patch"), overwrite: true);
                var record = new UndoRecord(id, repository, DateTime.UtcNow, normalize, head, string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim());
                try { File.WriteAllText(Path.Combine(dir, id + ".json"), System.Text.Json.JsonSerializer.Serialize(record)); }
                catch { DeleteUndo(dir, id); throw; }
                PruneUndo(dir);
                return id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        private static List<UndoRecord> ReadUndoRecords(string dir)
        {
            var list = new List<UndoRecord>();
            if (!Directory.Exists(dir)) return list;
            foreach (string json in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    UndoRecord? record = System.Text.Json.JsonSerializer.Deserialize<UndoRecord>(File.ReadAllText(json));
                    if (record != null && record.Id is { Length: 32 } && !string.IsNullOrEmpty(record.Repository)
                        && record.Id.All(c => char.IsAsciiHexDigitLower(c))
                        && File.Exists(Path.Combine(dir, record.Id + ".patch"))) list.Add(record);
                }
                catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
            }
            return list.OrderByDescending(r => r.AppliedUtc).ToList();
        }

        private static void PruneUndo(string dir)
        {
            List<UndoRecord> all = ReadUndoRecords(dir);
            var perRepository = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            foreach (UndoRecord r in all)   // newest first
            {
                perRepository.TryGetValue(r.Repository, out int n);
                perRepository[r.Repository] = n + 1;
                if (++total > MaxUndoRecords || n + 1 > MaxUndoRecordsPerRepository || DateTime.UtcNow - r.AppliedUtc > UndoRetention)
                    DeleteUndo(dir, r.Id);
            }
            // Orphans: a patch or temp copy without a readable record (failed write, corrupt json), older than a day.
            HashSet<string> known = ReadUndoRecords(dir).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                bool ours = name.Length > 32 && name[..32].All(c => char.IsAsciiHexDigitLower(c))
                    && (name.EndsWith(".patch", StringComparison.Ordinal) || name.EndsWith(".json", StringComparison.Ordinal)
                        || name.EndsWith(".patch.tmp", StringComparison.Ordinal));
                if (!ours) continue;   // never touch a file PaRuX did not write
                string id = name[..32];
                if (known.Contains(id)) continue;
                try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(1)) File.Delete(file); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static void DeleteUndo(string dir, string id)
        {
            foreach (string ext in new[] { ".json", ".patch" })
            {
                try { File.Delete(Path.Combine(dir, id + ext)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>The newest kept patch for <paramref name="repositoryRoot"/>, or null.</summary>
        public static string? LatestUndoId(string repositoryRoot, string? undoStateDirectory = null) =>
            ReadUndoRecords(UndoDirectory(undoStateDirectory))
                .FirstOrDefault(r => PathEquals(r.Repository, repositoryRoot))?.Id;

        /// <summary>All kept apply-undo ids recorded for <paramref name="taskId"/>, newest first.</summary>
        public static IReadOnlyList<string> UndoIdsForTask(string? taskId, string? undoStateDirectory = null)
        {
            if (string.IsNullOrWhiteSpace(taskId)) return Array.Empty<string>();
            return ReadUndoRecords(UndoDirectory(undoStateDirectory))
                .Where(r => string.Equals(r.TaskId, taskId.Trim(), StringComparison.Ordinal))
                .Select(r => r.Id)
                .ToList();
        }

        /// <summary>
        /// Reverses one kept patch for a conversation file rewind and captures the exact patch bytes so "Undo last rewind"
        /// can re-apply it cleanly. Refuses honestly without touching any file if HEAD moved or the user edited any applied file.
        /// </summary>
        public static async Task<CodeWorktreeRewindResult> ReverseForRewindAsync(
            string undoId, CancellationToken ct, string? undoStateDirectory = null)
        {
            if (string.IsNullOrEmpty(undoId) || undoId.Length != 32 || !undoId.All(c => char.IsAsciiHexDigitLower(c)))
                return new CodeWorktreeRewindResult(false, "That applied change is not known. Nothing was changed.");
            string dir = UndoDirectory(undoStateDirectory);
            UndoRecord? record = ReadUndoRecords(dir).FirstOrDefault(r => r.Id == undoId);
            if (record == null)
                return new CodeWorktreeRewindResult(false, "That applied change is no longer available to rewind. Nothing was changed.");
            if (!Directory.Exists(record.Repository))
                return new CodeWorktreeRewindResult(false, "The project folder no longer exists. Nothing was changed.");
            string patch = Path.Combine(dir, record.Id + ".patch");
            if (!File.Exists(patch))
                return new CodeWorktreeRewindResult(false, "The kept patch is missing. Nothing was changed.");

            byte[] patchBytes = await File.ReadAllBytesAsync(patch, ct).ConfigureAwait(false);
            IReadOnlyList<string> paths = ExtractPatchPaths(patchBytes);

            if (record.Head != null)
            {
                GitResult head = await GitAsync(record.Repository, ct, "rev-parse", "HEAD").ConfigureAwait(false);
                if (!head.Ok)
                    return new CodeWorktreeRewindResult(false,
                        "PaRuX could not read the project's current commit, so it cannot rewind safely. Nothing was changed.",
                        paths, RefusedHeadChanged: true);
                if (!string.Equals(head.Output.Trim(), record.Head, StringComparison.Ordinal))
                    return new CodeWorktreeRewindResult(false,
                        "The project is now on a different commit than when the changes were applied (for example you committed them). Nothing was changed.",
                        paths, RefusedHeadChanged: true);
            }

            string[] Exact(params string[] a) => new[] { "-c", "core.autocrlf=false" }.Concat(a).ToArray();
            bool exactMode = (await GitAsync(record.Repository, ct, Exact("apply", "--reverse", "--check", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false)) is { Ok: true, TimedOut: false };
            string[] Args(params string[] a) => exactMode ? Exact(a) : record.NormalizeLineEndings ? NormalizedApplyArguments(a) : a;
            GitResult check = await GitAsync(record.Repository, ct, Args("apply", "--reverse", "--check", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false);
            if (check.TimedOut)
                return new CodeWorktreeRewindResult(false, "Git did not answer in time. Nothing was changed; try again.", paths);
            if (!check.Ok)
                return new CodeWorktreeRewindResult(false,
                    "The applied files were edited since, so PaRuX cannot rewind those changes safely. Nothing was changed. " + Bound(check.Error, 600),
                    paths, RefusedModifiedByUser: true);

            GitResult reverse = await GitAsync(record.Repository, CancellationToken.None, Args("apply", "--reverse", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false);
            if (!reverse.Ok || reverse.TimedOut)
                return new CodeWorktreeRewindResult(false,
                    "Git could not reverse the changes after the check passed. Inspect the project before retrying: " + Bound(reverse.Error, 600),
                    paths);

            GitResult forward = await GitAsync(record.Repository, CancellationToken.None, Args("apply", "--check", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false);
            if (!forward.Ok)
                return new CodeWorktreeRewindResult(false,
                    "The rewind ran but PaRuX could not confirm it. Inspect the project; the kept patch was not deleted.",
                    paths);

            DeleteUndo(dir, record.Id);
            var undoToken = new CodeWorktreeRewindUndo(
                record.TaskId ?? string.Empty, record.Repository, patchBytes, record.NormalizeLineEndings,
                record.Head, record.Id, undoStateDirectory);
            return new CodeWorktreeRewindResult(true, "Rewound the applied task changes. Other local edits were not touched.", paths, Undo: undoToken);
        }

        /// <summary>
        /// Re-applies a patch that <see cref="ReverseForRewindAsync"/> reversed (used by "Undo last rewind").
        /// Refuses honestly without touching any file if HEAD moved or the user edited those files after the rewind.
        /// </summary>
        public static async Task<CodeWorktreeRewindResult> ReapplyAfterRewindUndoAsync(
            CodeWorktreeRewindUndo token, CancellationToken ct)
        {
            if (token == null || token.PatchBytes == null || token.PatchBytes.Length == 0)
                return new CodeWorktreeRewindResult(false, "No rewound patch is available to restore.");
            IReadOnlyList<string> paths = ExtractPatchPaths(token.PatchBytes);
            if (!Directory.Exists(token.Repository))
                return new CodeWorktreeRewindResult(false, "The project folder no longer exists. Nothing was changed.", paths);

            if (token.Head != null)
            {
                GitResult head = await GitAsync(token.Repository, ct, "rev-parse", "HEAD").ConfigureAwait(false);
                if (!head.Ok || !string.Equals(head.Output.Trim(), token.Head, StringComparison.Ordinal))
                    return new CodeWorktreeRewindResult(false,
                        "The project moved to a different commit after the rewind, so PaRuX did not re-apply the patch.",
                        paths, RefusedHeadChanged: true);
            }

            string patchDir = Path.Combine(token.UndoStateDirectory ?? AppPaths.CodingAgentStateDir, "apply-patches");
            Directory.CreateDirectory(patchDir);
            string tempPatch = Path.Combine(patchDir, "rewind-undo-" + Guid.NewGuid().ToString("N") + ".patch");
            try
            {
                await File.WriteAllBytesAsync(tempPatch, token.PatchBytes, ct).ConfigureAwait(false);
                bool exactLineEndings = (await GitAsync(token.Repository, ct, "-c", "core.autocrlf=false",
                    "apply", "--check", "--binary", "--whitespace=nowarn", tempPatch).ConfigureAwait(false)) is { Ok: true, TimedOut: false };
                GitResult check = await GitAsync(token.Repository, ct,
                    "apply", "--check", "--binary", "--whitespace=nowarn", tempPatch).ConfigureAwait(false);
                if (exactLineEndings && !check.Ok) check = new GitResult(0, string.Empty, string.Empty);
                bool normalize = token.NormalizeLineEndings;
                if (!check.Ok && !check.TimedOut)
                {
                    GitResult normalized = await GitAsync(token.Repository, ct, NormalizedApplyArguments(
                        "apply", "--check", "--binary", "--whitespace=nowarn", tempPatch)).ConfigureAwait(false);
                    if (normalized.Ok)
                    {
                        check = normalized;
                        normalize = true;
                    }
                }
                if (check.TimedOut)
                    return new CodeWorktreeRewindResult(false, "Git did not answer in time. Nothing was changed.", paths);
                if (!check.Ok)
                    return new CodeWorktreeRewindResult(false,
                        "The files were modified after the rewind, so PaRuX did not overwrite your edits. " + Bound(check.Error, 600),
                        paths, RefusedModifiedByUser: true);

                GitResult apply = await GitAsync(token.Repository, CancellationToken.None, exactLineEndings
                    ? new[] { "-c", "core.autocrlf=false", "apply", "--binary", "--whitespace=nowarn", tempPatch }
                    : normalize
                    ? NormalizedApplyArguments("apply", "--binary", "--whitespace=nowarn", tempPatch)
                    : new[] { "apply", "--binary", "--whitespace=nowarn", tempPatch }).ConfigureAwait(false);
                if (!apply.Ok || apply.TimedOut)
                    return new CodeWorktreeRewindResult(false,
                        "Git could not re-apply the patch during undo: " + Bound(apply.Error, 600), paths);
                if (!await IsPatchAppliedAsync(token.Repository, tempPatch, normalize).ConfigureAwait(false))
                    return new CodeWorktreeRewindResult(false,
                        "The undo apply returned success but could not be verified.", paths);

                TryRecordUndo(token.UndoStateDirectory, token.Repository, tempPatch, normalize, token.Head,
                    string.IsNullOrWhiteSpace(token.TaskId) ? null : token.TaskId);
                return new CodeWorktreeRewindResult(true, "Restored the agent's applied changes.", paths);
            }
            finally
            {
                try { if (File.Exists(tempPatch)) File.Delete(tempPatch); } catch { }
            }
        }

        internal static IReadOnlyList<string> ExtractPatchPaths(byte[] patchBytes)
        {
            var paths = new List<string>();
            if (patchBytes == null || patchBytes.Length == 0) return paths;
            string text = new UTF8Encoding(false).GetString(patchBytes);
            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (!line.StartsWith("diff --git ", StringComparison.Ordinal)) continue;
                int bIndex = line.LastIndexOf(" b/", StringComparison.Ordinal);
                if (bIndex > 0 && bIndex + 3 < line.Length)
                {
                    string rel = line[(bIndex + 3)..].Trim().Trim('"');
                    if (rel.Length > 0 && !paths.Contains(rel, StringComparer.OrdinalIgnoreCase))
                        paths.Add(rel);
                }
            }
            if (paths.Count == 0) paths.Add("*");
            return paths;
        }

        /// <summary>
        /// Reverses one kept patch. Refuses (changing nothing) when the id is unknown, the repository is gone, or any applied file was
        /// edited since, because the reverse check would then fail. On success the kept patch is removed.
        /// </summary>
        public static async Task<CodeApplyResult> UndoAsync(string undoId, CancellationToken ct, string? undoStateDirectory = null)
        {
            if (string.IsNullOrEmpty(undoId) || undoId.Length != 32 || !undoId.All(c => char.IsAsciiHexDigitLower(c)))
                return new CodeApplyResult(false, "That applied change is not known. Nothing was changed.");
            string dir = UndoDirectory(undoStateDirectory);
            UndoRecord? record = ReadUndoRecords(dir).FirstOrDefault(r => r.Id == undoId);
            if (record == null) return new CodeApplyResult(false, "That applied change is no longer available to undo. Nothing was changed.");
            if (!Directory.Exists(record.Repository))
                return new CodeApplyResult(false, "The project folder no longer exists. Nothing was changed.");
            string patch = Path.Combine(dir, record.Id + ".patch");

            // If the project moved to another commit (the owner committed the applied changes, switched branch), reversing the
            // working tree would leave Git's history and files out of step: refuse and let the owner decide.
            if (record.Head != null)
            {
                GitResult head = await GitAsync(record.Repository, ct, "rev-parse", "HEAD").ConfigureAwait(false);
                if (!head.Ok)
                    return new CodeApplyResult(false, "PaRuX could not read the project's current commit, so it cannot undo safely. Nothing was changed.");
                if (!string.Equals(head.Output.Trim(), record.Head, StringComparison.Ordinal))
                    return new CodeApplyResult(false,
                        "The project is now on a different commit than when the changes were applied (for example you committed them). Nothing was changed.");
            }

            // Prefer a byte-exact restore: with core.autocrlf=false Git writes back the original line endings (an LF file stays LF).
            // Windows Git defaults to autocrlf=true, which would rewrite the restored lines as CRLF and leave a phantom "modified" file.
            // Working files that really are CRLF fail that check, and then the mode recorded at apply time is used.
            string[] Exact(params string[] a) => new[] { "-c", "core.autocrlf=false" }.Concat(a).ToArray();
            bool exactMode = (await GitAsync(record.Repository, ct, Exact("apply", "--reverse", "--check", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false)) is { Ok: true, TimedOut: false };
            string[] Args(params string[] a) => exactMode ? Exact(a) : record.NormalizeLineEndings ? NormalizedApplyArguments(a) : a;
            GitResult check = await GitAsync(record.Repository, ct, Args("apply", "--reverse", "--check", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false);
            if (check.TimedOut)
                return new CodeApplyResult(false, "Git did not answer in time. Nothing was changed; try again.");
            if (!check.Ok)
                return new CodeApplyResult(false,
                    "The applied files were edited since, so PaRuX cannot undo exactly those changes safely. Nothing was changed. " + Bound(check.Error, 600));

            GitResult reverse = await GitAsync(record.Repository, CancellationToken.None, Args("apply", "--reverse", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false);
            if (!reverse.Ok || reverse.TimedOut)
                return new CodeApplyResult(false,
                    "Git could not reverse the changes after the check passed. Inspect the project before retrying: " + Bound(reverse.Error, 600));
            // The patch must now apply forward again; this proves the reverse really happened.
            GitResult forward = await GitAsync(record.Repository, CancellationToken.None, Args("apply", "--check", "--binary", "--whitespace=nowarn", patch)).ConfigureAwait(false);
            if (!forward.Ok)
                return new CodeApplyResult(false, "The undo ran but PaRuX could not confirm it. Inspect the project; the kept patch was not deleted.");
            DeleteUndo(dir, record.Id);
            return new CodeApplyResult(true, "Undid the applied task changes. Other local edits were not touched.");
        }

        /// <summary>
        /// True only when the exact patch is present in <paramref name="repository"/>: it must
        /// reverse cleanly. Runs uncancellable because it follows a write to the user's tree.
        /// </summary>
        internal static async Task<bool> IsPatchAppliedAsync(string repository, string patch, bool normalizeLineEndings = false)
        {
            string[] arguments = normalizeLineEndings
                ? NormalizedApplyArguments("apply", "--reverse", "--check", "--binary", "--whitespace=nowarn", patch)
                : new[] { "apply", "--reverse", "--check", "--binary", "--whitespace=nowarn", patch };
            GitResult reverseCheck = await GitAsync(repository, CancellationToken.None, arguments).ConfigureAwait(false);
            return reverseCheck.Ok && !reverseCheck.TimedOut;
        }

        private static string[] NormalizedApplyArguments(params string[] arguments) =>
            new[] { "-c", "core.autocrlf=true" }.Concat(arguments).ToArray();

        private static List<string> ParseUntracked(GitResult status)
        {
            if (!status.Ok || string.IsNullOrEmpty(status.Output)) return new List<string>();
            var result = new List<string>();
            foreach (string record in status.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (record.StartsWith("?? ", StringComparison.Ordinal) && record.Length > 3)
                    result.Add(record[3..]);
            }
            return result;
        }

        private static int CountChangedFiles(GitResult status) =>
            !status.Ok || string.IsNullOrWhiteSpace(status.Output)
                ? 0
                : status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

        private static string CanonicalDirectory(string path, string label)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("The " + label + " path is empty.");
            string canonical = Path.GetFullPath(path);
            if (!Directory.Exists(canonical)) throw new DirectoryNotFoundException("The " + label + " directory no longer exists: " + canonical);
            return canonical;
        }

        private static bool PathEquals(string left, string right) =>
            string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private sealed record GitResult(int ExitCode, string Output, string Error, bool TimedOut = false)
        {
            public bool Ok => ExitCode == 0;
        }

        internal sealed record GitProcessRunResult(int ExitCode, string Output, string Error, int ProcessId, bool TimedOut);

        private static async Task<GitResult> GitAsync(string workingDirectory, CancellationToken ct, params string[] arguments)
        {
            // Agent worktrees are sandbox-writable: never run host Git there once its Git link was altered.
            if (!CodingAgentTools.IsTrustedGitWorkingDirectory(workingDirectory, out string untrusted))
                return new GitResult(-1, string.Empty, "git refused: " + untrusted);
            var info = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Git emits UTF-8 paths and messages; the default console code page garbles non-ASCII names.
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            // Match the user's Git and .gitattributes line-ending rules. The task worktree is
            // created with those same settings; overriding them here makes otherwise unchanged
            // CRLF files appear in the task patch and prevents the patch from applying cleanly.
            info.ArgumentList.Add("-C");
            info.ArgumentList.Add(workingDirectory);
            foreach (string argument in arguments) info.ArgumentList.Add(argument);

            GitProcessRunResult result = await RunProcessAsync(info, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return new GitResult(result.ExitCode, result.Output, result.Error, result.TimedOut);
        }

        internal static async Task<GitProcessRunResult> RunProcessAsync(
            ProcessStartInfo info, TimeSpan timeoutDuration, CancellationToken ct)
        {
            if (timeoutDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeoutDuration));
            if (!info.RedirectStandardOutput || !info.RedirectStandardError)
                throw new ArgumentException("Git process output must be redirected so it can be drained.", nameof(info));

            int processId = 0;
            bool processStarted = false;
            Process? process = null;
            Task<string>? stdout = null;
            Task<string>? stderr = null;
            try
            {
                process = new Process { StartInfo = info };
                process.Start();
                processStarted = true;
                processId = process.Id;
                stdout = process.StandardOutput.ReadToEndAsync();
                stderr = process.StandardError.ReadToEndAsync();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(timeoutDuration);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return new GitProcessRunResult(process.ExitCode,
                    await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), processId, TimedOut: false);
            }
            catch (OperationCanceledException)
            {
                if (!processStarted) throw;
                string stopError = await StopAndWaitAsync(process!).ConfigureAwait(false);
                string output = stdout == null ? string.Empty : await stdout.ConfigureAwait(false);
                string error = stderr == null ? string.Empty : await stderr.ConfigureAwait(false);
                if (ct.IsCancellationRequested) throw;
                return new GitProcessRunResult(-1, output,
                    "Git command timed out after " + timeoutDuration.TotalSeconds.ToString("0.###")
                    + " seconds; its process tree was stopped and exited before control returned. "
                    + Bound(stopError + " " + error, 1_000), processId, TimedOut: true);
            }
            catch (Exception ex)
            {
                if (processStarted)
                {
                    _ = await StopAndWaitAsync(process!).ConfigureAwait(false);
                }
                return new GitProcessRunResult(-1, string.Empty, ex.Message, processId, TimedOut: false);
            }
            finally
            {
                process?.Dispose();
            }
        }

        private static async Task<string> StopAndWaitAsync(Process process)
        {
            string error = string.Empty;
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (Exception exception) { error = exception.Message; }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return error;
        }

        private static string Bound(string? value, int max)
        {
            string text = value ?? string.Empty;
            return text.Length <= max ? text : text[..max] + "\n… (truncated)";
        }
    }
}
