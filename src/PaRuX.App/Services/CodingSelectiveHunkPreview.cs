using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>One UI review lifetime, independent of Core's workspace and write authorization.</summary>
    internal sealed class CodingSelectiveHunkReviewOwnership(
        Conversation owner, ChatMessage message, string taskId, object anchor)
    {
        private int _invalidated;

        public void Invalidate() => Interlocked.Exchange(ref _invalidated, 1);

        public bool Matches(Conversation active, object? loadedAnchor) =>
            Volatile.Read(ref _invalidated) == 0
            && ReferenceEquals(owner, active)
            && ReferenceEquals(anchor, loadedAnchor)
            && string.Equals(message.CodeTaskId, taskId, StringComparison.Ordinal)
            && active.Messages.Exists(item => ReferenceEquals(item, message))
            && Volatile.Read(ref _invalidated) == 0;
    }

    internal static class CodingEditorReviewHandoff
    {
        internal enum Outcome { Retired, Unavailable, Opened }

        internal static string? ExactWorktree(string taskId, AgentDesktopWorktreeDto? receipt) =>
            receipt is { WorktreePath: { } path } && !string.IsNullOrWhiteSpace(path)
            && string.Equals(taskId, receipt.TaskId, StringComparison.Ordinal) ? path : null;

        internal static async Task<Outcome> OpenAsync(string taskId, Func<bool> isCurrent,
            Func<string, Task<string?>> readWorktree, Func<string, bool> exists, Func<string, bool> open)
        {
            if (!isCurrent()) return Outcome.Retired;
            string? path = await readWorktree(taskId);
            if (!isCurrent()) return Outcome.Retired;
            bool available = !string.IsNullOrWhiteSpace(path) && exists(path);
            if (!isCurrent()) return Outcome.Retired;
            return available && path is not null && open(path) ? Outcome.Opened : Outcome.Unavailable;
        }
    }

    /// <summary>
    /// An in-memory proposed result, NOT a file mutation or permission to write it.
    /// A real executor must compare the preimage hash again, check workspace containment
    /// and perform the existing approved transactional apply.
    /// </summary>
    public sealed record CodingHunkPreviewResult(
        bool Ready, string? CandidateText, string PreimageSha256,
        string? CandidateSha256, string Explanation);

    public static class CodingSelectiveHunkPreview
    {
        private const int MaximumSourceCharacters = 2_000_000;
        private const int MaximumHunks = 500;

        public static CodingHunkPreviewResult Create(
            string relativePath, string originalText,
            IReadOnlyList<CodingReviewHunk> hunks,
            IReadOnlyList<CodingReviewChoice> decisions)
        {
            ArgumentNullException.ThrowIfNull(originalText);
            ArgumentNullException.ThrowIfNull(hunks);
            ArgumentNullException.ThrowIfNull(decisions);

            string preimage = Hash(originalText);
            CodingHunkPreviewResult Refuse(string message) => new(false, null, preimage, null, message);

            if (!CodingHunkReviewDiffReader.SafePath(relativePath))
                return Refuse("Select one safe workspace-relative file path.");
            if (originalText.Length > MaximumSourceCharacters || hunks.Count > MaximumHunks)
                return Refuse("File or diff is too large for a selective preview.");
            if (!TrySelectNewline(originalText, out string newline))
                return Refuse("Mixed or unsupported line endings need manual review.");

            if (hunks.Any(hunk => hunk.HasExplicitCrLf) && newline == "\n")
            {
                if (originalText.Contains('\n'))
                    return Refuse("The reviewed CRLF differs from the original file line endings; use full-file review.");
                newline = "\r\n"; // An empty or unterminated preimage has no existing delimiter to preserve.
            }

            CodingHunkApplyPlan plan = CodingHunkReviewPlanner.Plan(hunks, decisions);
            if (!plan.Ready) return Refuse(plan.Explanation);
            if (hunks.Any(h => !string.Equals(h.RelativePath, relativePath, StringComparison.Ordinal)))
                return Refuse("A selective preview must contain changes for exactly one file.");

            bool trailingNewline = originalText.EndsWith("\n", StringComparison.Ordinal);
            string normalized = originalText.Replace("\r\n", "\n", StringComparison.Ordinal);
            string[] contents = normalized.Length == 0 ? [] : normalized.Split('\n');
            int originalCount = trailingNewline ? contents.Length - 1 : contents.Length;
            var originalLines = new Line[originalCount];
            for (int j = 0; j < originalCount; j++)
                originalLines[j] = new(contents[j], j < originalCount - 1 || trailingNewline);

            var output = new List<Line>();
            var accepted = new HashSet<string>(plan.Accepted.Select(h => h.Id), StringComparer.Ordinal);
            int cursor = 0;
            for (int hunkIndex = 0; hunkIndex < hunks.Count; hunkIndex++)
            {
                CodingReviewHunk hunk = hunks[hunkIndex];
                if (hunk.OldStart < 0 || hunk.OldCount < 0 || hunk.NewCount < 0)
                    return Refuse("Unsupported hunk range.");
                int start = hunk.OldCount == 0 ? hunk.OldStart : hunk.OldStart - 1;
                if (start < cursor || start > originalCount || hunk.OldCount > originalCount - start)
                    return Refuse("Overlapping or out-of-range hunks.");

                var expected = new List<Line>();
                var replacement = new List<Line>();
                char previous = '\0';
                foreach (string line in hunk.Text.Split('\n'))
                {
                    if (line == CodingHunkReviewPlanner.NoFinalNewline)
                    {
                        if (previous == '\0') return Refuse("Detached final-newline marker.");
                        if ((previous is ' ' or '-' ? expected[^1] : replacement[^1]).Text.Length == 0)
                            return Refuse("An empty unterminated line cannot be represented.");
                        if (previous is ' ' or '-') expected[^1] = expected[^1] with { Terminated = false };
                        if (previous is ' ' or '+') replacement[^1] = replacement[^1] with { Terminated = false };
                        previous = '\0';
                        continue;
                    }
                    if (line.Length == 0) return Refuse("Malformed hunk body.");
                    Line entry = new(line.Substring(1), true);
                    switch (line[0])
                    {
                        case ' ': expected.Add(entry); replacement.Add(entry); break;
                        case '-': expected.Add(entry); break;
                        case '+': replacement.Add(entry); break;
                        default: return Refuse("Unsupported diff operation.");
                    }
                    previous = line[0];
                }
                if (expected.Count != hunk.OldCount || replacement.Count != hunk.NewCount)
                    return Refuse("Hunk line counts are inconsistent.");
                for (int j = 0; j < expected.Count; j++)
                    if (originalLines[start + j] != expected[j])
                        return Refuse("File changed since the diff was prepared; refresh the review.");

                int end = start + hunk.OldCount;
                for (int j = 0; j < replacement.Count; j++)
                    if (!replacement[j].Terminated &&
                        (j != replacement.Count - 1 || end != originalCount || hunkIndex != hunks.Count - 1))
                        return Refuse("A missing final newline cannot precede other result lines.");

                output.AddRange(originalLines.Skip(cursor).Take(start - cursor));
                output.AddRange(accepted.Contains(hunk.Id) ? replacement : expected);
                cursor = end;
            }
            output.AddRange(originalLines.Skip(cursor));
            var candidateText = new StringBuilder();
            for (int j = 0; j < output.Count; j++)
            {
                if (!output[j].Terminated && j != output.Count - 1)
                    return Refuse("A missing final newline cannot precede other result lines.");
                candidateText.Append(output[j].Text);
                if (output[j].Terminated) candidateText.Append(newline);
            }

            string candidate = candidateText.ToString();
            if (candidate.Length > MaximumSourceCharacters * 2)
                return Refuse("Result exceeds the preview size limit.");
            return new(true, candidate, preimage, Hash(candidate),
                "Preview only. Re-check the source hash and approval before a transactional write.");
        }

        private readonly record struct Line(string Text, bool Terminated);

        // A reconstruction uses one delimiter. Do not normalize untouched
        // lines of a mixed file as a side effect of accepting a single hunk.
        private static bool TrySelectNewline(string text, out string newline)
        {
            newline = "\n";
            bool seenLf = false, seenCrLf = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n') seenLf = true;
                else if (text[i] == '\r')
                {
                    if (i + 1 == text.Length || text[i + 1] != '\n') return false;
                    seenCrLf = true;
                    i++;
                }
                if (seenLf && seenCrLf) return false;
            }
            if (seenCrLf) newline = "\r\n";
            return true;
        }

        public static bool PreimageMatches(string? expectedSha256, string? actualText) =>
            actualText is not null && expectedSha256 is { Length: 64 }
            && string.Equals(expectedSha256, Hash(actualText), StringComparison.OrdinalIgnoreCase);

        private static string Hash(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
