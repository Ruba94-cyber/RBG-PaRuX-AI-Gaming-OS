using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Two independent observations, never a comparative measurement or an admission.</summary>
internal sealed record CandidatePreparedEvidencePair(
    DiscoverSpeedTarget First, DiscoverSpeedTarget Second, WorkflowQueueIdentity Core, string PolicyDigest)
{
    internal const long MaximumAggregateBytes = 16L * 1024 * 1024 * 1024;

    internal static CandidatePreparedEvidencePair? Capture(DiscoverSpeedTarget first, DiscoverSpeedTarget second,
        WorkflowQueueIdentity core, string policyDigest)
    {
        if (first.LocalFile.SizeBytes is <= 0 or > MaximumAggregateBytes
            || second.LocalFile.SizeBytes <= 0 || second.LocalFile.SizeBytes > MaximumAggregateBytes - first.LocalFile.SizeBytes
            || string.Equals(first.CandidateKey, second.CandidateKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(first.LocalFile.FileName, second.LocalFile.FileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(first.LocalFile.FilePath, second.LocalFile.FilePath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(first.Sha256, second.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
        return new(first, second, core, policyDigest);
    }

    internal sealed record Observations(CandidatePreparedEvaluation? First, CandidatePreparedEvaluation? Second);

    internal async Task<Observations?> ReadAsync(CandidateUtilityPolicyDefinition policy,
        Func<bool> ownsReview, Func<CandidateUtilityComparisonRequest, WorkflowQueueIdentity,
            CancellationToken, Task<CandidatePreparedEvaluationRead>> read, CancellationToken token,
        TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        if (PolicyDigest != CandidatePreparedEvaluationRead.Digest(policy)) return null;
        var first = await ReadOne(First);
        if (!first.Accepted) return null;
        var second = await ReadOne(Second);
        return second.Accepted && !token.IsCancellationRequested && ownsReview()
            ? new(first.Observation, second.Observation) : null;

        async Task<(bool Accepted, CandidatePreparedEvaluation? Observation)> ReadOne(DiscoverSpeedTarget file)
        {
            if (token.IsCancellationRequested || !ownsReview()) return default;
            DateTimeOffset requested = clock.GetUtcNow();
            var selection = new CandidateUtilityComparisonRequest(file.CandidateKey, file.LocalFile.FileName)
            {
                ReviewedPublisherSha256 = file.Sha256,
                ReviewedPublisherSizeBytes = file.LocalFile.SizeBytes
            };
            var response = await CandidateUtilityReadFence.ReadAsync(ct => read(selection, Core, ct), token, ownsReview);
            if (response is null) return default;
            DateTimeOffset received = clock.GetUtcNow();
            if (requested.Offset != TimeSpan.Zero || received.Offset != TimeSpan.Zero || requested > received)
                return default;
            // "Unavailable" is not a negative finding. It cannot certify
            // that a file matched, that no evidence exists, or why the read failed.
            if (response is { Status: "unavailable", Scope: null, PolicyDigest: null, Observation: null })
                return (true, null);
            var valid = CandidatePreparedEvaluationPresentation.Match(response, file, policy, requested, received);
            return (valid is not null, valid);
        }
    }
}
