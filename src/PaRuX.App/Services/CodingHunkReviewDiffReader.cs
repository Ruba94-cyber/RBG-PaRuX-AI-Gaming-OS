using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services
{
    /// <summary>
    /// Read-only, tracked-text-file diff retrieval from the existing trusted
    /// coding task worktree. This does not use git add, checkout, apply, hooks,
    /// external diff tools, textconv, commits or any mutation of the user tree.
    /// Git stdout is bounded after capture by the existing host Git runner.
    /// </summary>
    public sealed record CodingHunkDiffRead(
        bool Ready, string Explanation, string? Diff,
        IReadOnlyList<CodingReviewHunk> Hunks);

    public static class CodingHunkReviewDiffReader
    {
        public const int MaximumFiles = 100;
        private const int MaximumDiffLength = 2_000_000;

        internal sealed record ChangedPathReview(IReadOnlyList<string> Paths, IReadOnlyList<string> OrdinarySpacedPaths)
        {
            internal int FullFileOnlyCount => OrdinarySpacedPaths.Count;
        }

        public static IReadOnlyList<string>? ParsePathList(string? nameOnlyZ) =>
            InspectPathList(nameOnlyZ)?.Paths;

        internal static ChangedPathReview? InspectPathList(string? nameOnlyZ)
        {
            if (nameOnlyZ is null || nameOnlyZ.Length > 65536)
                return null;
            if (nameOnlyZ.Length == 0) return new(Array.Empty<string>(), Array.Empty<string>());
            if (nameOnlyZ[^1] != '\0') return null;
            // Validate the entire manifest before offering any subsets. An empty
            // record or a collision across even omitted rows makes it ambiguous.
            string[] paths = nameOnlyZ[..^1].Split('\0');
            if (paths.Length > MaximumFiles || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
                return null;
            var eligible = new List<string>(paths.Length);
            var spaced = new List<string>();
            foreach (string path in paths)
            {
                if (SafePath(path)) eligible.Add(path);
                else if (IsOrdinarySpacedPath(path)) spaced.Add(path);
                else return null;
            }
            return new(eligible.AsReadOnly(), spaced.AsReadOnly());
        }

        // Do not admit a spaced name for selective review/apply. Merely recognize
        // a narrowly bounded ordinary spelling and omit it without hiding other
        // manifest defects (e.g. leading/trailing whitespace or case collisions).
        internal static bool IsOrdinarySpacedPath(string path) =>
            path.Contains(' ') && SafePath(path.Replace(' ', '_'))
            && path.Split('/').All(part => part[0] != ' ' && part[^1] != ' '
                && part.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')' or '[' or ']')
                && !PaRuX.Contracts.AgentRepositoryAliasValidation.IsWindowsReservedDeviceName(
                    part.Split('.')[0].TrimEnd(' ')));

        public static async Task<IReadOnlyList<string>?> ChangedPathsAsync(
            string worktree, CancellationToken ct) =>
            (await InspectChangedPathsAsync(worktree, ct).ConfigureAwait(false))?.Paths;

        internal static async Task<ChangedPathReview?> InspectChangedPathsAsync(
            string worktree, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(worktree) || !Directory.Exists(worktree))
                return null;
            (int exit, string listing) = await CodingAgentTools.RunGitReviewDiffAsync(
                worktree, ct, "--name-only", "-z", "--no-renames", "HEAD", "--")
                .ConfigureAwait(false);
            return exit == 0 ? InspectPathList(listing) : null;
        }

        public static Task<CodingHunkDiffRead> ReadAsync(
            string worktree, string relativePath, CancellationToken ct) =>
            ReadTrackedFileAsync(worktree, relativePath, allowReadOnlySpacedPath: false, ct);

        internal static Task<CodingHunkDiffRead> ReadPublishedFindingAsync(
            string worktree, string relativePath, CancellationToken ct) =>
            ReadTrackedFileAsync(worktree, relativePath, allowReadOnlySpacedPath: true, ct);

        private static async Task<CodingHunkDiffRead> ReadTrackedFileAsync(
            string worktree, string relativePath, bool allowReadOnlySpacedPath, CancellationToken ct)
        {
            CodingHunkDiffRead Refuse(string why) =>
                new(false, why, null, Array.Empty<CodingReviewHunk>());
            bool spaced = allowReadOnlySpacedPath && IsOrdinarySpacedPath(relativePath);
            string[]? arguments = spaced ? ExactLiteralDiffArguments(relativePath) : ExactFileDiffArguments(relativePath);
            if (arguments is null)
                return Refuse("Select one safe, tracked file in the coding task worktree.");
            ChangedPathReview? manifest = await InspectChangedPathsAsync(worktree, ct).ConfigureAwait(false);
            IReadOnlyList<string>? changed = spaced ? manifest?.OrdinarySpacedPaths : manifest?.Paths;
            if (changed is null)
                return Refuse("Could not obtain a complete bounded list of changed tracked files.");
            if (!changed.Contains(relativePath, StringComparer.Ordinal))
                return Refuse("The file is not a current tracked change in this task.");
            (int exit, string diff) = await CodingAgentTools.RunGitReviewDiffAsync(
                worktree, ct, arguments)
                .ConfigureAwait(false);
            if (exit != 0 || string.IsNullOrWhiteSpace(diff) || diff.Length > MaximumDiffLength)
                return Refuse("The selected file has no bounded text diff.");
            try
            {
                IReadOnlyList<CodingReviewHunk> hunks = spaced
                    ? CodingHunkReviewPlanner.ParseExactSpacedFileForReadOnlyReview(diff, relativePath)
                    : CodingHunkReviewPlanner.Parse(diff);
                if (hunks.Count == 0 || hunks.Any(h => !string.Equals(h.RelativePath,
                    relativePath, StringComparison.Ordinal)))
                    return Refuse("The Git diff contains unsupported changes or another file.");
                return new(true, "Review every changed block before continuing.", diff, hunks);
            }
            catch (FormatException)
            {
                return Refuse("This file has a binary, renamed, new/deleted or unsupported diff; use full-file review.");
            }
        }

        // Read-only display admission. The picker can be open while another
        // operation edits the task worktree or retires its Core verification.
        // Bound every re-entry to one repeated read bracketed by observations.
        internal static async Task<bool> ConfirmVerifiedDisplayAsync(
            CodingHunkDiffRead first, string path, string verified,
            Func<bool> isCurrent,
            Func<Task<(bool Approved, string? VerifiedFingerprint)>> readCoreVerification,
            Func<Task<string?>> captureWorkspace,
            Func<Task<CodingHunkDiffRead>> repeatDiff)
        {
            if (!isCurrent() || !first.Ready || string.IsNullOrEmpty(first.Diff)
                || first.Hunks.Count is < 1 or > 40
                || first.Hunks.Any(hunk => !string.Equals(hunk.RelativePath, path, StringComparison.Ordinal)))
                return false;

            (bool approved, string? currentReceipt) = await readCoreVerification();
            if (!isCurrent() || !approved
                || !CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(verified, currentReceipt))
                return false;

            string? before = await captureWorkspace();
            if (!isCurrent() || !CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(verified, before))
                return false;

            CodingHunkDiffRead repeated = await repeatDiff();
            if (!isCurrent() || !repeated.Ready
                || !string.Equals(first.Diff, repeated.Diff, StringComparison.Ordinal)
                || !first.Hunks.SequenceEqual(repeated.Hunks))
                return false;

            string? after = await captureWorkspace();
            return isCurrent() && CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(verified, after);
        }

        internal static string[]? ExactFileDiffArguments(string relativePath) =>
            SafePath(relativePath) ? ExactLiteralDiffArguments(relativePath) : null;

        // "--" ends options but does not disable Git pathspec patterns. Keep the
        // admitted path literal (including spaces/brackets) and worktree-relative.
        private static string[] ExactLiteralDiffArguments(string relativePath) =>
            ["--no-renames", "--unified=3", "HEAD", "--", ":(top,literal)" + relativePath];

        public static bool SafePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 512
                || path.StartsWith("/", StringComparison.Ordinal)
                || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl))
                return false;
            return path.Split('/').All(part => part.Length > 0
                && part[^1] != '.' // A trailing period is not a distinct Win32 name.
                && part is not ("." or "..")
                && !part.Any(char.IsWhiteSpace)
                && !string.Equals(part, ".git", StringComparison.OrdinalIgnoreCase));
        }
    }
}
