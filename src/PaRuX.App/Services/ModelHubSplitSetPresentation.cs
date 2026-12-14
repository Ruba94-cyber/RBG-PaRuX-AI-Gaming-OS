using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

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
        /// Choose a complete balanced variant for ordinary browsing, without overriding
        /// an explicit setup hint. This is a UI default, not a hardware recommendation:
        /// the user still reviews the real size, plan and licence before any download.
        /// </summary>
        public static int PreferredBalancedQuantChoiceIndex(
            IReadOnlyList<QuantChoiceOption> choices, string? quantizationHint)
        {
            int fallback = PreferredQuantChoiceIndex(choices, quantizationHint);
            if (fallback < 0 || !string.IsNullOrWhiteSpace(quantizationHint)) return fallback;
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
