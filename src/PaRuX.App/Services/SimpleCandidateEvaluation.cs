using System;
using System.Net;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed class SimpleCandidateEvaluation(GeneralChatCandidateReview candidate, WorkflowQueueIdentity peer)
{
    internal const int MaximumStartResponseBytes = 4096;
    private int _used;
    internal WorkflowQueueIdentity Peer { get; } = peer;
    internal GeneralChatCandidateReview Candidate { get; } = candidate;
    internal sealed record Receipt(string JobId, string CandidateKey, WorkflowQueueIdentity Peer)
    {
        internal GeneralChatCandidateReview? ReviewedCandidate { get; init; }
        internal bool Matches(CandidateEvaluationJobStatus? status) =>
            status?.JobId == JobId && status.CandidateKey == CandidateKey
            && status.QualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId;

        internal bool MatchesAcceptedGeneralChatStatus(CandidateEvaluationJobStatus? status) =>
            Matches(status) && status is not null
            && status.Capability == CandidateEvaluationScope.GeneralChatCapability
            && status.QualitySuiteId == CandidateEvaluationScope.GeneralChatSuiteId
            && status.QualitySuiteVersion == CandidateEvaluationScope.GeneralChatSuiteVersion
            && status.QualityProfileVersion == CandidateEvaluationScope.GeneralChatQualityProfileVersion;
    }

    internal static bool HasConfirmedTerminalTime(CandidateEvaluationJobStatus? status, DateTime now) =>
        now.Kind == DateTimeKind.Utc && status is { StartedUtc: { Kind: DateTimeKind.Utc } start,
            CompletedUtc: { Kind: DateTimeKind.Utc } end }
        && start > DateTime.UnixEpoch && end >= start && end <= now;

    internal static bool IsConfirmedStopped(CandidateEvaluationJobStatus? status, DateTime now) =>
        status is { Status: "Cancelled", ErrorCode: "cancelled" } && HasConfirmedTerminalTime(status, now);

    internal enum StopResult { NotSent, Requested, Stopped, AlreadyFinished, Unconfirmed }

    internal sealed class StopRequest(Receipt receipt)
    {
        private int _closed;
        internal Receipt Receipt { get; } = receipt;
        internal bool CanRequest => Volatile.Read(ref _closed) == 0
            && IsCanonicalJobId(Receipt.JobId) && Receipt.ReviewedCandidate?.File.CandidateKey == Receipt.CandidateKey;

        internal void Observe(CandidateEvaluationJobStatus? status, DateTime now)
        {
            if (Receipt.MatchesAcceptedGeneralChatStatus(status) &&
                (status is { Status: "Cancelling", CompletedUtc: null, ErrorCode: null } || IsTerminal(status, now)))
                Interlocked.Exchange(ref _closed, 1);
        }

        internal async Task<StopResult> SendOnceAsync(bool confirmed, Func<bool> owns,
            Func<WorkflowQueueIdentity?> observeCore,
            Func<Receipt, CancellationToken, Task<CandidateEvaluationJobStatus>> send,
            Func<DateTime> utcNow, CancellationToken ct)
        {
            bool Current() => !ct.IsCancellationRequested && owns() && observeCore() == Receipt.Peer && owns() && !ct.IsCancellationRequested;
            bool attempted = false;
            try
            {
                if (!confirmed || !CanRequest || !Current() || Interlocked.Exchange(ref _closed, 1) != 0)
                    return StopResult.NotSent;

                // Once the exact reviewed request may have been delivered, a lost
                // response can never authorize another POST for this receipt.
                attempted = true;
                var status = await send(Receipt, ct);
                if (!Current() || !Receipt.MatchesAcceptedGeneralChatStatus(status))
                    return StopResult.Unconfirmed;
                var now = utcNow();
                if (IsConfirmedStopped(status, now)) return StopResult.Stopped;
                if (IsTerminal(status, now)) return StopResult.AlreadyFinished;
                return status is { Status: "Cancelling", CompletedUtc: null, ErrorCode: null }
                    ? StopResult.Requested : StopResult.Unconfirmed;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return attempted ? StopResult.Unconfirmed : StopResult.NotSent;
            }
        }

        private static bool IsTerminal(CandidateEvaluationJobStatus? status, DateTime now) =>
            status is { Status: "Completed" or "Cancelled" or "Failed" or "Unavailable" or "Interrupted" }
            && HasConfirmedTerminalTime(status, now);
    }

    internal sealed record Capability(string? Protocol);
    internal sealed record StartReply(string? JobId, string? Error = null)
    {
        // An ordinary success/conflict body cannot assert that a 503 was attested.
        internal bool ConfirmedServiceRefusal { get; init; }
    }
    internal sealed record Outcome(Receipt? Accepted, string? KnownRefusal);

    internal static async Task<StartReply> ReadStartResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var unconfirmed = new StartReply(null);
        long? expectedBytes = response.Content.Headers.ContentLength;
        if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable)
            || expectedBytes is > MaximumStartResponseBytes
            || response.Content.Headers.Contains("Content-Range")
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return unconfirmed;
        try
        {
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > MaximumStartResponseBytes || (expectedBytes is long length && bytes.LongLength != length))
                return unconfirmed;
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return unconfirmed;
            var properties = document.RootElement.EnumerateObject();
            if (!properties.MoveNext()) return unconfirmed;
            JsonProperty property = properties.Current;
            if (property.Value.ValueKind != JsonValueKind.String || properties.MoveNext()) return unconfirmed;
            string? value = property.Value.GetString();
            if (response.StatusCode == HttpStatusCode.Accepted)
                return property.NameEquals("jobId") && IsCanonicalJobId(value) ? new StartReply(value) : unconfirmed;
            if (!property.NameEquals("error")) return unconfirmed;
            if (response.StatusCode == HttpStatusCode.Conflict) return new StartReply(null, value);
            return value is "evaluation_history_unavailable" or "server_stopping"
                ? new StartReply(null, value) { ConfirmedServiceRefusal = true }
                : unconfirmed;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return unconfirmed;
        }
    }

    internal const int MaximumStatusResponseBytes = 16_384;
    private static readonly Dictionary<string, string> KnownStatusFields = BuildKnownStatusFields();

    private static Dictionary<string, string> BuildKnownStatusFields()
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in typeof(CandidateEvaluationJobStatus).GetProperties())
        {
            string canonical = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            fields.Add(canonical, canonical);
        }
        return fields;
    }

    internal static async Task<CandidateEvaluationJobStatus> ReadStatusResponseAsync(HttpResponseMessage response,
        CancellationToken ct)
    {
        long? expectedBytes = response.Content.Headers.ContentLength;
        if (response.StatusCode != HttpStatusCode.OK
            || expectedBytes is > MaximumStatusResponseBytes
            || response.Content.Headers.Contains("Content-Range")
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Core did not confirm this evaluation status.");
        // The reviewed HTTP client also caps its body buffer before dispatch.
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length > MaximumStatusResponseBytes || (expectedBytes is long length && bytes.LongLength != length))
            throw new JsonException("Core did not confirm this evaluation status.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Core did not confirm this evaluation status.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            // New extension metadata is harmless. A second spelling of an
            // existing field must never settle or qualify the reviewed run.
            if (KnownStatusFields.TryGetValue(property.Name, out string? canonical)
                && (!property.NameEquals(canonical) || !seen.Add(canonical)))
                throw new JsonException("Core returned ambiguous evaluation status fields.");
        }
        if (!root.TryGetProperty("observedRepetitions", out var nested))
            return root.Deserialize<CandidateEvaluationJobStatus>(JsonSerializerOptions.Web)
                ?? throw new JsonException("Core did not confirm this evaluation status.");

        // Do not let an optional receipt change the existing validated job status.
        // Parse the receipt independently and hide it if it is absent or ambiguous.
        using var baseline = new System.IO.MemoryStream(bytes.Length);
        using (var writer = new Utf8JsonWriter(baseline))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
                if (!property.NameEquals("observedRepetitions")) property.WriteTo(writer);
            writer.WriteEndObject();
        }
        var status = JsonSerializer.Deserialize<CandidateEvaluationJobStatus>(
            baseline.GetBuffer().AsSpan(0, (int)baseline.Length), JsonSerializerOptions.Web)
            ?? throw new JsonException("Core did not confirm this evaluation status.");
        if (response.Headers.CacheControl?.NoStore == true && ValidObservedRepetitionWire(nested))
        {
            try
            {
                if (nested.Deserialize<CandidateObservedRepetitions>(JsonSerializerOptions.Web) is { } summary
                    && summary.Matches(status)) status.ObservedRepetitions = summary;
            }
            catch (JsonException) { /* An optional malformed receipt is not a malformed job status. */ }
        }
        return status;
    }

    private static bool ValidObservedRepetitionWire(JsonElement nested)
    {
        if (nested.ValueKind != JsonValueKind.Object) return false;
        var known = typeof(CandidateObservedRepetitions).GetProperties().Select(property =>
            JsonNamingPolicy.CamelCase.ConvertName(property.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var field in nested.EnumerateObject())
        {
            if (!known.Remove(field.Name)) return false;
            if (field.Name is "jobId" or "recordedUtc")
            {
                if (field.Value.ValueKind != JsonValueKind.String) return false;
            }
            else if (field.Name == "observedReuseVaries")
            {
                if (field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            }
            else if (field.Value.ValueKind != JsonValueKind.Number) return false;
        }
        return known.Count == 0;
    }

    private static bool IsCanonicalJobId(string? value) =>
        Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && value == id.ToString("N");

    internal async Task<Outcome?> StartAsync(bool confirmed, Func<bool> stillCurrent,
        Func<WorkflowQueueIdentity?> observe,
        Func<WorkflowQueueIdentity, CancellationToken, Task<Capability?>> checkCapability,
        Func<WorkflowQueueIdentity, string, StartCandidateEvaluationJobRequest, CancellationToken, Task<StartReply>> send,
        CancellationToken ct)
    {
        if (!confirmed || ct.IsCancellationRequested || !stillCurrent() || observe() != Peer
            || Interlocked.Exchange(ref _used, 1) != 0)
            return null;
        var file = Candidate.File;
        var request = new StartCandidateEvaluationJobRequest
        {
            ManagedFileName = file.LocalFile.FileName,
            QualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
            EvaluationOnly = true,
            ReviewedPublisherRevision = file.Revision,
            ReviewedPublisherSha256 = file.Sha256,
            ReviewedPublisherSizeBytes = file.LocalFile.SizeBytes
        };
        if (!request.TryResolveReviewedPublisherPin(out _) || !CandidateUtilityReviewedPublisherPin.IsCanonical(file.CandidateKey, 1))
            return null;

        var support = await checkCapability(Peer, ct);
        if (ct.IsCancellationRequested || !stillCurrent() || observe() != Peer)
            return new(null, "review_changed_before_dispatch");
        if (support?.Protocol != StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol)
            return new(null, "evaluation_only_not_supported");

        var reply = await send(Peer, file.CandidateKey, request, ct);
        // After dispatch a changed peer or unusable response is not evidence that
        // no job ran. The caller must not retry the request automatically.
        if (observe() != Peer || ct.IsCancellationRequested)
            return new(null, null);
        if (reply.ConfirmedServiceRefusal && reply.JobId is null && stillCurrent()
            && (reply.Error is "evaluation_history_unavailable" or "server_stopping"))
            return new(null, reply.Error);
        // The Core's refusal and acceptance envelopes are disjoint. A reply
        // carrying both is not evidence that dispatch failed.
        if (reply.JobId is null && stillCurrent()
            && (reply.Error is "candidate_evaluation_on_battery" or "candidate_evaluation_power_unknown"
            or "AI paused by Gaming — Return to AI." or "evaluation_busy" or "candidate_license_evidence_missing"
            or "candidate_license_metadata_changed" or "candidate_license_review_required"
            or "candidate_evaluation_reviewed_pin_changed" or "candidate_provenance_unavailable"
            or GeneralChatPublisherPipeline.EvaluationRefusal))
            return new(null, reply.Error);
        return reply.Error is null && IsCanonicalJobId(reply.JobId)
            ? new(new Receipt(reply.JobId!, file.CandidateKey, Peer) { ReviewedCandidate = Candidate }, null)
            : new(null, null);
    }
}
