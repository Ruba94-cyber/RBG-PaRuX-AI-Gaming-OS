using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace PaRuX.Services
{
    public enum CodingHunkDecision { Pending, Accept, Reject }

    /// <summary>A display-only hunk. Its content is untrusted diff text, never an executable patch.</summary>
    public sealed record CodingReviewHunk(
        string Id, string RelativePath, int OldStart, int OldCount,
        int NewStart, int NewCount, string Header, string Text)
    {
        internal bool HasExplicitCrLf { get; init; }
        internal bool? SavedExecutableAfterChange { get; init; }
    }

    public sealed record CodingReviewChoice(string HunkId, CodingHunkDecision Decision);

    public sealed record CodingHunkApplyPlan(
        IReadOnlyList<CodingReviewHunk> Accepted,
        IReadOnlyList<CodingReviewHunk> Rejected,
        bool Ready, string Explanation);

    /// <summary>
    /// Per-hunk review data for the existing CodingTaskReviewModel workflow.
    /// No file is modified: a future executor must re-read its trusted preimage,
    /// validate paths, acquire the one-shot approval and apply transactionally.
    /// </summary>
    public static class CodingHunkReviewPlanner
    {
        private static readonly Regex Header = new(
            @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex OrdinaryIndex = new(
            @"\Aindex [a-f0-9]{4,64}\.\.[a-f0-9]{4,64} (?:100644|100755)\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex LifecycleIndex = new(
            @"\Aindex ([a-f0-9]{4,64})\.\.([a-f0-9]{4,64})\z",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private enum SavedFileLifecycle { Existing, Added, Removed }

        // A decoded path remains display-only. The raw quoted tokens must
        // independently identify every saved header and file marker.
        private sealed record SavedQuotedPath(string Path, string OldToken, string NewToken)
        {
            internal string Header => "diff --git " + OldToken + " " + NewToken;
        }

        private const int MaximumReviewHunks = 500;
        private const int MaximumPreviewCharacters = 32_000;

        internal const string NoFinalNewline = @"\ No newline at end of file";

        public static IReadOnlyList<CodingReviewHunk> Parse(string? unifiedDiff) => ParseCore(unifiedDiff, null);

        internal static IReadOnlyList<CodingReviewHunk> ParseExactSpacedFileForReadOnlyReview(
            string unifiedDiff, string path)
        {
            if (!CodingHunkReviewDiffReader.IsOrdinarySpacedPath(path))
                throw new FormatException("The exact filename is not eligible for this read-only diff.");
            return ParseCore(unifiedDiff, path);
        }

        private static IReadOnlyList<CodingReviewHunk> ParseCore(string? unifiedDiff, string? exactSpacedPath,
            bool allowSavedLifecycle = false, SavedQuotedPath? quoted = null)
        {
            if (string.IsNullOrWhiteSpace(unifiedDiff)) return Array.Empty<CodingReviewHunk>();
            if (unifiedDiff.Length > 2_000_000)
                throw new ArgumentOutOfRangeException(nameof(unifiedDiff), "Diff preview too large.");

            // Git terminates each diff record, including the explicit file
            // EOF marker. A last fragment with matching counts is not a
            // complete observation and must not invent a source delimiter.
            if (!unifiedDiff.EndsWith('\n'))
                throw new FormatException("Incomplete final diff record; refresh before reviewing changes.");

            string[] lines = unifiedDiff.Split('\n');
            bool HasCrLf(int i) => i < lines.Length - 1 && lines[i].EndsWith('\r');
            string DisplayLine(int i) => HasCrLf(i) ? lines[i][..^1] : lines[i];
            var result = new List<CodingReviewHunk>();
            var path = string.Empty;
            var oldPath = string.Empty;
            var expectedPath = string.Empty;
            bool insideDiff = false;
            bool priorDiffHasHunk = false, modeDiffHasChangedRow = false;
            bool? savedExecutableAfterChange = null;
            int fileHeaderLine = -1;
            bool indexSeen = false, fileHasLf = false, fileHasCrLf = false;
            SavedFileLifecycle lifecycle = SavedFileLifecycle.Existing;
            long oldEnd = 0, newEnd = 0;
            bool oldEof = false, newEof = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = DisplayLine(i);
                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    if (insideDiff && (exactSpacedPath is not null || quoted is not null))
                        throw new FormatException("Only the exact requested Git file is allowed.");
                    if (insideDiff && (!priorDiffHasHunk || (savedExecutableAfterChange is not null && !modeDiffHasChangedRow)))
                        throw new FormatException("A changed file has no reviewable text hunks.");
                    priorDiffHasHunk = modeDiffHasChangedRow = false;
                    savedExecutableAfterChange = null;
                    fileHeaderLine = i;
                    indexSeen = false;
                    lifecycle = SavedFileLifecycle.Existing;
                    fileHasLf = fileHasCrLf = false;
                    oldEnd = newEnd = 0;
                    oldEof = newEof = false;
                    path = string.Empty;
                    oldPath = string.Empty;
                    expectedPath = string.Empty; // Never carry identity into the next file.
                    if (quoted is not null)
                    {
                        if (!string.Equals(line, quoted.Header, StringComparison.Ordinal))
                            throw new FormatException("The saved quoted header does not identify the exact requested file.");
                        expectedPath = quoted.Path;
                        insideDiff = true;
                        continue;
                    }
                    if (exactSpacedPath is not null)
                    {
                        if (!string.Equals(line, "diff --git a/" + exactSpacedPath + " b/" + exactSpacedPath, StringComparison.Ordinal))
                            throw new FormatException("The Git diff does not identify the exact requested file.");
                        expectedPath = exactSpacedPath;
                        insideDiff = true;
                        continue;
                    }

                    string spec = line.Substring("diff --git ".Length);
                    int separator = spec.IndexOf(" b/", StringComparison.Ordinal);
                    if (!spec.StartsWith("a/", StringComparison.Ordinal) || separator <= 2)
                        throw new FormatException("Unsupported Git diff file header.");
                    string from = spec.Substring(2, separator - 2);
                    string to = spec.Substring(separator + 3);
                    // Rename, quoted paths, binary diffs and unquoted whitespace are
                    // deliberately unsupported by this preview-only parser.
                    if (!IsSafeRelativePath(from) || !IsSafeRelativePath(to)
                        || !string.Equals(from, to, StringComparison.Ordinal))
                        throw new FormatException("Only unquoted same-file text diffs are supported.");
                    expectedPath = from;
                    insideDiff = true;
                    continue;
                }
                if (allowSavedLifecycle && line is "old mode 100644" or "old mode 100755")
                {
                    bool wasExecutable = line == "old mode 100755";
                    if (!insideDiff || i != fileHeaderLine + 1 || indexSeen
                        || lifecycle != SavedFileLifecycle.Existing || i + 3 >= lines.Length
                        || DisplayLine(i + 1) != (wasExecutable ? "new mode 100644" : "new mode 100755")
                        || !IsSavedLifecycleIndex(DisplayLine(i + 2), SavedFileLifecycle.Existing)
                        || !DisplayLine(i + 3).StartsWith("--- ", StringComparison.Ordinal))
                        throw new FormatException("The saved executable-bit change does not identify a complete ordinary text diff.");
                    // Only the saved read-only parser admits mode metadata. The
                    // same ordinary path and counted hunks are still required.
                    savedExecutableAfterChange = !wasExecutable;
                    indexSeen = true;
                    i += 2;
                    continue;
                }
                if (allowSavedLifecycle && line is "new file mode 100644" or "new file mode 100755"
                    or "deleted file mode 100644" or "deleted file mode 100755")
                {
                    if (!insideDiff || indexSeen || oldPath.Length > 0 || path.Length > 0
                        || lifecycle != SavedFileLifecycle.Existing)
                        throw new FormatException("Unexpected file lifecycle record.");
                    lifecycle = line.StartsWith("new ", StringComparison.Ordinal)
                        ? SavedFileLifecycle.Added : SavedFileLifecycle.Removed;
                    continue;
                }
                if (line.StartsWith("--- a/", StringComparison.Ordinal)
                    || (quoted is not null && line.StartsWith("--- \"a/", StringComparison.Ordinal))
                    || (lifecycle == SavedFileLifecycle.Added && line == "--- /dev/null"))
                {
                    bool absent = line == "--- /dev/null";
                    string candidate = absent ? expectedPath : ReadFileMarker(line, exactSpacedPath, quoted?.OldToken, quoted?.Path);
                    if (!insideDiff || !string.Equals(candidate, expectedPath, StringComparison.Ordinal)
                        || oldPath.Length > 0 || path.Length > 0
                        || absent != (lifecycle == SavedFileLifecycle.Added)
                        || (lifecycle != SavedFileLifecycle.Existing && !indexSeen))
                        throw new FormatException("Unexpected or mismatched original Git file header.");
                    oldPath = candidate;
                    continue;
                }
                if (line.StartsWith("+++ b/", StringComparison.Ordinal)
                    || (quoted is not null && line.StartsWith("+++ \"b/", StringComparison.Ordinal))
                    || (lifecycle == SavedFileLifecycle.Removed && line == "+++ /dev/null"))
                {
                    bool absent = line == "+++ /dev/null";
                    string candidate = absent ? expectedPath : ReadFileMarker(line, exactSpacedPath, quoted?.NewToken, quoted?.Path);
                    if (!insideDiff || !string.Equals(candidate, expectedPath, StringComparison.Ordinal)
                        || !string.Equals(candidate, oldPath, StringComparison.Ordinal)
                        || path.Length > 0 || absent != (lifecycle == SavedFileLifecycle.Removed))
                        throw new FormatException("Unexpected or mismatched destination Git file header.");
                    path = candidate;
                    continue;
                }
                if (line.StartsWith("Binary files ", StringComparison.Ordinal)
                    || line.StartsWith("GIT binary patch", StringComparison.Ordinal)
                    || line.StartsWith("new file mode ", StringComparison.Ordinal)
                    || line.StartsWith("deleted file mode ", StringComparison.Ordinal)
                    || line.StartsWith("rename from ", StringComparison.Ordinal)
                    || line.StartsWith("rename to ", StringComparison.Ordinal)
                    || line.StartsWith("copy from ", StringComparison.Ordinal)
                    || line.StartsWith("copy to ", StringComparison.Ordinal)
                    || line.StartsWith("similarity index ", StringComparison.Ordinal)
                    || line.StartsWith("dissimilarity index ", StringComparison.Ordinal))
                    throw new FormatException("Binary, new/deleted, renamed or copied files require full-file review.");
                // A safe per-hunk preview supports only ordinary Git text metadata.
                // Unknown lines (mode changes, submodules, extra headers) must not be
                // silently ignored while some other hunk is considered reviewable.
                if (line.StartsWith("index ", StringComparison.Ordinal))
                {
                    if (!insideDiff || indexSeen || oldPath.Length > 0 || path.Length > 0
                        || !(lifecycle == SavedFileLifecycle.Existing ? OrdinaryIndex.IsMatch(line)
                            : IsSavedLifecycleIndex(line, lifecycle)))
                        throw new FormatException("Only a single ordinary-file Git index record is supported.");
                    indexSeen = true;
                    continue;
                }
                if (line.Length == 0) continue; // Final split separator / blank diff line.
                if (!line.StartsWith("@@ ", StringComparison.Ordinal))
                    throw new FormatException("Unsupported Git diff metadata; review the entire file.");

                if (result.Count >= MaximumReviewHunks)
                    throw new FormatException("Too many hunks for one interactive review.");
                Match match = Header.Match(line);
                if (!match.Success || path.Length == 0)
                    throw new FormatException("Unsupported or unscoped diff hunk.");
                string oldCountText = match.Groups[2].Success ? match.Groups[2].Value : "1";
                string newCountText = match.Groups[4].Success ? match.Groups[4].Value : "1";
                if (!int.TryParse(match.Groups[1].Value, out int oldStart)
                    || !int.TryParse(oldCountText, out int oldCount)
                    || !int.TryParse(match.Groups[3].Value, out int newStart)
                    || !int.TryParse(newCountText, out int newCount)
                    || !IsRepresentableHunkRange(oldStart, oldCount)
                    || !IsRepresentableHunkRange(newStart, newCount))
                    throw new FormatException("Diff hunk line number is out of range.");

                // A saved new/deleted ordinary text file has exactly one
                // complete hunk. The absent side has no rows, not line zero.
                if (lifecycle != SavedFileLifecycle.Existing && (priorDiffHasHunk
                    || (lifecycle == SavedFileLifecycle.Added
                        ? oldStart != 0 || oldCount != 0 || newStart != 1 || newCount == 0
                        : newStart != 0 || newCount != 0 || oldStart != 1 || oldCount == 0)))
                    throw new FormatException("Saved file lifecycle ranges do not describe the complete file.");

                // Each unlisted gap consists of unchanged lines, so its length must
                // agree on both sides. A zero-count range anchors after the named
                // line; a nonempty range starts at the named one-based line.
                long oldOffset = oldCount == 0 ? oldStart : (long)oldStart - 1;
                long newOffset = newCount == 0 ? newStart : (long)newStart - 1;
                if (oldOffset < oldEnd || newOffset < newEnd || oldOffset - oldEnd != newOffset - newEnd)
                    throw new FormatException("Diff hunks do not describe matching file line ranges.");
                if ((oldEof && oldOffset + oldCount > oldEnd) || (newEof && newOffset + newCount > newEnd))
                    throw new FormatException("Diff range continues beyond a marked end of file.");

                var body = new List<string>();
                int oldLines = 0, newLines = 0;
                bool hasChange = false, hunkHasCrLf = false;
                while (i + 1 < lines.Length)
                {
                    string next = DisplayLine(i + 1);
                    if (next == NoFinalNewline)
                    {
                        if (body.Count == 0 || body[^1] == NoFinalNewline)
                            throw new FormatException("A final-newline marker must follow its exact diff line.");
                        string finalLine = body[^1];
                        bool marksOld = finalLine[0] is ' ' or '-';
                        bool marksNew = finalLine[0] is ' ' or '+';
                        // The marker closes only the corresponding side(s).
                        // A deletion marker may still be followed by added lines.
                        if (finalLine.Length <= 1 || (marksOld && (oldEof || oldLines != oldCount))
                            || (marksNew && (newEof || newLines != newCount)))
                            throw new FormatException("A final-newline marker must end its exact file side.");
                        oldEof |= marksOld;
                        newEof |= marksNew;
                        body.Add(next);
                        i++;
                        continue;
                    }
                    // A deleted line can start "--- " and an added line can start "+++ ".
                    // Treat them as body until the declared counts are satisfied.
                    if (oldLines == oldCount && newLines == newCount)
                    {
                        if (next.Length == 0 || next.StartsWith("@@ ", StringComparison.Ordinal)
                            || next.StartsWith("diff --git ", StringComparison.Ordinal)
                            || next.StartsWith("--- ", StringComparison.Ordinal)
                            || next.StartsWith("+++ ", StringComparison.Ordinal)) break;
                        throw new FormatException("Unexpected diff content after hunk line counts.");
                    }
                    if (next.Length == 0) throw new FormatException("Incomplete diff hunk.");
                    if (next[0] == ' ') { oldLines++; newLines++; }
                    else if (next[0] == '-') { oldLines++; hasChange = true; }
                    else if (next[0] == '+') { newLines++; hasChange = true; }
                    else throw new FormatException("Unsupported diff body.");
                    if (oldLines > oldCount || newLines > newCount)
                        throw new FormatException("Diff body exceeds its declared line counts.");
                    bool crlf = HasCrLf(i + 1);
                    bool missingFinalNewline = i + 2 < lines.Length && DisplayLine(i + 2) == NoFinalNewline;
                    // Git emits source line endings in body records. Do not ignore a
                    // lone CR before an EOF marker or normalize a documented conversion.
                    if (next.Contains('\r') || (missingFinalNewline && crlf))
                        throw new FormatException("Unsupported carriage return in a diff line; use full-file review.");
                    if (!missingFinalNewline && i + 1 < lines.Length - 1)
                    {
                        hunkHasCrLf |= crlf;
                        fileHasCrLf |= crlf;
                        fileHasLf |= !crlf;
                        if (fileHasLf && fileHasCrLf)
                            throw new FormatException("The selected diff mixes line endings; use full-file review.");
                    }
                    body.Add(next);
                    i++;
                }
                if (oldLines != oldCount || newLines != newCount)
                    throw new FormatException("Diff hunk line counts do not match header.");
                if (!hasChange) throw new FormatException("A diff hunk has no changed lines.");
                string id = path + ":" + oldStart + ":" + newStart + ":" + result.Count;
                result.Add(new CodingReviewHunk(id, path, oldStart, oldCount, newStart, newCount,
                    line, string.Join("\n", body))
                    { HasExplicitCrLf = hunkHasCrLf, SavedExecutableAfterChange = savedExecutableAfterChange });
                if (savedExecutableAfterChange is not null && body.Any(row => row.StartsWith('+') || row.StartsWith('-')))
                    modeDiffHasChangedRow = true;
                oldEnd = oldOffset + oldCount;
                newEnd = newOffset + newCount;
                priorDiffHasHunk = true;
            }
            if (insideDiff && (!priorDiffHasHunk || (savedExecutableAfterChange is not null && !modeDiffHasChangedRow)))
                throw new FormatException("The final changed file has no reviewable text hunks.");
            return result;
        }

        private static bool IsSavedLifecycleIndex(string line, SavedFileLifecycle lifecycle)
        {
            var match = LifecycleIndex.Match(line);
            if (!match.Success) return false;
            bool oldAbsent = match.Groups[1].ValueSpan.IndexOfAnyExcept('0') < 0;
            bool newAbsent = match.Groups[2].ValueSpan.IndexOfAnyExcept('0') < 0;
            return oldAbsent == (lifecycle == SavedFileLifecycle.Added)
                && newAbsent == (lifecycle == SavedFileLifecycle.Removed);
        }

        // For zero lines Git names the preceding line, which can be zero.
        // For a nonempty range both endpoints must be one-based Int32 lines.
        private static bool IsRepresentableHunkRange(int start, int count) =>
            count == 0 ? start >= 0 : start > 0 && (long)start + count - 1 <= int.MaxValue;

        public static CodingHunkApplyPlan Plan(
            IReadOnlyList<CodingReviewHunk> hunks, IReadOnlyList<CodingReviewChoice> choices)
        {
            ArgumentNullException.ThrowIfNull(hunks);
            ArgumentNullException.ThrowIfNull(choices);
            var ids = new HashSet<string>(hunks.Select(h => h.Id), StringComparer.Ordinal);
            if (ids.Count != hunks.Count || choices.Count != hunks.Count
                || choices.Any(c => !ids.Contains(c.HunkId))
                || choices.Select(c => c.HunkId).Distinct(StringComparer.Ordinal).Count() != choices.Count)
                return new(Array.Empty<CodingReviewHunk>(), Array.Empty<CodingReviewHunk>(),
                    false, "Every hunk requires exactly one matching review decision.");
            var selected = choices.ToDictionary(c => c.HunkId, c => c.Decision, StringComparer.Ordinal);
            if (selected.Values.Any(v => v == CodingHunkDecision.Pending)
                || selected.Values.Any(v => !Enum.IsDefined(typeof(CodingHunkDecision), v)))
                return new(Array.Empty<CodingReviewHunk>(), Array.Empty<CodingReviewHunk>(),
                    false, "Resolve every hunk before applying.");
            var accepted = hunks.Where(h => selected[h.Id] == CodingHunkDecision.Accept).ToArray();
            var rejected = hunks.Where(h => selected[h.Id] == CodingHunkDecision.Reject).ToArray();
            return new(accepted, rejected, accepted.Length > 0,
                accepted.Length == 0 ? "No accepted changes." :
                "Review complete. Applying requires a fresh preimage check, approval and transactional executor.");
        }

        /// <summary>Returns every added and removed line from the accepted blocks, or nothing.
        /// Result-side ranges describe the accepted subset, not the full task diff.
        /// Unchanged context and Git header labels are excluded; invisible whitespace
        /// and literal backslashes are escaped only for display.</summary>
        public static string? FormatAcceptedChanges(
            IReadOnlyList<CodingReviewHunk> hunks, IReadOnlyList<CodingReviewChoice> choices)
        {
            CodingHunkApplyPlan plan = Plan(hunks, choices);
            if (!plan.Ready || hunks.Count > 40
                || hunks.Any(h => !string.Equals(h.RelativePath, hunks[0].RelativePath, StringComparison.Ordinal)))
                return null;

            var body = new StringBuilder();
            var accepted = new HashSet<string>(plan.Accepted.Select(h => h.Id), StringComparer.Ordinal);
            long acceptedDelta = 0;
            for (int index = 0; index < hunks.Count; index++)
            {
                CodingReviewHunk hunk = hunks[index];
                if (!accepted.Contains(hunk.Id)) continue;
                if (hunk.OldCount < 0 || hunk.NewCount < 0) return null;

                // Match the preview's preimage cursor. An empty Git range names
                // the preceding line (zero at the file start), unlike a nonempty one.
                long sourceOffset = hunk.OldCount == 0 ? hunk.OldStart : (long)hunk.OldStart - 1;
                long resultOffset = sourceOffset + acceptedDelta;
                if (sourceOffset < 0 || resultOffset < 0 || resultOffset + hunk.NewCount > int.MaxValue)
                    return null;
                long resultStart = resultOffset + (hunk.NewCount == 0 ? 0 : 1);
                body.Append(CultureInfo.InvariantCulture,
                    $"#{index + 1}  @@ -{hunk.OldStart},{hunk.OldCount} +{resultStart},{hunk.NewCount} @@");
                acceptedDelta += (long)hunk.NewCount - hunk.OldCount;
                bool hasChange = false;
                bool previousWasChanged = false;
                ReadOnlySpan<char> remaining = hunk.Text.AsSpan();
                while (!remaining.IsEmpty)
                {
                    int newline = remaining.IndexOf('\n');
                    ReadOnlySpan<char> line = newline < 0 ? remaining : remaining[..newline];
                    remaining = newline < 0 ? default : remaining[(newline + 1)..];
                    if (line.SequenceEqual(NoFinalNewline))
                    {
                        if (previousWasChanged) body.Append('\n').Append(NoFinalNewline);
                        previousWasChanged = false;
                        continue;
                    }
                    if (line.IsEmpty || line[0] is not (' ' or '+' or '-')) return null;
                    previousWasChanged = line[0] is '+' or '-';
                    if (!previousWasChanged) continue;
                    body.Append('\n');
                    if (!TryAppendVisibleLine(body, line, leadingMarkers: 1)) return null;
                    hasChange = true;
                }
                if (!hasChange || body.Length >= MaximumPreviewCharacters) return null;
                body.Append('\n');
            }
            return body.ToString();
        }

        public sealed record PickerHunkText(string Header, string Body);

        internal readonly record struct SnapshotBlock(int OriginalIndex, int MatchPosition, int MatchCount);

        internal static string? ReadSnapshotBlockForCopy(IReadOnlyList<PickerHunkText> snapshot,
            IReadOnlyList<int> matches, int? selected)
        {
            if (selected is not int index || index < 0 || index >= snapshot.Count || !matches.Contains(index))
                return null;
            var block = snapshot[index];
            if (block.Header.Length == 0 || block.Body.Length == 0
                || (long)block.Header.Length + block.Body.Length + 1 >= MaximumPreviewCharacters)
                return null;
            return block.Header + "\n" + block.Body;
        }

        // Navigation is confined to the already-filtered snapshot. A retired
        // selected index restarts at the first current match, never a hidden row.
        internal static SnapshotBlock? SelectSnapshotBlock(IReadOnlyList<int> matches, int? selected, int direction)
        {
            if (matches.Count == 0) return null;
            int current = -1;
            for (int i = 0; i < matches.Count; i++)
                if (matches[i] == selected) { current = i; break; }
            int next = current < 0 ? 0 : Math.Clamp(current + Math.Sign(direction), 0, matches.Count - 1);
            return new SnapshotBlock(matches[next], next + 1, matches.Count);
        }

        internal static bool TryParseSnapshotLine(string input, out int line) =>
            int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out line) && line > 0
            && input.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0;

        // Use the original ordinal displayed on the snapshot, not the position
        // within the filtered list. Never jump to a hidden or ambiguous block.
        internal static SnapshotBlock? LocateSnapshotBlockNumber(IReadOnlyList<int> matches, int count, string input)
        {
            if (!TryParseSnapshotLine(input, out int number) || number > count) return null;
            int previous = -1;
            SnapshotBlock? found = null;
            for (int i = 0; i < matches.Count; i++)
            {
                int index = matches[i];
                if (index <= previous || index >= count) return null;
                previous = index;
                if (index == number - 1) found = new SnapshotBlock(index, i + 1, matches.Count);
            }
            return found;
        }

        /// <summary>Returns a single matching block for a one-based line on the chosen snapshot side.
        /// A zero-count range is an insertion/deletion anchor, not a row on that side.</summary>
        internal static SnapshotBlock? LocateSnapshotLine(IReadOnlyList<CodingReviewHunk> snapshot,
            IReadOnlyList<int> matches, int line, bool oldSide)
        {
            if (line <= 0) return null;
            SnapshotBlock? found = null;
            int previousIndex = -1;
            for (int i = 0; i < matches.Count; i++)
            {
                int index = matches[i];
                if (index <= previousIndex || index >= snapshot.Count) return null;
                previousIndex = index;
                CodingReviewHunk hunk = snapshot[index];
                int start = oldSide ? hunk.OldStart : hunk.NewStart;
                int count = oldSide ? hunk.OldCount : hunk.NewCount;
                if (!IsRepresentableHunkRange(start, count)) return null;
                if (count == 0 || line < start || line >= (long)start + count) continue;
                if (found is not null) return null;
                found = new SnapshotBlock(index, i + 1, matches.Count);
            }
            return found;
        }

        /// <summary>Count only actual changed lines in the complete admitted, display-only snapshot.</summary>
        internal static (int Added, int Removed) CountSnapshotChanges(IReadOnlyList<PickerHunkText> hunks)
        {
            int added = 0, removed = 0;
            foreach (var hunk in hunks)
            {
                ReadOnlySpan<char> remaining = hunk.Body.AsSpan();
                while (!remaining.IsEmpty)
                {
                    if (remaining[0] == '+') added++;
                    if (remaining[0] == '-') removed++;
                    int newline = remaining.IndexOf('\n');
                    remaining = newline < 0 ? default : remaining[(newline + 1)..];
                }
            }

            return (added, removed);
        }

        /// <summary>A compact read-only body; context is hidden but change and EOF markers keep their order.</summary>
        internal static string WithoutContext(PickerHunkText hunk)
        {
            var text = new StringBuilder(hunk.Body.Length);
            ReadOnlySpan<char> remaining = hunk.Body.AsSpan();
            bool previousWasChange = false;
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOf('\n');
                ReadOnlySpan<char> line = newline < 0 ? remaining : remaining[..newline];
                bool isChange = !line.IsEmpty && line[0] is '+' or '-';
                if (isChange || (previousWasChange && line.SequenceEqual(NoFinalNewline)))
                {
                    if (text.Length != 0) text.Append('\n');
                    text.Append(line);
                }
                previousWasChange = isChange;
                remaining = newline < 0 ? default : remaining[(newline + 1)..];
            }
            return text.ToString();
        }

        private const int SnapshotNumberWidth = 10;
        private const string SnapshotNumberSeparator = "  | ";
        internal const int MaximumFocusedLineCharacters = 1024;
        internal sealed record NumberedPickerHunk(string WithContext, string ChangesOnly);

        // Focus the exact display row, including unchanged context when the
        // main preview is compact. Never infer a counterpart for an addition
        // or removal and never clip a long line into a misleading full row.
        internal static string? FocusNumberedSnapshotLine(NumberedPickerHunk hunk, int line, bool oldSide)
        {
            if (line <= 0) return null;
            int prefix = 2 * SnapshotNumberWidth + 1;
            int marker = prefix + SnapshotNumberSeparator.Length;
            string? found = null;
            ReadOnlySpan<char> remaining = hunk.WithContext.AsSpan();
            while (!remaining.IsEmpty)
            {
                int end = remaining.IndexOf('\n');
                ReadOnlySpan<char> row = end < 0 ? remaining : remaining[..end];
                remaining = end < 0 ? default : remaining[(end + 1)..];
                if (row.Length <= marker || row[SnapshotNumberWidth] != ' '
                    || !row.Slice(prefix, SnapshotNumberSeparator.Length).SequenceEqual(SnapshotNumberSeparator))
                    return null;
                if (row[marker] is not (' ' or '+' or '-')) continue; // Not a source row (e.g. final newline marker).
                if (!int.TryParse(row.Slice(oldSide ? 0 : SnapshotNumberWidth + 1, SnapshotNumberWidth).Trim(),
                        NumberStyles.None, CultureInfo.InvariantCulture, out int coordinate)
                    || coordinate != line)
                    continue;
                if (found is not null || row.Length > MaximumFocusedLineCharacters) return null;
                found = row.ToString();
            }
            return found;
        }

        // An admitted block can fit its escaped preview but not a fully
        // numbered context and compact view. Validate the whole exact block
        // and allocate numbering only for the requested bounded row.
        internal static string? FocusNumberedSnapshotLine(PickerHunkText display, CodingReviewHunk source,
            int line, bool oldSide)
        {
            if (line <= 0 || display.Body.Length >= MaximumPreviewCharacters
                || source.Text.Length >= MaximumPreviewCharacters || source.Header.Length >= MaximumPreviewCharacters
                || !IsRepresentableHunkRange(source.OldStart, source.OldCount)
                || !IsRepresentableHunkRange(source.NewStart, source.NewCount)
                || FormatPickerHunks([source]) is not { Count: 1 } canonical || canonical[0] != display)
                return null;

            int oldConsumed = 0, newConsumed = 0;
            char previousMarker = '\0';
            int previousLength = 0;
            bool oldEof = false, newEof = false, hasChange = false;
            string? found = null;
            ReadOnlySpan<char> remaining = display.Body.AsSpan();
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOf('\n');
                ReadOnlySpan<char> row = newline < 0 ? remaining : remaining[..newline];
                remaining = newline < 0 ? default : remaining[(newline + 1)..];
                if (row.SequenceEqual(NoFinalNewline))
                {
                    bool marksOld = previousMarker is ' ' or '-';
                    bool marksNew = previousMarker is ' ' or '+';
                    if (previousLength <= 1 || (!marksOld && !marksNew)
                        || (marksOld && (oldEof || oldConsumed != source.OldCount))
                        || (marksNew && (newEof || newConsumed != source.NewCount)))
                        return null;
                    oldEof |= marksOld;
                    newEof |= marksNew;
                    previousMarker = '\0';
                    continue;
                }
                if (row.IsEmpty || row[0] is not (' ' or '+' or '-')) return null;
                bool hasOld = row[0] != '+', hasNew = row[0] != '-';
                int? oldLine = null, newLine = null;
                if (hasOld)
                {
                    if (oldEof || oldConsumed >= source.OldCount) return null;
                    oldLine = source.OldStart + oldConsumed++;
                }
                if (hasNew)
                {
                    if (newEof || newConsumed >= source.NewCount) return null;
                    newLine = source.NewStart + newConsumed++;
                }
                previousMarker = row[0];
                previousLength = row.Length;
                hasChange |= previousMarker != ' ';
                if ((oldSide ? oldLine : newLine) != line) continue;
                int columns = 2 * SnapshotNumberWidth + 1 + SnapshotNumberSeparator.Length;
                if (found is not null || row.Length > MaximumFocusedLineCharacters - columns) return null;
                string oldLabel = (oldLine?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).PadLeft(SnapshotNumberWidth);
                string newLabel = (newLine?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).PadLeft(SnapshotNumberWidth);
                found = string.Concat(oldLabel, " ", newLabel, SnapshotNumberSeparator, row.ToString());
                // An early match cannot certify the rest of the block.
            }
            return hasChange && oldConsumed == source.OldCount && newConsumed == source.NewCount ? found : null;
        }

        /// <summary>Add display-only old/new coordinates to already escaped, admitted hunks.</summary>
        internal static IReadOnlyList<NumberedPickerHunk>? NumberPickerHunks(
            IReadOnlyList<PickerHunkText> display, IReadOnlyList<CodingReviewHunk> source)
        {
            if (display.Count != source.Count || display.Count > MaximumReviewHunks) return null;
            var result = new List<NumberedPickerHunk>(display.Count);
            int remainingBudget = MaximumPreviewCharacters;
            for (int i = 0; i < display.Count; i++)
            {
                CodingReviewHunk hunk = source[i];
                if (!IsRepresentableHunkRange(hunk.OldStart, hunk.OldCount)
                    || !IsRepresentableHunkRange(hunk.NewStart, hunk.NewCount))
                    return null;
                long oldLine = hunk.OldStart, newLine = hunk.NewStart;
                int oldConsumed = 0, newConsumed = 0;
                var full = new StringBuilder();
                var compact = new StringBuilder();
                bool previousChanged = false;
                ReadOnlySpan<char> remaining = display[i].Body.AsSpan();
                while (!remaining.IsEmpty)
                {
                    int newline = remaining.IndexOf('\n');
                    ReadOnlySpan<char> line = newline < 0 ? remaining : remaining[..newline];
                    remaining = newline < 0 ? default : remaining[(newline + 1)..];
                    if (line.SequenceEqual(NoFinalNewline))
                    {
                        if (!Append(full, "", "", line)
                            || (previousChanged && !Append(compact, "", "", line))) return null;
                        previousChanged = false;
                        continue;
                    }
                    if (line.IsEmpty || line[0] is not (' ' or '+' or '-')) return null;
                    bool hasOld = line[0] != '+', hasNew = line[0] != '-';
                    if ((hasOld && ++oldConsumed > hunk.OldCount) || (hasNew && ++newConsumed > hunk.NewCount))
                        return null;
                    string oldLabel = hasOld ? (oldLine++).ToString(CultureInfo.InvariantCulture) : string.Empty;
                    string newLabel = hasNew ? (newLine++).ToString(CultureInfo.InvariantCulture) : string.Empty;
                    previousChanged = line[0] != ' ';
                    if (!Append(full, oldLabel, newLabel, line)
                        || (previousChanged && !Append(compact, oldLabel, newLabel, line))) return null;
                }
                if (oldConsumed != hunk.OldCount || newConsumed != hunk.NewCount) return null;
                result.Add(new(full.ToString(), compact.ToString()));
            }
            return result.AsReadOnly();

            bool Append(StringBuilder buffer, string oldLabel, string newLabel, ReadOnlySpan<char> line)
            {
                int columns = 2 * SnapshotNumberWidth + 1 + SnapshotNumberSeparator.Length;
                int newline = buffer.Length > 0 ? 1 : 0;
                if (line.Length > remainingBudget - columns - newline) return false;
                remainingBudget -= line.Length + columns + newline;
                if (newline != 0) buffer.Append('\n');
                buffer.Append(oldLabel.PadLeft(SnapshotNumberWidth)).Append(' ')
                    .Append(newLabel.PadLeft(SnapshotNumberWidth)).Append(SnapshotNumberSeparator).Append(line);
                return true;
            }
        }

        internal const int MaximumChangedTextFilterLength = 120;

        internal enum ChangedSide { Both, Additions, Removals }

        internal enum SnapshotBlockComposition { NoChanges, AdditionsOnly, RemovalsOnly, Mixed }

        /// <summary>Classify only the exact admitted snapshot rows, not their displayed headers or filenames.</summary>
        internal static SnapshotBlockComposition ClassifySnapshotBlock(PickerHunkText hunk)
        {
            bool added = MatchesChangedText(hunk, null, ChangedSide.Additions);
            bool removed = MatchesChangedText(hunk, null, ChangedSide.Removals);
            return (added, removed) switch
            {
                (true, true) => SnapshotBlockComposition.Mixed,
                (true, false) => SnapshotBlockComposition.AdditionsOnly,
                (false, true) => SnapshotBlockComposition.RemovalsOnly,
                _ => SnapshotBlockComposition.NoChanges
            };
        }

        /// <summary>Search only the requested visible changed lines, never header or context.</summary>
        internal static bool MatchesChangedText(PickerHunkText hunk, string? query, ChangedSide side = ChangedSide.Both)
            => MatchesSnapshotChangedText(hunk.Body, query, side, literalSource: false);

        /// <summary>Find one literal fragment in the already-admitted raw hunk, without interpreting display escapes.</summary>
        internal static bool MatchesLiteralChangedText(CodingReviewHunk hunk, string? query, ChangedSide side) =>
            MatchesSnapshotChangedText(hunk.Text, query, side, literalSource: true);

        private static bool MatchesSnapshotChangedText(string changedBody, string? query, ChangedSide side, bool literalSource)
        {
            if (side is not (ChangedSide.Both or ChangedSide.Additions or ChangedSide.Removals)) return false;
            if (query is not null && (query.Length > MaximumChangedTextFilterLength
                || query.Any(ch => (char.IsControl(ch) && !(literalSource && ch == '\t')) || ch is '\u2028' or '\u2029')))
                return false;
            // Spaces are searchable content (for example, changed indentation).
            // Only a truly empty filter matches all text.
            bool unrestrictedText = string.IsNullOrEmpty(query);
            if (unrestrictedText && side == ChangedSide.Both) return true;

            ReadOnlySpan<char> remaining = changedBody.AsSpan();
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOf('\n');
                ReadOnlySpan<char> line = newline < 0 ? remaining : remaining[..newline];
                remaining = newline < 0 ? default : remaining[(newline + 1)..];
                if (!line.IsEmpty && ((line[0] == '+' && side != ChangedSide.Removals)
                    || (line[0] == '-' && side != ChangedSide.Additions))
                    && (unrestrictedText || line[1..].Contains(query.AsSpan(),
                        literalSource ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))) return true;
            }
            return false;
        }

        /// <summary>Renders all picker labels, changed lines and context without touching source.
        /// A single shared display budget fails closed rather than hiding later blocks.</summary>
        public static IReadOnlyList<PickerHunkText>? FormatPickerHunks(IReadOnlyList<CodingReviewHunk> hunks)
        {
            if (hunks.Count is < 1 or > 40) return null;
            var result = new List<PickerHunkText>(hunks.Count);
            var display = new StringBuilder();
            foreach (CodingReviewHunk hunk in hunks)
            {
                int headerStart = display.Length;
                if (!TryAppendVisibleLine(display, hunk.Header.AsSpan(), leadingMarkers: 0)) return null;
                string header = display.ToString(headerStart, display.Length - headerStart);
                display.Append('\n');
                int bodyStart = display.Length;
                ReadOnlySpan<char> remaining = hunk.Text.AsSpan();
                while (!remaining.IsEmpty)
                {
                    int newline = remaining.IndexOf('\n');
                    ReadOnlySpan<char> line = newline < 0 ? remaining : remaining[..newline];
                    remaining = newline < 0 ? default : remaining[(newline + 1)..];
                    if (line.SequenceEqual(NoFinalNewline))
                    {
                        display.Append(NoFinalNewline);
                        if (newline >= 0) display.Append('\n');
                        continue;
                    }
                    if (line.IsEmpty || line[0] is not (' ' or '+' or '-')
                        || !TryAppendVisibleLine(display, line, leadingMarkers: 1))
                        return null;
                    if (newline >= 0) display.Append('\n');
                }
                if (display.Length >= MaximumPreviewCharacters) return null;
                result.Add(new(header, display.ToString(bodyStart, display.Length - bodyStart)));
                display.Append('\n');
            }
            return display.Length < MaximumPreviewCharacters ? result : null;
        }

        /// <summary>A display-only, unambiguous spelling of the exact relative path.</summary>
        public static string? FormatPickerPath(string? path)
        {
            if (path is null || !CodingHunkReviewDiffReader.SafePath(path)) return null;
            var display = new StringBuilder(path.Length);
            return TryAppendVisibleLine(display, path.AsSpan(), leadingMarkers: 0, escapeNonAscii: true)
                ? display.ToString()
                : null;
        }

        internal sealed record SavedDiffFile(string Path, string Label, int Offset, int Length)
        {
            // Present only for a complete ordinary metadata-only section.
            internal bool? ModeOnlyExecutableAfterChange { get; init; }
        }
        internal sealed record SavedDiffFileChange(string Label, int Hunks, int Additions, int Removals)
        {
            internal bool? SavedExecutableAfterChange { get; init; }
        }
        internal sealed record SavedDiffFileOverview(IReadOnlyList<SavedDiffFileChange> Files,
            int Hunks, int Additions, int Removals);


        internal sealed record SavedFindingDiff(string FileLabel, string ExactFileDiff,
            IReadOnlyList<SavedDiffContextLine>? ReportedLineContext);

        internal sealed record SavedDiffChangedLine(string FileLabel, int Line, bool IsAddition,
            string? EscapedRecord, bool HasNoFinalNewline)
        {
            // Context rows have two source coordinates. Line stays the new-side
            // coordinate; this value distinguishes context from a deletion.
            internal int? OldContextLine { get; init; }
        }
        internal enum SavedDiffSearchSide { Both, Added, Removed }

        internal sealed record SavedDiffContextLine(int? OldLine, int? NewLine, bool IsMatch,
            string? EscapedRecord, bool HasNoFinalNewline);
        internal sealed record SavedDiffMatchingFile(int ScopeIndex, string FileLabel, int Total);
        internal sealed record SavedDiffSearchResult(int Total, IReadOnlyList<SavedDiffChangedLine> Results)
        {
            internal IReadOnlyList<SavedDiffMatchingFile> MatchingFiles { get; init; } = [];
            internal int FirstOffset { get; init; }
            internal Func<int, SavedDiffSearchResult?>? ReadBoundPage { private get; init; }
            internal bool HasEarlierPage => FirstOffset > 0;
            internal bool HasLaterPage => FirstOffset + Results.Count < Total;

            // The one matching file needs no additional picker choice. In
            // all other cases require the displayed explicit selection.
            internal int? MatchingFileScope(int selectedIndex, int currentScope, int scopeCount)
            {
                if (currentScope != 0 || scopeCount <= 2) return null;
                int index = MatchingFiles.Count == 1 ? 0 : selectedIndex;
                if (index < 0 || index >= MatchingFiles.Count) return null;
                int scope = MatchingFiles[index].ScopeIndex;
                return scope > 0 && scope < scopeCount ? scope : null;
            }

            internal bool CanGoToMatch(string text) => ParseMatchNumber(text) is not null;

            internal (SavedDiffSearchResult Page, int Index)? GoToMatch(string text)
            {
                if (ParseMatchNumber(text) is not int ordinal) return null;
                int offset = ordinal - 1;
                int pageStart = offset - offset % SavedDiffSnapshot.MaximumSearchResults;
                var page = pageStart == FirstOffset ? this : ReadBoundPage?.Invoke(pageStart);
                int index = offset - pageStart;
                return page is not null && index < page.Results.Count ? (page, index) : null;
            }

            private int? ParseMatchNumber(string text) =>
                text.Length > 0 && text.All(c => c is >= '0' and <= '9')
                && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal)
                && ordinal > 0 && ordinal <= Total ? ordinal : null;

            internal SavedDiffSearchResult? AdjacentPage(bool forward) => forward
                ? (HasLaterPage ? ReadBoundPage?.Invoke(FirstOffset + Results.Count) : null)
                : (HasEarlierPage ? ReadBoundPage?.Invoke(FirstOffset - SavedDiffSnapshot.MaximumSearchResults) : null);
        }

        internal sealed record SavedDiffHunkReviewPage(
            string FileLabel, int HunkNumber, int HunkCount, int OldStart, int OldCount, int NewStart, int NewCount,
            int Additions, int Removals, int FirstRecord, int RecordCount, IReadOnlyList<SavedDiffContextLine> Rows)
        {
            internal bool HasEarlierHunk => HunkNumber > 1;
            internal bool HasLaterHunk => HunkNumber < HunkCount;
            internal bool HasEarlierRecords => FirstRecord > 1;
            internal bool HasLaterRecords => FirstRecord + Rows.Count - 1 < RecordCount;
        }

        internal enum SavedDiffLineEnding { Lf, CrLf, Missing }
        internal sealed record SavedDiffSideLine(int Line, string EscapedSource, SavedDiffLineEnding Ending);
        internal sealed record SavedDiffHunkComparison(
            IReadOnlyList<SavedDiffSideLine> Before, IReadOnlyList<SavedDiffSideLine> After);

        internal sealed class SavedDiffSnapshot
        {
            internal const int MaximumSearchResults = 128;
            private readonly IReadOnlyList<CodingReviewHunk> _hunks;
            private readonly IReadOnlyList<SavedDiffFile> _files;
            private readonly string _exact;
            private readonly Dictionary<string, string> _fileLabels;
            private readonly ConditionalWeakTable<SavedDiffChangedLine, MatchLocation> _matchLocations = new();
            private readonly ConditionalWeakTable<SavedDiffSearchResult, SearchBinding> _searchBindings = new();
            private sealed record SearchIntent(string Query, SavedDiffSearchSide Side, SavedRecordScope Scope, bool IgnoreCase);
            private sealed record SearchBinding(int FileScope, SearchIntent Intent);
            // The snapshot is immutable and already bounded. Retain at most
            // one exact multi-page search, without any second copy of row text.
            internal const int MaximumRetainedSearchCoordinates = 1024;
            private readonly record struct SearchCoordinate(CodingReviewHunk Hunk, int Offset, int Length,
                int? OldLine, int? NewLine, bool HasNoFinalNewline);
            private sealed record SearchCoordinates(SearchBinding Binding, IReadOnlyList<SearchCoordinate> Rows,
                IReadOnlyList<SavedDiffMatchingFile> MatchingFiles);
            private SearchCoordinates? _retainedSearchCoordinates;
            internal const int MaximumHunkReviewRows = 8;
            private readonly ConditionalWeakTable<SavedDiffHunkReviewPage, HunkReviewLocation> _hunkReviewLocations = new();
            private sealed record HunkReviewFrame(CodingReviewHunk Hunk, IReadOnlyList<ContextPosition> Rows,
                int Additions, int Removals);
            private sealed record HunkReviewLocation(int FileScope, IReadOnlyList<HunkReviewFrame> FileHunks,
                int HunkOffset, int RecordOffset, int? FocusedOffset = null);
            private sealed record MatchLocation(CodingReviewHunk Hunk, int Offset);
            private readonly record struct ContextPosition(int Offset, int Length, int? OldLine,
                int? NewLine, bool IsMatch, bool HasNoFinalNewline);
            internal IReadOnlyList<SavedDiffFile>? NavigationFiles { get; }

            internal SavedDiffSnapshot(SavedDiffFile[] files, IReadOnlyList<CodingReviewHunk> hunks, string exact)
            {
                _exact = exact;
                _files = Array.AsReadOnly(files);
                NavigationFiles = files.Length > 1 ? _files : null;
                _fileLabels = files.ToDictionary(file => file.Path, file => file.Label, StringComparer.Ordinal);
                _hunks = Array.AsReadOnly(hunks.ToArray());
            }

            internal SavedDiffFileOverview? ReadFileOverview()
            {
                // All records must participate. Do not present counts for only
                // the subset that parses or count the same source range twice.
                var grouped = _hunks.ToLookup(hunk => hunk.RelativePath, StringComparer.Ordinal);
                if (grouped.Count + _files.Count(file => file.ModeOnlyExecutableAfterChange.HasValue) != _files.Count) return null;
                var rows = new List<SavedDiffFileChange>(_files.Count);
                foreach (var file in _files)
                {
                    if (file.ModeOnlyExecutableAfterChange is bool executable)
                    {
                        if (grouped.Contains(file.Path)) return null;
                        rows.Add(new(file.Label, 0, 0, 0) { SavedExecutableAfterChange = executable });
                        continue;
                    }
                    int blocks = 0, additions = 0, removals = 0;
                    long priorOldEnd = 0, priorNewEnd = 0;
                    bool sawFileEnd = false;
                    bool? executableAfter = null;
                    foreach (var hunk in grouped[file.Path])
                    {
                        if (sawFileEnd || (blocks > 0 && executableAfter != hunk.SavedExecutableAfterChange)
                            || ReadHunkReviewFrame(hunk) is not { } exact
                            || !Advance(hunk.OldStart, hunk.OldCount, ref priorOldEnd)
                            || !Advance(hunk.NewStart, hunk.NewCount, ref priorNewEnd))
                            return null;
                        sawFileEnd = exact.Rows.Any(row => row.HasNoFinalNewline);
                        executableAfter = hunk.SavedExecutableAfterChange;
                        blocks++;
                        additions += exact.Additions;
                        removals += exact.Removals;
                    }
                    if (blocks == 0) return null;
                    rows.Add(new(file.Label, blocks, additions, removals) { SavedExecutableAfterChange = executableAfter });
                }
                return new(rows.AsReadOnly(), rows.Sum(file => file.Hunks),
                    rows.Sum(file => file.Additions), rows.Sum(file => file.Removals));

                static bool Advance(int start, int count, ref long priorEnd)
                {
                    // A zero length range identifies the position *after* a
                    // line (including zero at the start), not another line.
                    if (start < priorEnd || count > 0 && start == priorEnd) return false;
                    priorEnd = count == 0 ? start : (long)start + count - 1;
                    return true;
                }
            }

            internal SavedDiffSearchResult? SearchChangedLines(string query,
                SavedDiffSearchSide side = SavedDiffSearchSide.Both, int fileScopeIndex = 0, bool ignoreCase = false) =>
                SearchLines(query, side, fileScopeIndex, SavedRecordScope.Changed, ignoreCase);

            internal SavedDiffSearchResult? SearchContextLines(string query, int fileScopeIndex = 0, bool ignoreCase = false) =>
                SearchLines(query, SavedDiffSearchSide.Both, fileScopeIndex, SavedRecordScope.Context, ignoreCase);

            internal SavedDiffSearchResult? SearchAllLines(string query, int fileScopeIndex = 0, bool ignoreCase = false) =>
                SearchLines(query, SavedDiffSearchSide.Both, fileScopeIndex, SavedRecordScope.All, ignoreCase);

            internal (string FileLabel, IReadOnlyList<SavedDiffContextLine> Context)? LocateSourceLine(
                string lineText, int fileScopeIndex, bool oldSide)
            {
                var match = FindExactSourceLine(lineText, fileScopeIndex, oldSide);
                return match is not null && ReadMatchContext(match) is { } rows
                    ? (match.FileLabel, rows) : null;
            }

            internal SavedDiffHunkReviewPage? OpenContainingSourceHunk(string lineText, int fileScope, bool oldSide)
            {
                var match = FindExactSourceLine(lineText, fileScope, oldSide);
                return match is null ? null : OpenContainingMatchHunk(match, fileScope);
            }

            internal bool CanOpenContainingSearchHunk(SavedDiffChangedLine match, int fileScope) =>
                match.EscapedRecord is not null && ReadOwnedMatchLocation(match, fileScope) is not null;

            internal SavedDiffHunkReviewPage? OpenContainingSearchHunk(SavedDiffChangedLine match, int fileScope) =>
                match.EscapedRecord is null ? null : OpenContainingMatchHunk(match, fileScope);

            private MatchLocation? ReadOwnedMatchLocation(SavedDiffChangedLine match, int fileScope) =>
                _matchLocations.TryGetValue(match, out var location)
                && string.Equals(location.Hunk.RelativePath, HunkReviewFilePath(fileScope), StringComparison.Ordinal)
                    ? location : null;

            private SavedDiffHunkReviewPage? OpenContainingMatchHunk(SavedDiffChangedLine match, int fileScope)
            {
                if (ReadOwnedMatchLocation(match, fileScope) is not { } location
                    || ReadHunkReviewFrames(fileScope) is not { } frames) return null;
                for (int h = 0; h < frames.Count; h++)
                {
                    if (!ReferenceEquals(frames[h].Hunk, location.Hunk)) continue;
                    var records = frames[h].Rows;
                    for (int i = 0; i < records.Count; i++)
                    {
                        if (records[i].Offset != location.Offset) continue;
                        int pageOffset = i / MaximumHunkReviewRows * MaximumHunkReviewRows;
                        return PublishHunkReview(new(fileScope, frames, h, pageOffset, location.Offset));
                    }
                }
                return null;
            }

            private SavedDiffChangedLine? FindExactSourceLine(string lineText, int fileScope, bool oldSide)
            {
                // In a multi-file snapshot one line number may exist in many
                // files. Never pick the first match from the all-files scope.
                if (fileScope == 0 && _fileLabels.Count != 1
                    || !TryParseSnapshotLine(lineText, out int line)) return null;
                var found = SearchLines(string.Empty, SavedDiffSearchSide.Both, fileScope,
                    SavedRecordScope.All, ignoreCase: false, requestedLine: line, oldSide: oldSide);
                return found is { Total: 1 } ? found.Results[0] : null;
            }

            internal SavedFindingDiff? ReadFindingFile(string path, int firstLine, int lastLine)
            {
                // Use both the parser's exact path and the offsets into its own immutable text.
                // A finding-supplied path never permits a path search, a normalized alias, or an adjacent file.
                var file = _files.SingleOrDefault(found => string.Equals(found.Path, path, StringComparison.Ordinal));
                if (file is null || file.ModeOnlyExecutableAfterChange.HasValue || firstLine < 1 || lastLine < firstLine) return null;
                return new(file.Label, _exact.Substring(file.Offset, file.Length),
                    ReadReportedContext(file.Path, firstLine, lastLine));
            }

            private IReadOnlyList<SavedDiffContextLine>? ReadReportedContext(string path, int firstLine, int lastLine)
            {
                if ((long)lastLine - firstLine + 1 > MaximumHunkReviewRows) return null;
                HunkReviewFrame? selected = null;
                foreach (CodingReviewHunk hunk in _hunks)
                {
                    if (hunk.RelativePath != path || hunk.NewCount == 0) continue;
                    long end = (long)hunk.NewStart + hunk.NewCount - 1;
                    if (hunk.NewStart > lastLine || end < firstLine) continue;
                    if (selected is not null || hunk.NewStart > firstLine || end < lastLine
                        || ReadHunkReviewFrame(hunk) is not { } exact) return null;
                    selected = exact;
                }
                if (selected is null) return null;
                var rows = selected.Rows;
                int first = -1, last = -1;
                for (int i = 0; i < rows.Count; i++)
                {
                    if (rows[i].NewLine == firstLine) first = i;
                    if (rows[i].NewLine == lastLine) last = i;
                }
                if (first < 0 || last < first || last - first + 1 > MaximumHunkReviewRows) return null;

                int begin = Math.Max(0, first - Math.Min(2, MaximumHunkReviewRows - (last - first + 1)));
                var context = new List<SavedDiffContextLine>(MaximumHunkReviewRows);
                for (int i = begin; i < Math.Min(rows.Count, begin + MaximumHunkReviewRows); i++)
                {
                    ContextPosition row = rows[i];
                    bool reported = row.NewLine is int line && firstLine <= line && line <= lastLine;
                    string? escaped = EscapeRecord(selected.Hunk.Text.AsSpan(row.Offset, row.Length));
                    if (reported && escaped is null) return null;
                    context.Add(new(row.OldLine, row.NewLine, reported, escaped, row.HasNoFinalNewline));
                }
                return context.AsReadOnly();
            }

            internal SavedDiffHunkReviewPage? BeginHunkReview(int fileScope) =>
                ReadHunkReviewFrames(fileScope) is { } frames
                    ? PublishHunkReview(new(fileScope, frames, 0, 0)) : null;

            internal bool OwnsHunkReviewPage(SavedDiffHunkReviewPage page, int fileScope) =>
                _hunkReviewLocations.TryGetValue(page, out var location) && location.FileScope == fileScope;

            private string? HunkReviewFilePath(int fileScope) => NavigationFiles is { } files
                ? fileScope > 0 && fileScope <= files.Count ? files[fileScope - 1].Path : null
                : fileScope == 0 && _fileLabels.Count == 1 ? _fileLabels.Keys.Single() : null;

            private IReadOnlyList<HunkReviewFrame>? ReadHunkReviewFrames(int fileScope)
            {
                string? selectedFile = HunkReviewFilePath(fileScope);
                if (selectedFile is null) return null;
                var frames = new List<HunkReviewFrame>();
                foreach (CodingReviewHunk hunk in _hunks)
                {
                    if (hunk.RelativePath != selectedFile) continue;
                    if (frames.Count >= MaximumReviewHunks || ReadHunkReviewFrame(hunk) is not { } frame) return null;
                    frames.Add(frame);
                }
                return frames.Count > 0 ? frames.AsReadOnly() : null;
            }

            internal SavedDiffHunkReviewPage? MoveHunkReview(SavedDiffHunkReviewPage page, int activeFileScope,
                bool changeHunk, bool forward)
            {
                if (!_hunkReviewLocations.TryGetValue(page, out var current) || current.FileScope != activeFileScope)
                    return null;
                if (changeHunk)
                {
                    if (forward ? !page.HasLaterHunk : !page.HasEarlierHunk) return null;
                    int next = current.HunkOffset + (forward ? 1 : -1);
                    return PublishHunkReview(current with { HunkOffset = next, RecordOffset = 0, FocusedOffset = null });
                }

                if (forward ? !page.HasLaterRecords : !page.HasEarlierRecords) return null;
                int offset = current.RecordOffset + (forward ? MaximumHunkReviewRows : -MaximumHunkReviewRows);
                return PublishHunkReview(current with { RecordOffset = offset });
            }

            internal const int MaximumComparisonRecords = 48;
            private const int MaximumComparisonCharacters = 12_000;

            internal SavedDiffHunkComparison? CompareHunk(SavedDiffHunkReviewPage page, int activeFileScope)
            {
                if (!_hunkReviewLocations.TryGetValue(page, out var current) || current.FileScope != activeFileScope)
                    return null;
                HunkReviewFrame frame = current.FileHunks[current.HunkOffset];
                if (frame.Rows.Count > MaximumComparisonRecords) return null;

                var before = new List<SavedDiffSideLine>(frame.Hunk.OldCount);
                var after = new List<SavedDiffSideLine>(frame.Hunk.NewCount);
                int budget = MaximumComparisonCharacters;
                foreach (var row in frame.Rows)
                {
                    if (EscapeRecord(frame.Hunk.Text.AsSpan(row.Offset, row.Length)) is not { Length: > 0 } readable)
                        return null;
                    string source = readable[1..]; // Only the already-admitted Git record marker is removed.
                    var ending = row.HasNoFinalNewline ? SavedDiffLineEnding.Missing
                        : frame.Hunk.HasExplicitCrLf ? SavedDiffLineEnding.CrLf : SavedDiffLineEnding.Lf;
                    if (row.OldLine is int old)
                    {
                        budget -= source.Length;
                        before.Add(new(old, source, ending));
                    }
                    if (row.NewLine is int next)
                    {
                        budget -= source.Length;
                        after.Add(new(next, source, ending));
                    }
                    if (budget < 0) return null;
                }
                // Compare coordinates from each independently admitted side; no
                // line-to-line correspondence is claimed for a replacement run.
                return before.Count == frame.Hunk.OldCount && after.Count == frame.Hunk.NewCount
                    ? new(before.AsReadOnly(), after.AsReadOnly()) : null;
            }

            private SavedDiffHunkReviewPage PublishHunkReview(HunkReviewLocation location)
            {
                HunkReviewFrame frame = location.FileHunks[location.HunkOffset];
                CodingReviewHunk hunk = frame.Hunk;
                var displayed = frame.Rows.Skip(location.RecordOffset).Take(MaximumHunkReviewRows)
                    .Select(row => new SavedDiffContextLine(row.OldLine, row.NewLine, row.Offset == location.FocusedOffset,
                        EscapeRecord(hunk.Text.AsSpan(row.Offset, row.Length)), row.HasNoFinalNewline)).ToArray();
                var result = new SavedDiffHunkReviewPage(_fileLabels[hunk.RelativePath], location.HunkOffset + 1,
                    location.FileHunks.Count, hunk.OldStart, hunk.OldCount, hunk.NewStart, hunk.NewCount,
                    frame.Additions, frame.Removals, location.RecordOffset + 1, frame.Rows.Count, Array.AsReadOnly(displayed));
                _hunkReviewLocations.Add(result, location);
                return result;
            }

            private static HunkReviewFrame? ReadHunkReviewFrame(CodingReviewHunk hunk)
            {
                // Use the exact admitted header and full body. In particular a
                // trailing fragment or suffix touching the closing @@ must not
                // supply apparently valid ranges/counts in the stepper.
                if (hunk.Header.Length > MaximumFocusedLineCharacters
                    || hunk.Text.Length > CodingWorkspaceVerificationFingerprint.MaximumInlineReviewCharacters
                    || !IsRepresentableHunkRange(hunk.OldStart, hunk.OldCount)
                    || !IsRepresentableHunkRange(hunk.NewStart, hunk.NewCount)) return null;
                Match header = Header.Match(hunk.Header);
                if (!header.Success || header.Length < hunk.Header.Length && hunk.Header[header.Length] != ' '
                    || !MatchesHeaderGroup(header.Groups[1], hunk.OldStart)
                    || !MatchesHeaderGroup(header.Groups[2], hunk.OldCount, impliedOne: true)
                    || !MatchesHeaderGroup(header.Groups[3], hunk.NewStart)
                    || !MatchesHeaderGroup(header.Groups[4], hunk.NewCount, impliedOne: true)) return null;

                var rows = new List<ContextPosition>();
                int oldConsumed = 0, newConsumed = 0, additions = 0, removals = 0;
                bool oldEnded = false, newEnded = false;
                ReadOnlySpan<char> rest = hunk.Text.AsSpan();
                while (!rest.IsEmpty)
                {
                    int offset = hunk.Text.Length - rest.Length;
                    int end = rest.IndexOf('\n');
                    var record = end < 0 ? rest : rest[..end];
                    rest = end < 0 ? default : rest[(end + 1)..];
                    // Consume an EOF annotation only with the row it describes.
                    // It advances neither side's logical line nor the page count.
                    if (record.IsEmpty || record[0] is not (' ' or '-' or '+')) return null;
                    char marker = record[0];
                    bool takesOld = marker != '+', takesNew = marker != '-';
                    if (takesOld && (oldEnded || oldConsumed >= hunk.OldCount)
                        || takesNew && (newEnded || newConsumed >= hunk.NewCount)) return null;
                    int? old = takesOld ? hunk.OldStart + oldConsumed++ : null;
                    int? next = takesNew ? hunk.NewStart + newConsumed++ : null;
                    if (marker == '+') additions++;
                    if (marker == '-') removals++;
                    bool noFinalNewline = NextIsNoFinalNewline(rest);
                    if (noFinalNewline)
                    {
                        if (record.Length <= 1 || takesOld && oldConsumed != hunk.OldCount
                            || takesNew && newConsumed != hunk.NewCount) return null;
                        oldEnded |= takesOld;
                        newEnded |= takesNew;
                        int annotationEnd = rest.IndexOf('\n');
                        rest = annotationEnd < 0 ? default : rest[(annotationEnd + 1)..];
                    }
                    rows.Add(new(offset, record.Length, old, next, false, noFinalNewline));
                }

                return oldConsumed == hunk.OldCount && newConsumed == hunk.NewCount && additions + removals > 0
                    ? new(hunk, rows.AsReadOnly(), additions, removals) : null;

                static bool MatchesHeaderGroup(Group group, int value, bool impliedOne = false)
                {
                    if (!group.Success) return impliedOne && value == 1;
                    ReadOnlySpan<char> digits = group.ValueSpan;
                    return !digits.IsEmpty && digits.IndexOfAnyExceptInRange('0', '9') < 0
                        && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int actual) && actual == value;
                }
            }

            private enum SavedRecordScope { Changed, Context, All }

            private SavedDiffSearchResult? SearchLines(string query, SavedDiffSearchSide side, int fileScopeIndex,
                SavedRecordScope scope, bool ignoreCase, int firstOffset = 0,
                int? requestedLine = null, bool oldSide = false, SearchBinding? continuation = null)
            {
                if (firstOffset < 0 || firstOffset % MaximumSearchResults != 0
                    || (requestedLine is null && !IsLiteralQuery(query)) || side is not (SavedDiffSearchSide.Both or SavedDiffSearchSide.Added
                    or SavedDiffSearchSide.Removed) || fileScopeIndex < 0
                    || (fileScopeIndex > 0 && (NavigationFiles is null || fileScopeIndex > NavigationFiles.Count))) return null;
                // The picker and this filter share the same admitted, ordinal file identities.
                string? selectedFile = fileScopeIndex == 0 ? null : NavigationFiles![fileScopeIndex - 1].Path;
                bool retain = requestedLine is null && continuation is null && firstOffset == 0;
                var coordinates = retain ? new List<SearchCoordinate>() : null;
                int total = 0;
                var results = new List<SavedDiffChangedLine>();
                var matchesByFile = selectedFile is null && NavigationFiles is not null
                    ? new Dictionary<string, int>(StringComparer.Ordinal) : null;
                foreach (CodingReviewHunk hunk in _hunks)
                {
                    if (selectedFile is not null && !string.Equals(hunk.RelativePath, selectedFile, StringComparison.Ordinal))
                        continue;
                    int oldConsumed = 0, newConsumed = 0;
                    ReadOnlySpan<char> rest = hunk.Text.AsSpan();
                    while (!rest.IsEmpty)
                    {
                        int offset = hunk.Text.Length - rest.Length;
                        int end = rest.IndexOf('\n');
                        var record = end < 0 ? rest : rest[..end];
                        rest = end < 0 ? default : rest[(end + 1)..];
                        // Only the already validated hunk body supplies positions.
                        // Context advances both sides; an EOF marker advances neither.
                        if (record.SequenceEqual(NoFinalNewline)) continue;
                        if (record.IsEmpty) return null;
                        char marker = record[0];
                        if (marker is not (' ' or '-' or '+')) return null;
                        int? oldLine = marker == '+' ? null : hunk.OldStart + oldConsumed++;
                        int? newLine = marker == '-' ? null : hunk.NewStart + newConsumed++;
                        bool context = marker == ' ';
                        if ((scope == SavedRecordScope.Changed && context)
                            || (scope == SavedRecordScope.Context && !context)
                            || (side == SavedDiffSearchSide.Added && marker != '+')
                            || (side == SavedDiffSearchSide.Removed && marker != '-')
                            || (requestedLine is int line ? (oldSide ? oldLine : newLine) != line
                                : !record[1..].Contains(query.AsSpan(), ignoreCase
                                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) continue;

                        if (requestedLine is not null && total != 0) return null;
                        total++;
                        // Keep file counts beyond the display cap so a later
                        // matching file is never hidden by a busy earlier one.
                        if (matchesByFile is not null)
                            matchesByFile[hunk.RelativePath] = matchesByFile.GetValueOrDefault(hunk.RelativePath) + 1;
                        if (coordinates?.Count == MaximumRetainedSearchCoordinates) coordinates = null;
                        bool onPage = total > firstOffset && results.Count < MaximumSearchResults;
                        if (!onPage && coordinates is null) continue;
                        var coordinate = new SearchCoordinate(hunk, offset, record.Length, oldLine, newLine,
                            NextIsNoFinalNewline(rest));
                        coordinates?.Add(coordinate);
                        if (onPage) results.Add(MaterializeMatch(coordinate));
                    }
                }
                var matchingFiles = new List<SavedDiffMatchingFile>();
                if (matchesByFile is not null && NavigationFiles is { } files)
                    for (int i = 0; i < files.Count; i++)
                        if (matchesByFile.TryGetValue(files[i].Path, out int count))
                            matchingFiles.Add(new(i + 1, files[i].Label, count));
                if (firstOffset != 0 && results.Count == 0) return null;
                var binding = requestedLine is null
                    ? continuation ?? new SearchBinding(fileScopeIndex, new(query, side, scope, ignoreCase))
                    : null;
                var fileCounts = matchingFiles.AsReadOnly();
                var page = BindPage(total, results, firstOffset, fileCounts, binding);
                if (retain)
                {
                    // A continuation never replaces a newer first search;
                    // over-budget and single-page searches just retire the cache.
                    var retained = binding is not null && coordinates is { Count: > MaximumSearchResults }
                        ? new SearchCoordinates(binding, coordinates.AsReadOnly(), fileCounts) : null;
                    System.Threading.Volatile.Write(ref _retainedSearchCoordinates, retained);
                }
                return page;
            }

            private SavedDiffSearchResult? ReadBoundSearchPage(SearchBinding binding, int firstOffset)
            {
                if (firstOffset < 0 || firstOffset % MaximumSearchResults != 0) return null;
                var retained = System.Threading.Volatile.Read(ref _retainedSearchCoordinates);
                if (retained is not null && ReferenceEquals(retained.Binding, binding))
                {
                    if (firstOffset >= retained.Rows.Count) return null;
                    int count = Math.Min(MaximumSearchResults, retained.Rows.Count - firstOffset);
                    var results = new List<SavedDiffChangedLine>(count);
                    for (int i = 0; i < count; i++)
                        results.Add(MaterializeMatch(retained.Rows[firstOffset + i]));
                    return BindPage(retained.Rows.Count, results, firstOffset, retained.MatchingFiles, binding);
                }

                // Historical and oversized result pages retain the same exact
                // rescan route, with no cached coordinates from another search.
                return SearchLines(binding.Intent.Query, binding.Intent.Side, binding.FileScope,
                    binding.Intent.Scope, binding.Intent.IgnoreCase, firstOffset, continuation: binding);
            }

            private SavedDiffSearchResult BindPage(int total, List<SavedDiffChangedLine> results, int firstOffset,
                IReadOnlyList<SavedDiffMatchingFile> counts, SearchBinding? binding)
            {
                var page = new SavedDiffSearchResult(total, results.AsReadOnly())
                {
                    MatchingFiles = counts,
                    FirstOffset = firstOffset,
                    ReadBoundPage = binding is null ? null : offset => ReadBoundSearchPage(binding, offset)
                };
                if (binding is not null) _searchBindings.Add(page, binding);
                return page;
            }

            private SavedDiffChangedLine MaterializeMatch(SearchCoordinate row)
            {
                var record = row.Hunk.Text.AsSpan(row.Offset, row.Length);
                var match = new SavedDiffChangedLine(_fileLabels[row.Hunk.RelativePath],
                    row.NewLine ?? row.OldLine.GetValueOrDefault(), record[0] == '+', EscapeRecord(record),
                    row.HasNoFinalNewline) { OldContextLine = record[0] == ' ' ? row.OldLine : null };
                _matchLocations.Add(match, new(row.Hunk, row.Offset));
                return match;
            }

            // The existing selected result may lie on a later page. Rebase
            // only between exact searches on this snapshot, then reverify the
            // raw record offset rather than matching escaped text or line labels.
            internal (SavedDiffSearchResult Page, int Index)? LocateNarrowedMatch(
                SavedDiffSearchResult scoped, SavedDiffSearchResult all, int allIndex, int scope)
            {
                if (NavigationFiles is not { } files || scope <= 0 || scope > files.Count
                    || !_searchBindings.TryGetValue(all, out var from) || from.FileScope != 0
                    || !_searchBindings.TryGetValue(scoped, out var to) || to.FileScope != scope || from.Intent != to.Intent
                    || allIndex < 0 || allIndex >= all.Results.Count
                    || !_matchLocations.TryGetValue(all.Results[allIndex], out var original)
                    || original.Hunk.RelativePath != files[scope - 1].Path) return null;

                int preceding = 0;
                foreach (var file in all.MatchingFiles)
                {
                    if (file.ScopeIndex < scope) preceding += file.Total;
                    else if (file.ScopeIndex == scope && file.Total == scoped.Total)
                    {
                        int ordinal = all.FirstOffset + allIndex + 1 - preceding;
                        if (scoped.GoToMatch(ordinal.ToString(CultureInfo.InvariantCulture)) is { } target
                            && _matchLocations.TryGetValue(target.Page.Results[target.Index], out var located)
                            && ReferenceEquals(located.Hunk, original.Hunk) && located.Offset == original.Offset)
                            return target;
                        break;
                    }
                    else break;
                }
                return null;
            }

            // The all-file scan counts earlier files in saved order. Verify the
            // calculated ordinal against the exact admitted hunk and record location;
            // matching display text and source coordinates alone are not witnesses.
            internal (SavedDiffSearchResult Page, int Index)? LocateWidenedMatch(
                SavedDiffSearchResult all, SavedDiffSearchResult scoped, int scopedIndex, int scope)
            {
                if (NavigationFiles is not { } files || scope <= 0 || scope > files.Count
                    || scopedIndex < 0 || scopedIndex >= scoped.Results.Count
                    || !_matchLocations.TryGetValue(scoped.Results[scopedIndex], out var original)
                    || original.Hunk.RelativePath != files[scope - 1].Path) return null;
                int preceding = 0;
                foreach (var file in all.MatchingFiles)
                {
                    if (file.ScopeIndex < scope) preceding += file.Total;
                    else if (file.ScopeIndex == scope && file.Total == scoped.Total)
                    {
                        int ordinal = preceding + scoped.FirstOffset + scopedIndex + 1;
                        if (all.GoToMatch(ordinal.ToString(CultureInfo.InvariantCulture)) is { } target
                            && _matchLocations.TryGetValue(target.Page.Results[target.Index], out var located)
                            && ReferenceEquals(located.Hunk, original.Hunk) && located.Offset == original.Offset)
                            return target;
                        break;
                    }
                    else break;
                }
                return null;
            }

            // Only a result instance emitted by this snapshot locates a row. A
            // reconstructed lookalike or a result from another snapshot cannot.
            internal IReadOnlyList<SavedDiffContextLine>? ReadMatchContext(SavedDiffChangedLine match)
            {
                if (!_matchLocations.TryGetValue(match, out MatchLocation? location)) return null;
                const int radius = 2;
                CodingReviewHunk hunk = location.Hunk;
                ReadOnlySpan<char> rest = hunk.Text.AsSpan();
                var preceding = new Queue<ContextPosition>(radius);
                var visible = new List<ContextPosition>(1 + 2 * radius);
                int oldConsumed = 0, newConsumed = 0, after = 0;
                bool selected = false;
                while (!rest.IsEmpty)
                {
                    int offset = hunk.Text.Length - rest.Length;
                    int end = rest.IndexOf('\n');
                    var record = end < 0 ? rest : rest[..end];
                    rest = end < 0 ? default : rest[(end + 1)..];
                    if (record.SequenceEqual(NoFinalNewline)) continue;
                    if (record.IsEmpty || record[0] is not (' ' or '-' or '+')) return null;
                    char marker = record[0];
                    int? oldLine = marker == '+' ? null : hunk.OldStart + oldConsumed++;
                    int? newLine = marker == '-' ? null : hunk.NewStart + newConsumed++;
                    bool isMatch = offset == location.Offset;
                    if (isMatch && (match.OldContextLine is int contextOld
                        ? marker != ' ' || oldLine != contextOld || newLine != match.Line
                        : marker != (match.IsAddition ? '+' : '-')
                            || (match.IsAddition ? newLine : oldLine) != match.Line)) return null;

                    var row = new ContextPosition(offset, record.Length, oldLine, newLine, isMatch,
                        NextIsNoFinalNewline(rest));
                    if (isMatch)
                    {
                        selected = true;
                        visible.AddRange(preceding);
                        visible.Add(row);
                    }
                    else if (selected)
                    {
                        visible.Add(row);
                        if (++after == radius) break;
                    }
                    else
                    {
                        if (preceding.Count == radius) preceding.Dequeue();
                        preceding.Enqueue(row);
                    }
                }
                if (!selected) return null;
                // The scan retains positions only. Escape at most the five display rows.
                return Array.AsReadOnly(visible.Select(row => new SavedDiffContextLine(row.OldLine, row.NewLine,
                    row.IsMatch, EscapeRecord(hunk.Text.AsSpan(row.Offset, row.Length)), row.HasNoFinalNewline)).ToArray());
            }

            private static string? EscapeRecord(ReadOnlySpan<char> record)
            {
                if (record.Length > MaximumFocusedLineCharacters) return null;
                var readable = new StringBuilder(record.Length);
                return TryAppendVisibleLine(readable, record, leadingMarkers: 1)
                    && readable.Length <= MaximumFocusedLineCharacters ? readable.ToString() : null;
            }

            private static bool NextIsNoFinalNewline(ReadOnlySpan<char> rest)
            {
                int next = rest.IndexOf('\n');
                return (next < 0 ? rest : rest[..next]).SequenceEqual(NoFinalNewline);
            }

            private static bool IsLiteralQuery(string query)
            {
                if (query.Length is 0 or > MaximumChangedTextFilterLength) return false;
                for (int i = 0; i < query.Length; i++)
                {
                    char c = query[i];
                    if ((char.IsControl(c) && c != '\t') || c is '\u2028' or '\u2029'
                        || char.GetUnicodeCategory(c) == UnicodeCategory.Format) return false;
                    if (!char.IsSurrogate(c)) continue;
                    if (i + 1 >= query.Length || !Rune.TryCreate(c, query[i + 1], out Rune rune)
                        || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) return false;
                    i++;
                }
                return true;
            }
        }

        // Optional projections only: the complete saved snapshot remains the
        // source of truth. An unsupported record anywhere means whole-view only.
        internal static SavedDiffSnapshot? ReadSavedDiffSnapshot(string exact)
        {
            if (exact.Length is 0 or > CodingWorkspaceVerificationFingerprint.MaximumInlineReviewCharacters)
                return null;
            const string Prefix = "diff --git a/";
            const int MaximumFiles = 64;
            if (exact.StartsWith("diff --git \"a/", StringComparison.Ordinal))
                return ReadSavedDiffWithSpecialSections(exact, Prefix, MaximumFiles);
            if (!exact.StartsWith(Prefix, StringComparison.Ordinal)) return null;

            // The ordinary parser must first account for every file header,
            // marker and hunk; a header-like line inside a hunk is not a file.
            IReadOnlyList<CodingReviewHunk> hunks;
            try { hunks = ParseCore(exact, null, allowSavedLifecycle: true); }
            catch (FormatException) { return ReadSavedDiffWithSpecialSections(exact, Prefix, MaximumFiles); }
            catch (ArgumentException) { return null; }
            var paths = hunks.Select(hunk => hunk.RelativePath).Distinct(StringComparer.Ordinal).ToArray();
            var starts = new List<(string Path, string Label, int Offset)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int offset = 0;
            while (offset < exact.Length)
            {
                int end = exact.IndexOf('\n', offset);
                if (end < 0) return null;
                var line = exact.AsSpan(offset, end - offset);
                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    if (starts.Count == MaximumFiles || starts.Count >= paths.Length
                        || !line.StartsWith(Prefix, StringComparison.Ordinal)) return null;
                    string path = paths[starts.Count];
                    string expected = Prefix + path + " b/" + path;
                    if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
                    if (!line.SequenceEqual(expected) || !seen.Add(path)
                        || FormatPickerPath(path) is not { } label)
                        return null;
                    starts.Add((path, label, offset));
                }
                offset = end + 1;
            }
            if (starts.Count == 0 || starts.Count != paths.Length) return null;
            var sections = starts.Select((file, index) => new SavedDiffFile(file.Path, file.Label, file.Offset,
                (index + 1 < starts.Count ? starts[index + 1].Offset : exact.Length) - file.Offset)).ToArray();
            return new(sections, hunks, exact);
        }

        private static SavedDiffSnapshot? ReadSavedDiffWithSpecialSections(string exact, string prefix, int maximumFiles)
        {
            // A valid hunk record always has a leading marker. Only complete
            // raw file-header lines can delimit the unchanged saved bytes.
            var offsets = new List<int>();
            for (int offset = 0; offset < exact.Length;)
            {
                int end = exact.IndexOf('\n', offset);
                if (end < 0) return null;
                if (exact.AsSpan(offset, end - offset).StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    if (offsets.Count == maximumFiles) return null;
                    offsets.Add(offset);
                }
                offset = end + 1;
            }

            var files = new List<SavedDiffFile>(offsets.Count);
            var hunks = new List<CodingReviewHunk>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool sawSpacedFile = false, sawQuotedFile = false, sawModeOnlyFile = false;
            for (int i = 0; i < offsets.Count; i++)
            {
                int offset = offsets[i];
                int end = i + 1 < offsets.Count ? offsets[i + 1] : exact.Length;
                string section = exact.Substring(offset, end - offset);
                int headerEnd = section.IndexOf('\n');
                if (headerEnd <= prefix.Length) return null;
                ReadOnlySpan<char> heading = section.AsSpan(0, headerEnd);
                if (heading[^1] == '\r') heading = heading[..^1];
                SavedQuotedPath? quoted = null;
                string path;
                if (heading.StartsWith("diff --git \"a/", StringComparison.Ordinal))
                {
                    if (ReadSavedQuotedPath(heading) is not { } exactQuoted) return null;
                    path = exactQuoted.Path;
                    quoted = exactQuoted;
                    sawQuotedFile = true;
                }
                else
                {
                    if (!heading.StartsWith(prefix, StringComparison.Ordinal)) return null;
                    ReadOnlySpan<char> header = heading[prefix.Length..];
                    // " b/" inside a name is not a separator unless both
                    // complete raw halves identify exactly the same file.
                    const string separator = " b/";
                    int pathLength = (header.Length - separator.Length) / 2;
                    if (pathLength <= 0 || header.Length != 2 * pathLength + separator.Length
                        || !header.Slice(pathLength, separator.Length).SequenceEqual(separator)
                        || !header[..pathLength].SequenceEqual(header[(pathLength + separator.Length)..]))
                        return null;
                    path = header[..pathLength].ToString();
                }
                if (!seen.Add(path)) return null;
                bool spaced = quoted is null && CodingHunkReviewDiffReader.IsOrdinarySpacedPath(path);
                string? label = quoted is not null ? FormatQuotedSavedPath(path) : spaced ? path : FormatPickerPath(path);
                if (label is null) return null;
                sawSpacedFile |= spaced;
                if (quoted is null && !spaced && path.All(char.IsAscii) && IsSafeQuotedSavedPath(path)
                    && section[headerEnd - 1] != '\r'
                    && ReadCanonicalSavedModeOnly(section.AsSpan(headerEnd + 1)) is bool executable)
                {
                    // Git omits index and hunk records for this exact
                    // metadata-only change. Preserve the file's raw section
                    // without creating source rows or evidence for Apply.
                    sawModeOnlyFile = true;
                    files.Add(new(path, label, offset, end - offset) { ModeOnlyExecutableAfterChange = executable });
                    continue;
                }
                try
                {
                    // Each section is separately proved by its existing parser.
                    // Keep the original aggregate budget and never reuse bytes
                    // from an unsupported section, even if all others passed.
                    var parsed = ParseCore(section, spaced ? path : null, allowSavedLifecycle: true, quoted);
                    if (parsed.Count == 0 || parsed.Count > MaximumReviewHunks - hunks.Count
                        || parsed.Any(hunk => !string.Equals(hunk.RelativePath, path, StringComparison.Ordinal)))
                        return null;
                    hunks.AddRange(parsed);
                    files.Add(new(path, label, offset, end - offset));
                }
                catch (Exception error) when (error is FormatException or ArgumentException) { return null; }
            }
            if (sawQuotedFile)
            {
                // Refuse the optional browser rather than let two alternate
                // spellings appear to address one Windows/Unicode identity.
                var localKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    if (!IsSafeQuotedSavedPath(file.Path)) return null;
                    string localKey = file.Path.Normalize(NormalizationForm.FormKC);
                    if (!IsSafeQuotedSavedPath(localKey) || !localKeys.Add(localKey)) return null;
                }
            }
            else if (sawModeOnlyFile)
            {
                try
                {
                    if (files.Select(file => file.Path.Normalize(NormalizationForm.FormKC))
                        .Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count) return null;
                }
                catch (ArgumentException) { return null; }
            }
            return sawSpacedFile || sawQuotedFile || sawModeOnlyFile ? new(files.ToArray(), hunks, exact) : null;
        }

        private static bool? ReadCanonicalSavedModeOnly(ReadOnlySpan<char> records)
        {
            if (records.SequenceEqual("old mode 100644\nnew mode 100755\n")) return true;
            if (records.SequenceEqual("old mode 100755\nnew mode 100644\n")) return false;
            return null;
        }

        private static SavedQuotedPath? ReadSavedQuotedPath(ReadOnlySpan<char> heading)
        {
            const string prefix = "diff --git \"a/";
            if (!heading.StartsWith(prefix, StringComparison.Ordinal) || heading.Length > 8200) return null;
            int closing = heading[prefix.Length..].IndexOf('"');
            if (closing < 1) return null;
            int end = prefix.Length + closing;
            ReadOnlySpan<char> encoded = heading.Slice(prefix.Length, closing);
            // Exact symmetric tokens. No timestamp, extra label, or alternate
            // escape can stand in for the same decoded string.
            if (!heading[(end + 1)..].StartsWith(" \"b/", StringComparison.Ordinal)
                || heading.Length != end + 1 + 4 + encoded.Length + 1 || heading[^1] != '"'
                || !heading[(end + 5)..^1].SequenceEqual(encoded))
                return null;

            // Git core.quotePath: admit only octal high bytes and printable
            // literal ASCII here. Control, quote and slash-escaping forms are
            // not useful to this optional Windows read-only review.
            Span<byte> bytes = stackalloc byte[1024];
            int length = 0;
            bool escaped = false;
            for (int i = 0; i < encoded.Length; i++)
            {
                if (length == bytes.Length) return null;
                char next = encoded[i];
                if (next != '\\')
                {
                    if (next is < ' ' or > '~' || next == '"') return null;
                    bytes[length++] = (byte)next;
                    continue;
                }
                if (i + 3 >= encoded.Length || encoded[i + 1] is not ('2' or '3')
                    || encoded[i + 2] is < '0' or > '7' || encoded[i + 3] is < '0' or > '7') return null;
                bytes[length++] = (byte)((encoded[i + 1] - '0') * 64 + (encoded[i + 2] - '0') * 8 + encoded[i + 3] - '0');
                escaped = true;
                i += 3;
            }
            if (!escaped) return null; // ASCII names keep their existing unquoted path lane.
            string path;
            try { path = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes[..length]); }
            catch (DecoderFallbackException) { return null; }
            return IsSafeQuotedSavedPath(path)
                ? new(path, heading[("diff --git ".Length)..(end + 1)].ToString(), heading[(end + 2)..].ToString()) : null;
        }

        private static bool IsSafeQuotedSavedPath(string path)
        {
            if (path.Length is 0 or > 512 || !path.IsNormalized(NormalizationForm.FormC)) return false;
            foreach (string part in path.Split('/'))
            {
                if (part.Length is 0 or > 255 || part[0] == ' ' || part[^1] is ' ' or '.'
                    || string.Equals(part, ".git", StringComparison.OrdinalIgnoreCase)
                    || PaRuX.Contracts.AgentRepositoryAliasValidation.IsWindowsReservedDeviceName(part.Split('.')[0].TrimEnd(' ')))
                    return false;
                foreach (Rune rune in part.EnumerateRunes())
                {
                    if (rune.IsAscii)
                    {
                        char c = (char)rune.Value;
                        if (!char.IsAsciiLetterOrDigit(c) && c is not (' ' or '.' or '-' or '_' or '(' or ')' or '[' or ']'))
                            return false;
                    }
                    else if (!Rune.IsLetterOrDigit(rune) && Rune.GetUnicodeCategory(rune) is not
                        (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark))
                        return false;
                }
            }
            return true;
        }

        private static string? FormatQuotedSavedPath(string path)
        {
            var display = new StringBuilder(path.Length);
            return TryAppendVisibleLine(display, path.AsSpan(), leadingMarkers: 0, escapeNonAscii: true)
                ? display.ToString() : null;
        }

        /// <summary>Display-only projection of the same saved diff. It cannot
        /// replace the original diff or certify the live source file's line endings.</summary>
        internal static string? FormatSavedDiffWhitespace(string exact)
        {
            if (exact.Length is 0 or > CodingWorkspaceVerificationFingerprint.MaximumInlineReviewCharacters)
                return null;
            var display = new StringBuilder(exact.Length);
            ReadOnlySpan<char> remaining = exact.AsSpan();
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOf('\n');
                var record = newline < 0 ? remaining : remaining[..newline];
                bool crlf = newline >= 0 && !record.IsEmpty && record[^1] == '\r';
                if (crlf) record = record[..^1];
                if (!TryAppendVisibleLine(display, record, leadingMarkers: 0, showSavedControls: true))
                    return null;
                if (newline < 0) display.Append(@"\EOF");
                else display.Append(crlf ? @"\r\n" : @"\n").Append('\n');
                if (display.Length >= MaximumPreviewCharacters) return null;
                remaining = newline < 0 ? default : remaining[(newline + 1)..];
            }
            return display.ToString();
        }

        private static bool TryAppendVisibleLine(StringBuilder body, ReadOnlySpan<char> line,
            int leadingMarkers, bool escapeNonAscii = false, bool showSavedControls = false)
        {
            if (line.Length >= MaximumPreviewCharacters - body.Length) return false;
            int trailingStart = line.Length;
            while (trailingStart > leadingMarkers && line[trailingStart - 1] == ' ') trailingStart--;
            for (int column = 0; column < line.Length; column++)
            {
                char character = line[column];
                if (showSavedControls && character is ('\r' or '\u2028' or '\u2029'))
                {
                    if (character == '\r') body.Append(@"\r");
                    else body.Append(CultureInfo.InvariantCulture, $"\\u{(int)character:X4}");
                    if (body.Length >= MaximumPreviewCharacters) return false;
                    continue;
                }
                if ((char.IsControl(character) && character != '\t') ||
                    character is '\u061c' or '\u200e' or '\u200f' or >= '\u2028' and <= '\u202e'
                    or >= '\u2066' and <= '\u2069')
                    return false;
                if (char.IsSurrogate(character))
                {
                    if (column + 1 >= line.Length || !Rune.TryCreate(character, line[column + 1], out Rune rune))
                        return false;
                    if (escapeNonAscii || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format
                        || Rune.IsWhiteSpace(rune))
                        body.Append('\\').Append('U').Append(rune.Value.ToString("X8", CultureInfo.InvariantCulture));
                    else
                        body.Append(character).Append(line[column + 1]);
                    column++;
                }
                else switch (character)
                {
                    case '\\': body.Append(@"\\"); break;
                    case '\t': body.Append(@"\t"); break;
                    case ' ' when column >= trailingStart: body.Append(@"\s"); break;
                    default:
                        if (character > 127 && (escapeNonAscii || char.IsWhiteSpace(character)
                            || char.GetUnicodeCategory(character) == UnicodeCategory.Format))
                            body.Append(CultureInfo.InvariantCulture, $"\\u{(int)character:X4}");
                        else
                            body.Append(character);
                        break;
                }
                // The cap also applies after escaping; never show a truncated,
                // visually ambiguous approximation of the selected lines.
                if (body.Length >= MaximumPreviewCharacters) return false;
            }
            return true;
        }

        private static string ReadFileMarker(string line, string? exactSpacedPath,
            string? quotedToken, string? quotedPath)
        {
            if (quotedToken is not null)
            {
                // Git emits a single record delimiter tab when the label
                // contains a literal ASCII space, including quoted names.
                string expected = quotedToken.Contains(' ') ? quotedToken + "\t" : quotedToken;
                if (!line.AsSpan(4).SequenceEqual(expected))
                    throw new FormatException("The saved quoted marker does not identify the exact requested file.");
                return quotedPath!;
            }
            if (exactSpacedPath is null) return line.Substring(6);
            // Git disambiguates the end of an unquoted spaced filename with
            // a single tab on its ---/+++ marker. Match the entire record.
            if (!line.AsSpan(6).SequenceEqual((exactSpacedPath + "\t").AsSpan()))
                throw new FormatException("The Git file marker does not identify the exact requested file.");
            return exactSpacedPath;
        }

        private static bool IsSafeRelativePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("/", StringComparison.Ordinal)
                || value.Contains('\\') || value.Contains(':') || value.Contains('\0')) return false;
            string[] parts = value.Split('/');
            return parts.All(p => p.Length > 0 && p != "." && p != ".."
                && !p.Any(char.IsControl) && !p.Any(char.IsWhiteSpace));
        }
    }

    public enum CodingReviewApprovalLevel { ReadOnly, Ask, AutoInSandbox }

    /// <summary>Maps the new review UI wording onto the existing permission modes without weakening its guards.</summary>
    public static class CodingReviewApprovalPresenter
    {
        public static (bool Allowed, string ExistingMode, string Reason) Select(
            CodingReviewApprovalLevel level, bool sandboxVerified,
            bool allMutationToolsSandboxed = false)
        {
            return level switch
            {
                CodingReviewApprovalLevel.ReadOnly => (true, CodingAgentPermissionMode.Plan,
                    "Read-only planning; mutations are blocked."),
                CodingReviewApprovalLevel.Ask => (true, CodingAgentPermissionMode.Ask,
                    "Ask for exact one-shot approval before changes."),
                CodingReviewApprovalLevel.AutoInSandbox when sandboxVerified && allMutationToolsSandboxed =>
                    (true, CodingAgentPermissionMode.Bypass,
                        "Automatic actions permitted only after independent OS and tool confinement checks."),
                CodingReviewApprovalLevel.AutoInSandbox =>
                    (false, CodingAgentPermissionMode.Plan,
                        "Automatic mode is blocked until the OS sandbox and every mutation tool are independently confined."),
                _ => (false, CodingAgentPermissionMode.Plan, "Unknown approval level.")
            };
        }
    }

    public sealed record CodingRepairCycle(int AttemptsUsed, int MaximumAttempts, bool VerificationPassed,
        string State)
    {
        public static CodingRepairCycle Start(int maximumAttempts = 2) =>
            new(0, Math.Clamp(maximumAttempts, 0, 5), false, "Awaiting verification");

        /// <summary>Consumes only observed results; never infers that a build or test ran.</summary>
        public CodingRepairCycle ObserveVerification(int exitCode)
        {
            if (VerificationPassed) return this;
            if (exitCode == 0) return this with { VerificationPassed = true, State = "Verified by observed command" };
            return AttemptsUsed >= MaximumAttempts
                ? this with { State = "Stopped: repair limit reached" }
                : this with { State = "Verification failed; repair available" };
        }

        public CodingRepairCycle BeginRepair()
        {
            if (VerificationPassed || AttemptsUsed >= MaximumAttempts
                || State != "Verification failed; repair available") return this;
            return this with { AttemptsUsed = AttemptsUsed + 1, State = "Repair in progress; must re-verify" };
        }

        public string Display => State + " (" + AttemptsUsed + "/" + MaximumAttempts + " repairs)";
    }
}
