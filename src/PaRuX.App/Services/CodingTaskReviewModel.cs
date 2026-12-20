using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    internal enum CodingReviewRefreshKind { Unchanged, ReviewOnly, WholeCard }

    internal sealed record CodingReviewCardObservation(string CardSignature, string? ReviewStatusDigest)
    {
        // Keep only a fixed-size marker across polls. Neither reserialize the published
        // document nor allocate an encoded copy of it just to detect review changes.
        internal static CodingReviewCardObservation Capture(string cardSignature, string? reviewStatusJson) =>
            new(cardSignature, string.IsNullOrWhiteSpace(reviewStatusJson) ? null
                : Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(reviewStatusJson.AsSpan()))));

        internal CodingReviewRefreshKind ChangeFrom(CodingReviewCardObservation? prior) =>
            prior is null || !string.Equals(CardSignature, prior.CardSignature, StringComparison.Ordinal)
                ? CodingReviewRefreshKind.WholeCard
                : string.Equals(ReviewStatusDigest, prior.ReviewStatusDigest, StringComparison.Ordinal)
                    ? CodingReviewRefreshKind.Unchanged
                    : CodingReviewRefreshKind.ReviewOnly;
    }

    // Two independently scrollable regions are required; expanded controls must
    // not consume the entire preview when the host is narrow or short.
    internal static class CodingFindingDiffViewport
    {
        internal const double MaximumHeight = 460;
        internal const double ControlsWeight = 2;
        internal const double SnapshotWeight = 3;

        internal static double HeightFor(double rootHeight) =>
            double.IsFinite(rootHeight) && rootHeight > 0 ? Math.Min(MaximumHeight, rootHeight * 0.65) : MaximumHeight;
    }

    /// <summary>A bounded, read-only view over the findings already published for the task.</summary>
    internal sealed class CodingReviewFindingPages
    {
        internal const int PageSize = 30;
        internal const int MaximumFileFilterLength = 180;
        private readonly AgentReviewFindingStatusDto[] _ordered;
        internal int OpenCount { get; }
        internal int Total => _ordered.Length;
        internal int PageCount => 1 + (Math.Max(1, Total) - 1) / PageSize;

        internal CodingReviewFindingPages(IEnumerable<AgentReviewFindingStatusDto> findings)
            : this(findings.OrderBy(static finding => Priority(finding.State)).ToArray()) { }

        private CodingReviewFindingPages(AgentReviewFindingStatusDto[] ordered)
        {
            _ordered = ordered;
            OpenCount = _ordered.Count(static finding => Priority(finding.State) == 0);
        }

        // This is a literal display filter, never a pathspec or an authorization.
        // Match only the published file field. The source rows and sort order are untouched.
        internal CodingReviewFindingPages FilterByFile(string? value)
        {
            string query = (value ?? string.Empty).Trim();
            if (query.Length == 0) return this;
            if (query.Length > MaximumFileFilterLength || query.Any(char.IsControl))
                return new CodingReviewFindingPages(Array.Empty<AgentReviewFindingStatusDto>());
            query = query.Replace('\\', '/');
            return new CodingReviewFindingPages(_ordered.Where(finding => finding.File is { } path
                && path.Replace('\\', '/').Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray());
        }

        // A displayed group names a literal published path, not an actual
        // file identity. Case aliases and other path spellings stay distinct.
        internal static string? DisplayExactFileGroup(string? path) =>
            CodingHunkReviewPlanner.FormatPickerPath(path)
            ?? (path is { Length: <= 512 } && CodingHunkReviewDiffReader.IsOrdinarySpacedPath(path) ? path : null);

        internal CodingReviewFindingPages FilterByExactFileGroup(string? path)
        {
            if (path is null) return this;
            if (DisplayExactFileGroup(path) is null)
                return new CodingReviewFindingPages(Array.Empty<AgentReviewFindingStatusDto>());
            return new CodingReviewFindingPages(_ordered.Where(finding =>
                string.Equals(finding.File, path, StringComparison.Ordinal)).ToArray());
        }

        internal CodingReviewFindingPages OnlyOpen() => OpenCount == Total
            ? this : new CodingReviewFindingPages(_ordered.AsSpan(0, OpenCount).ToArray());

        // Stable ordering within a state preserves the original review timeline.
        private static int Priority(string? state) => state switch { "open" => 0, "accepted" => 1, _ => 2 };

        internal int ClampPage(int page) => Math.Clamp(page, 0, PageCount - 1);

        internal IReadOnlyList<AgentReviewFindingStatusDto> GetPage(int page)
        {
            if (page < 0 || page >= PageCount) return Array.Empty<AgentReviewFindingStatusDto>();
            int start = page * PageSize;
            return Array.AsReadOnly(_ordered.AsSpan(start, Math.Min(PageSize, Total - start)).ToArray());
        }
    }

    /// <summary>A published location is a read-only navigation hint, never a path or apply authorization.</summary>
    internal sealed record CodingPublishedFindingTarget(string RelativePath, string DisplayPath, int StartLine, int EndLine)
    {
        internal static HashSet<string> UniquePublishedIds(IEnumerable<AgentReviewFindingStatusDto> findings)
        {
            var unique = new HashSet<string>(StringComparer.Ordinal);
            var duplicates = new HashSet<string>(StringComparer.Ordinal);
            foreach (var finding in findings)
            {
                if (finding?.Id is not { Length: 16 } id || id.Any(c => !IsLowerHex(c))) continue;
                if (!unique.Add(id)) duplicates.Add(id);
            }
            unique.ExceptWith(duplicates);
            return unique;

            static bool IsLowerHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';
        }

        internal static CodingPublishedFindingTarget? From(AgentReviewFindingStatusDto finding, IReadOnlySet<string> uniqueIds)
        {
            if (finding.Id is null || !uniqueIds.Contains(finding.Id) || finding.State is not ("open" or "accepted")
                || !string.IsNullOrEmpty(finding.OutdatedReason) || finding.StartLine < 1 || finding.EndLine < finding.StartLine
                || CodingReviewFindingPages.DisplayExactFileGroup(finding.File) is not { } display)
                return null;
            return new(finding.File, display, finding.StartLine, finding.EndLine);
        }

        internal string? ExactChangedPath(IReadOnlyList<string> changed)
        {
            string? exact = null;
            foreach (string path in changed)
            {
                if (!string.Equals(path, RelativePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (exact is not null || !string.Equals(path, RelativePath, StringComparison.Ordinal)) return null;
                exact = path;
            }
            return exact;
        }

        internal IReadOnlyList<CodingHunkReviewPlanner.PickerHunkText>? ReadOnlyPreview(
            CodingHunkDiffRead first, CodingHunkDiffRead repeated, string verified, string? current)
        {
            if (!CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(verified, current)
                || !first.Ready || !repeated.Ready || string.IsNullOrWhiteSpace(first.Diff)
                || !string.Equals(first.Diff, repeated.Diff, StringComparison.Ordinal)
                || !first.Hunks.SequenceEqual(repeated.Hunks)
                || repeated.Hunks.Any(hunk => !string.Equals(hunk.RelativePath, RelativePath, StringComparison.Ordinal)))
                return null;
            return CodingHunkReviewPlanner.FormatPickerHunks(repeated.Hunks);
        }

        // A hunk can cover published lines in this admitted snapshot, without mapping
        // them to live source. An empty new-side range contains no line to match.
        internal bool CoversReportedLines(CodingReviewHunk hunk)
        {
            if (!string.Equals(hunk.RelativePath, RelativePath, StringComparison.Ordinal)
                || hunk.NewStart < 1 || hunk.NewCount < 1) return false;
            long last = (long)hunk.NewStart + hunk.NewCount - 1;
            return last <= int.MaxValue && hunk.NewStart <= EndLine && StartLine <= last;
        }

        internal static bool MatchesPublishedReview(
            AgentTaskDto task, string taskId, string verified, string observedReview) =>
            !string.IsNullOrWhiteSpace(observedReview)
            && string.Equals(observedReview, task.ReviewStatusJson, StringComparison.Ordinal)
            && CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(
                verified, CodingTaskApplyAdmissionPolicy.TryGetVerifiedWorkspaceFingerprint(task, taskId));
    }

    public sealed class CodingReviewFileItem
    {
        public string RelativePath { get; set; } = string.Empty;
        public string ChangeKind { get; set; } = "Modified";
        public string Summary { get; set; } = string.Empty;
        public bool IsAccepted { get; set; } = true;

        public string AutomationIdSafePath =>
            RelativePath.Replace('\\', '_').Replace('/', '_').Replace('.', '_').Replace(' ', '_').Replace(':', '_');
    }

    /// <summary>
    /// Pure review model representing staged/changed files in a coding task worktree.
    /// Supports per-file accept and reject, diffstat parsing, and formatted apply confirmation copy.
    /// </summary>
    public sealed class CodingTaskReviewModel
    {
        private string? _observedWorkspace;
        private string? _reviewText;
        private (string TaskId, string Destination)? _exclusionOwner;

        // A newly rendered card must keep its own review model so existing
        // confirmation dialogs still retire. Only exclusions can be carried,
        // and only with unchanged verified evidence and destination.
        internal bool RestoreExactExclusions(CodingTaskReviewModel? previous,
            string? taskId, string? directDestination, string? coreVerifiedFingerprint)
        {
            _exclusionOwner = null;
            if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(directDestination)
                || string.IsNullOrWhiteSpace(_reviewText) || TotalFiles == 0
                || !MatchesWorkspaceObservation(coreVerifiedFingerprint))
                return false;

            _exclusionOwner = (taskId, directDestination);
            if (previous is null || ReferenceEquals(previous, this)
                || previous._exclusionOwner != _exclusionOwner
                || !previous.MatchesWorkspaceObservation(coreVerifiedFingerprint)
                || !string.Equals(previous._reviewText, _reviewText, StringComparison.Ordinal)
                || previous.Files.Count != Files.Count)
                return false;

            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Files.Count; i++)
            {
                var (oldFile, newFile) = (previous.Files[i], Files[i]);
                if (string.IsNullOrWhiteSpace(newFile.RelativePath) || !unique.Add(newFile.RelativePath)
                    || !string.Equals(oldFile.RelativePath, newFile.RelativePath, StringComparison.Ordinal)
                    || !string.Equals(oldFile.ChangeKind, newFile.ChangeKind, StringComparison.Ordinal)
                    || !string.Equals(oldFile.Summary, newFile.Summary, StringComparison.Ordinal))
                    return false;
            }

            for (int i = 0; i < Files.Count; i++)
                if (!previous.Files[i].IsAccepted) Files[i].IsAccepted = false;
            return true;
        }

        public bool MatchesWorkspaceObservation(string? currentFingerprint) =>
            CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(_observedWorkspace, currentFingerprint);

        public static string? BindWorkspaceObservation(string? verified, string? before, string? after) =>
            CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(verified, before)
            && CodingTaskApplyAdmissionPolicy.MatchesVerifiedWorkspace(verified, after) ? verified : null;

        public List<CodingReviewFileItem> Files { get; } = new();

        public int TotalFiles => Files.Count;
        public int AcceptedCount => Files.Count(f => f.IsAccepted);
        public int RejectedCount => Files.Count(f => !f.IsAccepted);
        public bool HasAcceptedFiles => AcceptedCount > 0;
        public bool AllAccepted => TotalFiles > 0 && AcceptedCount == TotalFiles;
        public bool NoneAccepted => TotalFiles > 0 && AcceptedCount == 0;

        public IReadOnlyList<string> GetAcceptedPaths() =>
            Files.Where(f => f.IsAccepted).Select(f => f.RelativePath).ToList();

        public IReadOnlyList<string> GetRejectedPaths() =>
            Files.Where(f => !f.IsAccepted).Select(f => f.RelativePath).ToList();

        public bool SetFileAccepted(string relativePath, bool accepted)
        {
            CodingReviewFileItem? file = Files.FirstOrDefault(f => string.Equals(f.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));
            if (file == null) return false;
            file.IsAccepted = accepted;
            return true;
        }

        public bool ToggleFile(string relativePath)
        {
            CodingReviewFileItem? file = Files.FirstOrDefault(f => string.Equals(f.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase));
            if (file == null) return false;
            file.IsAccepted = !file.IsAccepted;
            return true;
        }

        public void AcceptAll()
        {
            foreach (CodingReviewFileItem f in Files) f.IsAccepted = true;
        }

        public void RejectAll()
        {
            foreach (CodingReviewFileItem f in Files) f.IsAccepted = false;
        }

        public string FormatReviewStatus()
        {
            if (TotalFiles == 0) return "No changes found to review.";
            if (AllAccepted) return $"All {TotalFiles} file(s) accepted for apply.";
            if (NoneAccepted) return $"All {TotalFiles} file(s) rejected. Select at least one file to apply.";
            return $"{AcceptedCount} of {TotalFiles} file(s) accepted ({RejectedCount} rejected).";
        }

        public CodingReviewSelection CaptureSelection() => new(Files);

        public static CodingTaskReviewModel Parse(string? reviewText, string? observedWorkspace = null)
        {
            var model = new CodingTaskReviewModel { _observedWorkspace = observedWorkspace, _reviewText = reviewText };
            if (string.IsNullOrWhiteSpace(reviewText))
                return model;

            string[] lines = reviewText.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;

                // 1. Untracked line format: "- created-by-agent.txt" or "* file.txt"
                if (line.StartsWith("- ") || line.StartsWith("* "))
                {
                    string file = line[2..].Trim();
                    if (!string.IsNullOrWhiteSpace(file)
                        && !file.StartsWith("Review their", StringComparison.OrdinalIgnoreCase)
                        && seen.Add(file))
                    {
                        model.Files.Add(new CodingReviewFileItem
                        {
                            RelativePath = file,
                            ChangeKind = "Added",
                            Summary = "New file",
                            IsAccepted = true
                        });
                        continue;
                    }
                }

                // 2. Git diff --stat line format: "path/to/file.ext | 12 +++---" or "file.ext | Bin 0 -> 123 bytes"
                int pipeIdx = line.IndexOf('|');
                if (pipeIdx > 0)
                {
                    string filePath = line[..pipeIdx].Trim();
                    string statSummary = line[(pipeIdx + 1)..].Trim();
                    // Filter out header / summary lines like "2 files changed, ..."
                    if (!string.IsNullOrWhiteSpace(filePath)
                        && !filePath.Contains("files changed", StringComparison.OrdinalIgnoreCase)
                        && !filePath.Contains("file changed", StringComparison.OrdinalIgnoreCase)
                        && seen.Add(filePath))
                    {
                        // Diffstat reports line totals, not path lifecycle. A file with
                        // only insertions or deletions may be an ordinary modified file.
                        string kind = statSummary.StartsWith("Bin ", StringComparison.Ordinal)
                            ? "Binary"
                            : statSummary.Contains('-') && !statSummary.Contains('+')
                                ? "Lines removed"
                                : statSummary.Contains('+') && !statSummary.Contains('-')
                                    ? "Lines inserted"
                                    : "Modified";

                        model.Files.Add(new CodingReviewFileItem
                        {
                            RelativePath = filePath,
                            ChangeKind = kind,
                            Summary = statSummary,
                            IsAccepted = true
                        });
                        continue;
                    }
                }

                // 3. Git porcelain format: "M path/to/file" or "A path" or "D path" or "?? path"
                if (line.Length > 3 && (line[1] == ' ' || line[2] == ' '))
                {
                    char code = line[0];
                    string codeStr = line[..2].Trim();
                    string rest = line[2..].Trim();
                    if ((code == 'M' || code == 'A' || code == 'D' || codeStr == "??" || codeStr == "R")
                        && !string.IsNullOrWhiteSpace(rest)
                        && seen.Add(rest))
                    {
                        string kind = code switch
                        {
                            'A' => "Added",
                            'D' => "Deleted",
                            'R' => "Renamed",
                            _ => codeStr == "??" ? "Added" : "Modified"
                        };

                        model.Files.Add(new CodingReviewFileItem
                        {
                            RelativePath = rest,
                            ChangeKind = kind,
                            Summary = kind,
                            IsAccepted = true
                        });
                        continue;
                    }
                }
            }

            return model;
        }
    }

    /// <summary>Exact immutable selection displayed to the owner before they authorize a write.</summary>
    public sealed class CodingReviewSelection
    {
        internal CodingReviewSelection(IEnumerable<CodingReviewFileItem> files)
        {
            var accepted = new List<string>();
            var rejected = new List<string>();
            foreach (CodingReviewFileItem file in files)
                (file.IsAccepted ? accepted : rejected).Add(file.RelativePath);

            AcceptedPaths = accepted.AsReadOnly();
            RejectedPaths = rejected.AsReadOnly();
        }

        public IReadOnlyList<string> AcceptedPaths { get; }
        public IReadOnlyList<string> RejectedPaths { get; }
        public bool HasFiles => AcceptedPaths.Count > 0 || RejectedPaths.Count > 0;
        public bool AllowsWholeSetApply => RejectedPaths.Count == 0;

        public bool Matches(CodingReviewSelection? current) =>
            current is not null
            && AcceptedPaths.SequenceEqual(current.AcceptedPaths, StringComparer.Ordinal)
            && RejectedPaths.SequenceEqual(current.RejectedPaths, StringComparer.Ordinal);

        public string FormatSingleRepositoryConfirmation(string targetName, bool isShadow)
        {
            int accepted = AcceptedPaths.Count;
            int rejected = RejectedPaths.Count;
            string targetDesc = isShadow ? $"to folder '{targetName}'" : $"to repository '{targetName}'";

            string header = rejected == 0
                ? $"PaRuX will apply all {accepted} reviewed file(s) {targetDesc} as uncommitted local modifications. No git commit or push will be executed."
                : $"PaRuX will apply {accepted} accepted file(s) {targetDesc} as uncommitted local modifications ({rejected} rejected file(s) skipped). No git commit or push will be executed.";
            if (accepted > 0)
                header += "\n\nAccepted files:\n" + string.Join("\n", AcceptedPaths.Select(path => "+ " + path));
            if (rejected > 0)
                header += "\n\nRejected files (will not be modified):\n" + string.Join("\n", RejectedPaths.Select(path => "- " + path));
            return header;
        }
    }

    /// <summary>A read-only gesture tied to the exact published finding and task result shown to the user.</summary>
    internal sealed record CodingSavedFindingOffer(string FindingId, CodingPublishedFindingTarget Target, string ObservedReview)
    {
        private static readonly JsonSerializerOptions SavedReviewJson = new(JsonSerializerDefaults.Web);
        private static readonly string[] FindingNavigationFields = ["id", "file", "startLine", "endLine", "state", "outdatedReason"];

        internal static bool MatchesRenderedReview(AgentTaskDto original, AgentTaskDto reviewed, string taskId) =>
            string.Equals(original.Id, taskId, StringComparison.Ordinal)
            && string.Equals(reviewed.Id, taskId, StringComparison.Ordinal)
            && string.Equals(original.ReviewStatusJson, reviewed.ReviewStatusJson, StringComparison.Ordinal)
            && string.Equals(original.ResultJson, reviewed.ResultJson, StringComparison.Ordinal)
            && CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(reviewed, taskId) is not null;

        internal async Task<CodingHunkReviewPlanner.SavedFindingDiff?> ReadOwnedAsync(string taskId,
            string expectedResult, string expectedDiff, Func<bool> ownsReview,
            Func<CancellationToken, Task<AgentTaskDto>> readExactTask, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !ownsReview()) return null;
            // The owner predicate includes the Desktop pane; keep its caller context.
            AgentTaskDto fresh = await readExactTask(ct);
            if (ct.IsCancellationRequested || !ownsReview()) return null;
            var found = Resolve(fresh, taskId, expectedResult, expectedDiff);
            return !ct.IsCancellationRequested && ownsReview() ? found : null;
        }

        internal CodingHunkReviewPlanner.SavedFindingDiff? Resolve(AgentTaskDto currentTask, string taskId,
            string expectedResult, string expectedDiff)
        {
            if (ObservedReview.Length is < 1 or > 1_000_000
                || !string.Equals(ObservedReview, currentTask.ReviewStatusJson, StringComparison.Ordinal)
                || !string.Equals(expectedResult, currentTask.ResultJson, StringComparison.Ordinal)
                || CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(currentTask, taskId) is not { } verified
                || !string.Equals(expectedDiff, verified, StringComparison.Ordinal)
                || !MatchesExactFinding()) return null;

            return CodingHunkReviewPlanner.ReadSavedDiffSnapshot(verified)
                ?.ReadFindingFile(Target.RelativePath, Target.StartLine, Target.EndLine);
        }

        private bool MatchesExactFinding()
        {
            try
            {
                using var document = JsonDocument.Parse(ObservedReview,
                    new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !CanonicalNames(root, "findings")
                    || !root.TryGetProperty("findings", out JsonElement rows) || rows.ValueKind != JsonValueKind.Array)
                    return false;
                CodingPublishedFindingTarget? selected = null;
                int matchingIds = 0;
                foreach (JsonElement row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object || !CanonicalNames(row, FindingNavigationFields))
                        return false;
                    if (!row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                        || !string.Equals(id.GetString(), FindingId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (id.GetString() != FindingId || ++matchingIds != 1
                        || !row.TryGetProperty("file", out var path) || path.ValueKind != JsonValueKind.String
                        || !row.TryGetProperty("startLine", out var first) || first.ValueKind != JsonValueKind.Number
                        || !row.TryGetProperty("endLine", out var last) || last.ValueKind != JsonValueKind.Number
                        || !row.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String
                        || row.Deserialize<AgentReviewFindingStatusDto>(SavedReviewJson)
                            is not { } item)
                        return false;
                    selected = CodingPublishedFindingTarget.From(item,
                        CodingPublishedFindingTarget.UniquePublishedIds([item]));
                }
                return matchingIds == 1 && selected == Target;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return false; }

            static bool CanonicalNames(JsonElement obj, params string[] exactNames) =>
                obj.EnumerateObject().All(entry => !exactNames.Any(name => !entry.NameEquals(name)
                    && string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase)));
        }
    }

}
