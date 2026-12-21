using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services
{
    /// <summary>Testable presentation data for repository quantisation choices and incomplete local sets.</summary>
    public static class ModelHubSplitSetPresentation
    {
        public sealed record QuantChoiceOption(ModelQuantChoice Choice, string Label, bool CanDownload);

        public sealed record IncompleteSetRow(
            string Title,
            string Note,
            string RemoveFileName,
            bool CanResume,
            string? RepoId,
            string? Quantization,
            string SetName,
            string? Directory,
            int PartCount);

        public static IReadOnlyList<QuantChoiceOption> BuildQuantChoiceOptions(IEnumerable<ModelQuantChoice> choices) =>
            choices
                .Where(choice => !string.IsNullOrWhiteSpace(choice.SetName))
                .OrderBy(choice => choice.Quantization, StringComparer.OrdinalIgnoreCase)
                .ThenBy(choice => choice.SetName, StringComparer.OrdinalIgnoreCase)
                .Select(choice =>
                {
                    string shape = choice.IsSplit
                        ? choice.PartCount + (choice.PartCount == 1 ? " part" : " parts")
                        : "single file";
                    string incomplete = choice.Complete
                        ? string.Empty
                        : " · incomplete (" + choice.FilePaths.Count + "/" + choice.PartCount + " parts listed)";
                    string directory = string.IsNullOrEmpty(choice.Directory) ? "repository root" : choice.Directory + "/";
                    return new QuantChoiceOption(choice,
                        choice.Quantization + " · " + directory + choice.SetName + " · " + shape + incomplete,
                        choice.Complete);
                })
                .ToList();

        /// <summary>
        /// First-run Model Hub handoff: prefer the recommended quantization when its set
        /// is complete. Never preselect a broken multipart set; downloads still require
        /// explicit review of size, source revision, and license.
        /// </summary>
        public static int PreferredQuantChoiceIndex(
            IReadOnlyList<QuantChoiceOption> choices, string? quantizationHint)
        {
            ArgumentNullException.ThrowIfNull(choices);
            int firstDownloadable = -1;
            string? hint = quantizationHint?.Trim();
            for (int i = 0; i < choices.Count; i++)
            {
                QuantChoiceOption option = choices[i];
                if (!option.CanDownload) continue;
                if (firstDownloadable < 0) firstDownloadable = i;
                if (!string.IsNullOrWhiteSpace(hint)
                    && string.Equals(option.Choice.Quantization?.Trim(), hint, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return firstDownloadable;
        }

        /// <summary>
        /// Resolve a curated recommendation to the exact repository and one complete GGUF
        /// quantization set. Never fall back to a different search result or a single piece of
        /// a split model; the caller still performs the normal review and license confirmation.
        /// </summary>
        public sealed record RecommendedSetOption(string RepoId, ModelQuantChoice Choice);

        /// <summary>
        /// Preselect a complete balanced variant for ordinary browsing. A nonempty
        /// setup hint requires one uniquely matching complete set or no selection.
        /// This is a UI default, not a hardware recommendation:
        /// the user still reviews the real size, plan and licence before any download.
        /// </summary>
        public static int PreferredBalancedQuantChoiceIndex(
            IReadOnlyList<QuantChoiceOption> choices, string? quantizationHint)
        {
            ArgumentNullException.ThrowIfNull(choices);
            if (!string.IsNullOrWhiteSpace(quantizationHint))
            {
                string hint = quantizationHint.Trim();
                int selected = -1;
                for (int i = 0; i < choices.Count; i++)
                {
                    if (!choices[i].CanDownload
                        || !string.Equals(choices[i].Choice.Quantization?.Trim(), hint, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (selected >= 0) return -1;
                    selected = i;
                }
                // A quantization label is not a set identity. Do not select
                // a different quantization or an arbitrary equal-label set.
                return selected;
            }
            int fallback = PreferredQuantChoiceIndex(choices, null);
            if (fallback < 0) return -1;
            foreach (string balanced in new[] { "Q4_K_M", "IQ4_XS", "Q4_0" })
                for (int i = 0; i < choices.Count; i++)
                    if (choices[i].CanDownload
                        && string.Equals(choices[i].Choice.Quantization, balanced, StringComparison.OrdinalIgnoreCase))
                        return i;
            return fallback;
        }

        public static RecommendedSetOption? PickRecommendedSet(
            IEnumerable<ModelSearchResult> searchResults, string expectedRepoId, string? quantizationHint)
        {
            ArgumentNullException.ThrowIfNull(searchResults);
            if (string.IsNullOrWhiteSpace(expectedRepoId)) return null;

            ModelSearchResult? repository = searchResults.FirstOrDefault(candidate =>
                string.Equals(candidate.RepoId, expectedRepoId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (repository == null) return null;
            IReadOnlyList<QuantChoiceOption> choices = BuildQuantChoiceOptions(repository.QuantChoices);
            int selected = PreferredQuantChoiceIndex(choices, quantizationHint);
            return selected < 0 ? null : new RecommendedSetOption(repository.RepoId, choices[selected].Choice);
        }

        /// <summary>Bind the guided review to one complete listing choice. A publisher
        /// pin can distinguish equal quantization and size; the later plan still verifies
        /// the revision, SHA-256 values, sizes and license before requesting a download.</summary>
        public static RecommendedSetOption? PickDiscoverySet(IEnumerable<ModelSearchResult> matches, RecommendedModel recommendation)
        {
            if (recommendation.SourceKind != "discovered"
                || string.IsNullOrWhiteSpace(recommendation.ChosenQuant)
                || recommendation.EstimatedSizeBytes <= 0) return null;
            ModelSearchResult[] repositories = matches.Where(r => string.Equals(r.RepoId,
                recommendation.HuggingFaceRepoId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (repositories.Length != 1) return null;
            ModelSearchResult repository = repositories[0];
            bool pinned = recommendation.ProviderRevision is not null || recommendation.ProviderFiles is { Count: > 0 };
            if (pinned && (!AutoSetupModelPicker.CompletePublisherInventory(recommendation)
                    || !string.Equals(repository.RepoId, recommendation.HuggingFaceRepoId, StringComparison.Ordinal)
                    || repository.RepositoryRevision is not null
                        && !string.Equals(ModelRevisionIdentity.Normalize(repository.RepositoryRevision),
                            ModelRevisionIdentity.Normalize(recommendation.ProviderRevision), StringComparison.Ordinal)))
                return null;

            ModelQuantChoice[] choices = repository.QuantChoices.Where(q => q.Complete
                && !string.IsNullOrWhiteSpace(q.SetName)
                && string.Equals(q.Quantization, recommendation.ChosenQuant, StringComparison.OrdinalIgnoreCase)
                && q.SizeBytes == recommendation.EstimatedSizeBytes
                && (!pinned || MatchesListedPublisherParts(q, recommendation.ProviderFiles))).Take(2).ToArray();
            return choices.Length == 1 ? new RecommendedSetOption(repository.RepoId, choices[0]) : null;
        }

        /// <summary>A copied, complete publisher selector. The Core must still independently
        /// plan, match and obtain separate owner consent; this tuple is never a download grant.</summary>
        internal sealed record PinnedDiscoverySet(string RepoId, string Revision, string License,
            DateTime ObservedUtc, ModelQuantChoice Choice)
        {
            internal bool Matches(RecommendedModel model) =>
                BindPinnedDiscoverySet(model) is { } current
                && current.RepoId == RepoId && current.Revision == Revision && current.License == License
                && current.ObservedUtc == ObservedUtc
                && current.Choice.Quantization == Choice.Quantization
                && current.Choice.SetName == Choice.SetName && current.Choice.Directory == Choice.Directory
                && current.Choice.PartCount == Choice.PartCount && current.Choice.SizeBytes == Choice.SizeBytes
                && current.Choice.FilePaths.SequenceEqual(Choice.FilePaths, StringComparer.Ordinal)
                && current.Choice.PartSizeBytes.SequenceEqual(Choice.PartSizeBytes)
                && current.Choice.PartSha256.SequenceEqual(Choice.PartSha256, StringComparer.Ordinal);
        }

        internal static PinnedDiscoverySet? BindPinnedDiscoverySet(RecommendedModel model)
        {
            if (model is not { SourceKind: "discovered", PublicUngatedVerified: true, IsGated: false,
                    DeclaredLicense: { } license, ProviderRevision: { } revision,
                    ProviderObservedUtc: { Kind: DateTimeKind.Utc } observed,
                    ProviderFiles: { Count: >= 1 and <= 120 } files }
                || observed <= DateTime.UnixEpoch || !IsSafePublisherRepoId(model.HuggingFaceRepoId)
                || ModelRevisionIdentity.Normalize(revision) != revision
                || ModelLicenseReviewRules.RequiresReview(license, metadataRetrieved: true)
                || !AutoSetupModelPicker.CompletePublisherInventory(model))
                return null;

            string directory = string.Empty, setName = string.Empty;
            bool split = files.Count > 1;
            var choice = new ModelQuantChoice
            {
                Complete = true, IsSplit = split, PartCount = files.Count, SizeBytes = model.EstimatedSizeBytes
            };
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                if (!IsSafePublisherRepoFilePath(file.Path)
                    || !HasValidUnicode(file.Path)
                    || file.Sha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                    || GgufFileNaming.ParseQuantizationFromRepoPath(file.Path) is not { } quant
                    || quant != model.ChosenQuant)
                    return null;
                int slash = file.Path.LastIndexOf('/');
                string currentDirectory = slash < 0 ? string.Empty : file.Path[..slash];
                string fileName = file.Path[(slash + 1)..];
                string currentSet;
                if (split)
                {
                    if (!GgufFileNaming.TryParseSplitPart(fileName, out var part)
                        || part.Index != i + 1 || part.Total != files.Count) return null;
                    currentSet = part.SetKey;
                }
                else
                {
                    if (!GgufFileNaming.IsSinglePrimaryTextWeight(file.Path)) return null;
                    currentSet = fileName[..^5]; // The planner uses the bare GGUF stem for a single file.
                }
                if (currentSet.Length == 0) return null;
                if (i == 0) (directory, setName) = (currentDirectory, currentSet);
                else if (currentDirectory != directory || currentSet != setName) return null;
                choice.FilePaths.Add(file.Path);
                choice.PartSizeBytes.Add(file.SizeBytes);
                choice.PartSha256.Add(file.Sha256);
            }

            choice.Quantization = model.ChosenQuant!;
            choice.SetName = setName;
            choice.Directory = directory;
            return new(model.HuggingFaceRepoId, revision, license, observed, choice);
        }

        private static bool HasValidUnicode(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (!char.IsSurrogate(text[i])) continue;
                if (i + 1 == text.Length || !char.IsSurrogatePair(text[i], text[i + 1])) return false;
                i++;
            }
            return true;
        }

        internal static bool IsSafePublisherRepoId(string? repoId)
        {
            if (repoId is null) return false;
            string[] parts = repoId.Split('/');
            return parts.Length == 2 && parts.All(part => part.Length is >= 1 and <= 96
                && char.IsAsciiLetterOrDigit(part[0]) && char.IsAsciiLetterOrDigit(part[^1])
                && !part.Contains("..", StringComparison.Ordinal)
                && part.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'));
        }

        internal static bool IsSafePublisherRepoFilePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 512 || path.Contains('\\')) return false;
            string[] parts = path.Split('/');
            return parts.Length is >= 1 and <= 16 && parts.All(part => part.Length is >= 1 and <= 240
                && part is not "." and not ".." && part == part.Trim() && part[^1] != '.'
                && part.All(character => !char.IsControl(character) && character is not ':' and not '<' and not '>'
                    and not '"' and not '|' and not '?' and not '*' and not '#' and not '%'));
        }

        private static bool MatchesListedPublisherParts(ModelQuantChoice choice, IReadOnlyList<RecommendedModelPublisherFile> pins)
        {
            if (choice.PartCount != pins.Count || choice.FilePaths?.Count != pins.Count
                || choice.PartSizeBytes is not { } sizes || sizes.Count != 0 && sizes.Count != pins.Count
                || choice.PartSha256 is not { } hashes || hashes.Count != 0 && hashes.Count != pins.Count)
                return false;
            var distinctPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < pins.Count; i++)
            {
                var pin = pins[i];
                if (!distinctPaths.Add(pin.Path) || !string.Equals(choice.FilePaths[i], pin.Path, StringComparison.Ordinal)
                    || sizes.Count != 0 && sizes[i] != 0 && sizes[i] != pin.SizeBytes
                    || hashes.Count != 0 && hashes[i] is { } hash && !string.Equals(hash, pin.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            // Search may omit hashes and revision. It picks a row; only the
            // subsequent authoritative plan can establish those missing facts.
            return true;
        }

        internal static bool IsCurrentDiscoveryRecommendation(FirstModelAdvice? reviewed, FirstModelAdvice? current,
            RecommendedModel model, DateTimeOffset now)
        {
            if (!ReferenceEquals(reviewed, current) || reviewed is not { DiscoveryFirst: true }) return false;
            FirstModelCandidate[] matches = reviewed.Candidates.Where(item =>
                string.Equals(item.Model.Id, model.Id, StringComparison.Ordinal)).Take(2).ToArray();
            return matches.Length == 1 && ReferenceEquals(matches[0].Model, model)
                && !matches[0].IsInstalled && AutoSetupModelPicker.CanUseDiscoveryEvidence(reviewed, matches[0], now);
        }

        internal static List<RecommendedModelPublisherFile>? PinDiscoveryPlan(
            RecommendedModel model, ModelQuantChoice choice, ModelDownloadPlan plan, ModelRepoDetails? details)
        {
            if (!plan.SupportsExpectedPublisherFiles || details is null
                || !string.Equals(details.RepoId, model.HuggingFaceRepoId, StringComparison.Ordinal)
                || !string.Equals(ModelRevisionIdentity.Normalize(details.Revision), plan.Revision, StringComparison.Ordinal)
                || !string.Equals(details.License, model.DeclaredLicense, StringComparison.Ordinal)
                || ModelLicenseReviewRules.RequiresReview(details.License, metadataRetrieved: true)
                || !AutoSetupModelPicker.PlanMatchesPublisherInventory(model, choice, plan))
                return null;
            return model.ProviderFiles.Select(part => new RecommendedModelPublisherFile
            {
                Path = part.Path, SizeBytes = part.SizeBytes, Sha256 = part.Sha256
            }).ToList();
        }

        /// <summary>Session-only preselection witness, not a byte verification or grant.</summary>
        internal sealed class ReviewedQuantChoice(ModelSearchResult repo, string? revision, ModelQuantChoice selected)
        {
            private readonly WeakReference<ModelSearchResult> _observation = new(repo);
            private readonly string _repoId = repo.RepoId;
            private readonly string? _revision = ModelRevisionIdentity.Normalize(revision);
            private readonly ModelQuantChoice _choice = CaptureManualChoice(selected);

            internal int? FindCurrentOption(ModelSearchResult current, IReadOnlyList<QuantChoiceOption> options)
            {
                if (!string.Equals(_repoId, current.RepoId, StringComparison.Ordinal)
                    || _revision != ModelRevisionIdentity.Normalize(current.RepositoryRevision)
                    || _revision is null && revision != current.RepositoryRevision)
                    return null;
                // Unpinned/incomplete listing metadata can be used only in the
                // exact reviewed search observation, not after a replacement.
                bool sameObservation = _observation.TryGetTarget(out var original) && ReferenceEquals(current, original);
                if (!sameObservation && (_revision is null || _choice.PartCount <= 0
                    || _choice.FilePaths.Count != _choice.PartCount
                    || _choice.FilePaths.Any(string.IsNullOrWhiteSpace)))
                    return null;

                int? match = null;
                for (int i = 0; i < options.Count; i++)
                {
                    if (!options[i].CanDownload || !Matches(options[i].Choice)) continue;
                    if (match is not null) return null;
                    match = i;
                }
                return match;
            }

            private bool Matches(ModelQuantChoice option) =>
                option is { Complete: true } && _choice.Complete
                && _choice.SetName == option.SetName && _choice.Directory == option.Directory
                && _choice.Quantization == option.Quantization && _choice.IsSplit == option.IsSplit
                && _choice.PartCount == option.PartCount && _choice.SizeBytes == option.SizeBytes
                && _choice.FilePaths.SequenceEqual(option.FilePaths ?? Enumerable.Empty<string>(), StringComparer.Ordinal)
                && _choice.PartSizeBytes.SequenceEqual(option.PartSizeBytes ?? Enumerable.Empty<long>())
                && _choice.PartSha256.SequenceEqual(option.PartSha256 ?? Enumerable.Empty<string?>(), StringComparer.Ordinal);
        }

        /// <summary>Freeze the exact variant observations presented before asking Core for a newer review.</summary>
        internal static ModelQuantChoice CaptureManualChoice(ModelQuantChoice choice) => new()
        {
            Quantization = choice.Quantization,
            SetName = choice.SetName,
            Directory = choice.Directory,
            IsSplit = choice.IsSplit,
            PartCount = choice.PartCount,
            Complete = choice.Complete,
            SizeBytes = choice.SizeBytes,
            FilePaths = choice.FilePaths?.ToList() ?? [],
            PartSizeBytes = choice.PartSizeBytes?.ToList() ?? [],
            PartSha256 = choice.PartSha256?.ToList() ?? []
        };

        /// <summary>Copy the exact final publisher roster, including any visible projector.</summary>
        internal static List<RecommendedModelPublisherFile>? PinExactPlan(string repoId, ModelQuantChoice choice,
            ManualGgufDownloadReview review, string? selectedRepositoryRevision = null)
        {
            if (review.ReviewId == Guid.Empty || review.MetadataObservedUtc.Kind != DateTimeKind.Utc
                || review.Plan is not { } plan || plan.Parts is null || plan.ConflictingPaths is null
                || plan.MissingPartIndexes is null || !plan.Complete
                || !string.Equals(repoId, plan.RepoId, StringComparison.Ordinal)
                || !ModelRevisionIdentity.IsValid(plan.Revision)
                || selectedRepositoryRevision is not null
                    && (ModelRevisionIdentity.Normalize(selectedRepositoryRevision) is not { } expectedRevision
                        || !string.Equals(expectedRevision, plan.Revision, StringComparison.Ordinal))
                || !string.Equals(choice.SetName, plan.SetName, StringComparison.Ordinal)
                || choice.Directory != null && !string.Equals(choice.Directory, plan.Directory, StringComparison.Ordinal)
                || !string.IsNullOrWhiteSpace(choice.Quantization)
                    && !string.Equals(choice.Quantization, plan.Quantization, StringComparison.OrdinalIgnoreCase)
                || choice.PartCount != plan.PartCount || plan.PartCount is < 1 or > 120
                || plan.Parts.Count != plan.PartCount || plan.Projector is { Index: not 0 }
                || choice.FilePaths is { Count: > 0 } selectedPaths && selectedPaths.Count != plan.PartCount
                || !HasAlignedListedParts(choice.PartSizeBytes, choice.FilePaths, plan.PartCount)
                || !HasAlignedListedParts(choice.PartSha256, choice.FilePaths, plan.PartCount))
                return null;

            var pins = new List<RecommendedModelPublisherFile>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indexes = new HashSet<int>();
            long bytesLeft = long.MaxValue;
            long weightBytes = 0;
            long listedWeightSubtotal = 0;
            bool listingHasUnknownWeight = false;
            foreach (ModelDownloadPlanFile part in plan.Parts.Concat(plan.Projector is { } projector ? new[] { projector } : Array.Empty<ModelDownloadPlanFile>()))
            {
                if (part is null || part.Sha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)
                    || part.RepoFilePath is not { Length: > 0 and <= 512 } path
                    || path.Contains('\\')
                    || part.SizeBytes <= 0 || part.SizeBytes > bytesLeft
                    || !indexes.Add(part.Index)
                    || part.Index < 0 || part.Index > plan.PartCount
                    || part.Index == 0 && !ReferenceEquals(part, plan.Projector)
                    || part.Index > 0 && !MatchesListedPart(choice, part, path, digest))
                    return null;
                string[] segments = path.Split('/');
                if (segments.Length > 16 || segments.Any(segment => segment.Length is < 1 or > 240
                    || segment == "." || segment == ".." || segment != segment.Trim() || segment.EndsWith('.')
                    || segment.Any(c => char.IsControl(c) || c is ':' or '<' or '>' or '"' or '|' or '?' or '*' or '#' or '%'))
                    || !string.Equals(part.FileName, segments[^1], StringComparison.Ordinal)
                    || !part.FileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                    || !names.Add(part.FileName))
                    return null;
                pins.Add(new RecommendedModelPublisherFile { Path = path, SizeBytes = part.SizeBytes, Sha256 = digest.ToLowerInvariant() });
                bytesLeft -= part.SizeBytes;
                if (part.Index > 0)
                {
                    weightBytes += part.SizeBytes;
                    if (choice.PartSizeBytes is { Count: > 0 } listedSizes)
                    {
                        if (listedSizes[part.Index - 1] == 0) listingHasUnknownWeight = true;
                        else listedWeightSubtotal += part.SizeBytes;
                    }
                }
            }

            // The search total excludes any projector. Legacy listings can provide only
            // that total; partial current listings can instead sum just their known parts.
            if (choice.SizeBytes < 0 || choice.SizeBytes > 0 && choice.SizeBytes != weightBytes
                && (!listingHasUnknownWeight || choice.SizeBytes != listedWeightSubtotal))
                return null;
            return pins;
        }

        private static bool HasAlignedListedParts<T>(IReadOnlyList<T>? values, IReadOnlyList<string>? paths, int count) =>
            values is null or { Count: 0 } || values.Count == count && paths?.Count == count;

        private static bool MatchesListedPart(ModelQuantChoice choice, ModelDownloadPlanFile part, string path, string digest)
        {
            int index = part.Index - 1;
            if (choice.FilePaths is { Count: > 0 } paths && !string.Equals(path, paths[index], StringComparison.Ordinal))
                return false;
            if (choice.PartSizeBytes is { Count: > 0 } sizes && sizes[index] != 0 && sizes[index] != part.SizeBytes)
                return false;
            if (choice.PartSha256 is { Count: > 0 } digests && digests[index] is { } knownDigest
                && (knownDigest.Length != 64 || !knownDigest.All(Uri.IsHexDigit)
                    || !string.Equals(knownDigest, digest, StringComparison.OrdinalIgnoreCase)))
                return false;
            return true;
        }

        internal static bool MatchesExactManualReceipt(ManualGgufDownloadReceipt receipt, Guid expectedReview,
            string exactRevision, IReadOnlyList<RecommendedModelPublisherFile> pins)
        {
            return expectedReview != Guid.Empty && receipt.ReviewId == expectedReview
                && MatchesPinnedJobs(receipt.Jobs, exactRevision, pins);
        }

        internal static bool MatchesPinnedJobs(IReadOnlyList<ModelDownloadStatus>? jobs,
            string exactRevision, IReadOnlyList<RecommendedModelPublisherFile> pins)
        {
            if (jobs is null || jobs.Count > pins.Count) return false;
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModelDownloadStatus job in jobs)
            {
                if (job is null || !Guid.TryParseExact(job.Id, "N", out Guid id) || id == Guid.Empty || !ids.Add(id)
                    || job.FileName is not { Length: > 0 } name || !names.Add(name)
                    || !string.Equals(job.Revision, exactRevision, StringComparison.Ordinal)
                    || job.Status is not ("queued" or "downloading" or "retrying" or "paused" or "failed" or "cancelled" or "completed")
                    || !pins.Any(pin => string.Equals(name, pin.Path.Split('/')[^1], StringComparison.Ordinal)
                        && pin.SizeBytes == job.TotalBytes && string.Equals(pin.Sha256, job.Sha256, StringComparison.Ordinal)))
                    return false;
            }
            return true;
        }

        public static IncompleteSetRow? BuildIncompleteSetRow(ManagedModelInfo model)
        {
            ManagedModelSplitInfo? split = model.SplitSet;
            string? note = split == null ? null : ManagedSplitSetNotes.Describe(split);
            if (split == null || note == null) return null;

            string? repoId = string.IsNullOrWhiteSpace(model.RepoId) ? null : model.RepoId.Trim();
            string quantization = model.Quantization?.Trim() ?? string.Empty;
            string? sourceDirectory = GetSourceDirectory(model.Provenance?.RepoFilePath);
            bool canResume = repoId != null
                && !string.IsNullOrWhiteSpace(split.SetName)
                && sourceDirectory != null;
            string? resumeQuantization = string.IsNullOrWhiteSpace(quantization)
                || string.Equals(quantization, "unknown", StringComparison.OrdinalIgnoreCase)
                ? null
                : quantization;

            return new IncompleteSetRow(
                split.SetName,
                note,
                split.PartFileNames.FirstOrDefault() ?? model.FileName,
                canResume,
                repoId,
                resumeQuantization,
                split.SetName,
                sourceDirectory,
                split.PartCount);
        }

        private static string? GetSourceDirectory(string? repoFilePath)
        {
            if (string.IsNullOrWhiteSpace(repoFilePath)) return null;
            string normalized = repoFilePath.Replace('\\', '/').Trim('/');
            int slash = normalized.LastIndexOf('/');
            return slash < 0 ? string.Empty : normalized[..slash];
        }
    }
}
