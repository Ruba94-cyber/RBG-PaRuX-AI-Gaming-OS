using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal enum ComicPanelPhase { NotStarted, Submitting, Accepted, Unconfirmed, Completed, Failed, Cancelled }
internal enum ComicPanelRemotePhase { Completed, Failed, Cancelled, Unconfirmed }
internal enum ComicPanelRunResult { Complete, NeedsReview, Stopped, ScopeChanged, StorageUnavailable, Busy, Invalid }

internal sealed record ComicPanelScope(string ChatId, string StoryId, string RevisionId);
internal sealed record ComicPanelPlan(string PanelId, int Number, string Caption, string Prompt)
{
    // Allocate on insertion; carry the ID explicitly when an edit preserves that logical panel.
    // The ordinal is presentation order, never the ID or a recovery key.
    internal static ComicPanelPlan New(int number, string caption, string prompt) =>
        new(Guid.NewGuid().ToString("N"), number, caption, prompt);
}
internal sealed record ComicPanelReference(string ChatId, string AttachmentId, string Sha256);
internal sealed record ComicPanelAsset(string AttachmentId, string Sha256, long Length, string MediaType);
internal sealed record ComicPanelState(ComicPanelPhase Phase = ComicPanelPhase.NotStarted,
    string? AttemptId = null, string? JobId = null, ComicPanelAsset? Asset = null, ComicPanelReference? Reference = null);
internal sealed record ComicPanelItem(ComicPanelPlan Panel, ComicPanelState State);
internal sealed record ComicPanelRequest(ComicPanelScope Scope, ComicPanelPlan Panel, string AttemptId, ComicPanelReference? Reference);
internal sealed record ComicPanelJob(string Id, string Kind);
internal sealed record ComicPanelObservation(ComicPanelJob Job, ComicPanelRemotePhase Phase, ComicPanelAsset? Asset = null);

/// <summary>Adapter contract: trusted local Core only. Observe never starts a job; output must be copied
/// into private, bounded staging and validated by the adapter. Commit must atomically compare the
/// exact current scope/panel/prior state, and adopt staged bytes only on a completed-state commit.</summary>
internal interface IComicPanelRenderPort
{
    bool IsCurrent(ComicPanelScope scope);
    Task<bool> CommitAsync(ComicPanelScope scope, ComicPanelPlan panel, ComicPanelState expected,
        ComicPanelState replacement, CancellationToken ct);
    Task<ComicPanelJob?> CreateAsync(ComicPanelRequest request, CancellationToken ct);
    Task<ComicPanelObservation?> ObserveAsync(ComicPanelRequest request, ComicPanelJob job, CancellationToken ct);
    // Cleanup must use the still-valid transport that admitted this exact attempt.
    // If that transport or its ownership is gone, do not reconnect, retry, or use another runtime.
    Task CancelOwnedAsync(ComicPanelRequest request, ComicPanelJob job, CancellationToken ct);
}

/// <summary>Runs a frozen ordered revision. A journaled attempt is never silently resubmitted.</summary>
internal sealed class ComicPanelRenderCoordinator
{
    private const int MaximumPanels = 12;
    private const long MaximumAssetBytes = 32 * 1024 * 1024;
    private int _running;

    internal async Task<ComicPanelRunResult> RunAsync(ComicPanelScope scope,
        IReadOnlyList<ComicPanelItem> ordered, ComicPanelReference? reference,
        IComicPanelRenderPort port, bool reviewKnownJobs, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) return ComicPanelRunResult.Busy;
        try
        {
            if (ordered.Count is < 1 or > MaximumPanels || !StableKey(scope.ChatId) ||
                !StableKey(scope.StoryId) || !StableKey(scope.RevisionId) ||
                (reference is not null && (reference.ChatId != scope.ChatId ||
                    !StableKey(reference.AttachmentId) || !Digest(reference.Sha256)))) return ComicPanelRunResult.Invalid;
            ComicPanelItem[] panels = ordered.ToArray(); // bounds above; callers supply a frozen same-chat revision
            if (panels.Length is < 1 or > MaximumPanels ||
                panels.Select(i => i.Panel.PanelId).Distinct(StringComparer.Ordinal).Count() != panels.Length ||
                panels.Select(i => i.State.JobId).OfType<string>().GroupBy(id => id).Any(group => group.Count() > 1) ||
                panels.Select(i => i.State.AttemptId).OfType<string>().GroupBy(id => id).Any(group => group.Count() > 1) ||
                panels.Where((item, index) => !ValidPanel(item, index + 1) || (item.State.Phase != ComicPanelPhase.NotStarted && item.State.Reference != reference)).Any())
                return ComicPanelRunResult.Invalid;
            var knownJobs = new HashSet<string>(panels.Select(i => i.State.JobId).OfType<string>(), StringComparer.Ordinal);
            // One attachment ID can belong to only one panel output. A reference is
            // an input, never a reusable output receipt, even for an edit.
            var occupiedAttachments = new HashSet<string>(StringComparer.Ordinal);
            if (reference is not null) occupiedAttachments.Add(reference.AttachmentId);
            foreach (ComicPanelItem item in panels)
                if (item.State.Asset is { } asset && !occupiedAttachments.Add(asset.AttachmentId))
                    return ComicPanelRunResult.Invalid;

            string expectedKind = reference is null ? "image" : "edit";

            foreach (ComicPanelItem item in panels)
            {
                if (ct.IsCancellationRequested) return ComicPanelRunResult.Stopped;
                if (!port.IsCurrent(scope)) return ComicPanelRunResult.ScopeChanged;
                ComicPanelState state = item.State;
                if (state.Phase == ComicPanelPhase.Completed) continue;
                if (reviewKnownJobs && state.Phase == ComicPanelPhase.NotStarted) return ComicPanelRunResult.NeedsReview;
                if (state.Phase is ComicPanelPhase.Failed or ComicPanelPhase.Cancelled or ComicPanelPhase.Submitting ||
                    (state.Phase is ComicPanelPhase.Accepted or ComicPanelPhase.Unconfirmed &&
                        (!reviewKnownJobs || state.JobId is null))) return ComicPanelRunResult.NeedsReview;

                var request = new ComicPanelRequest(scope, item.Panel, state.AttemptId ?? Guid.NewGuid().ToString("N"), reference);
                ComicPanelJob? job = state.JobId is { } knownId ? new(knownId, expectedKind) : null;
                bool createdByRun = false;
                try
                {
                    if (state.Phase == ComicPanelPhase.NotStarted)
                    {
                        ComicPanelState submitting = new(ComicPanelPhase.Submitting, request.AttemptId, Reference: reference);
                        if (!await port.CommitAsync(scope, item.Panel, state, submitting, ct).ConfigureAwait(false))
                            return ComicPanelRunResult.StorageUnavailable;
                        state = submitting;
                        ct.ThrowIfCancellationRequested();
                        if (!port.IsCurrent(scope)) return ComicPanelRunResult.ScopeChanged;
                        ComicPanelJob? received;
                        try { received = await port.CreateAsync(request, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception) { received = null; }
                        if (received is null || !CanonicalId(received.Id) || received.Kind != expectedKind ||
                            !knownJobs.Add(received.Id))
                        {
                            if (port.IsCurrent(scope) && !ct.IsCancellationRequested)
                                return await MarkUnconfirmed(scope, item.Panel, state, port, ct).ConfigureAwait(false);
                            return ct.IsCancellationRequested ? ComicPanelRunResult.Stopped : ComicPanelRunResult.ScopeChanged;
                        }
                        job = received;
                        createdByRun = true;
                        ct.ThrowIfCancellationRequested();
                        if (!port.IsCurrent(scope))
                        {
                            await CancelKnownAsync(port, request, job).ConfigureAwait(false);
                            return ComicPanelRunResult.ScopeChanged;
                        }
                        ComicPanelState accepted = state with { Phase = ComicPanelPhase.Accepted, JobId = job.Id };
                        if (!await port.CommitAsync(scope, item.Panel, state, accepted, ct).ConfigureAwait(false))
                        {
                            await CancelKnownAsync(port, request, job).ConfigureAwait(false);
                            return ComicPanelRunResult.StorageUnavailable;
                        }
                        state = accepted;
                    }

                    if (job is null) return ComicPanelRunResult.NeedsReview;
                    ct.ThrowIfCancellationRequested();
                    if (!port.IsCurrent(scope))
                    {
                        if (createdByRun) await CancelKnownAsync(port, request, job).ConfigureAwait(false);
                        return ComicPanelRunResult.ScopeChanged;
                    }
                    ComicPanelObservation? observation;
                    try { observation = await port.ObserveAsync(request, job, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception) { observation = null; }
                    ct.ThrowIfCancellationRequested();
                    if (!port.IsCurrent(scope))
                    {
                        bool terminal = observation?.Job == job && observation.Phase is
                            ComicPanelRemotePhase.Completed or ComicPanelRemotePhase.Failed or ComicPanelRemotePhase.Cancelled;
                        if (createdByRun && !terminal)
                            await CancelKnownAsync(port, request, job).ConfigureAwait(false);
                        return ComicPanelRunResult.ScopeChanged;
                    }
                    if (observation?.Job != job)
                        return await MarkUnconfirmed(scope, item.Panel, state, port, ct).ConfigureAwait(false);
                    ComicPanelState? next = observation.Phase switch
                    {
                        ComicPanelRemotePhase.Completed when ValidAsset(observation.Asset) &&
                            occupiedAttachments.Add(observation.Asset!.AttachmentId) =>
                            state with { Phase = ComicPanelPhase.Completed, Asset = observation.Asset },
                        ComicPanelRemotePhase.Failed when observation.Asset is null =>
                            state with { Phase = ComicPanelPhase.Failed },
                        ComicPanelRemotePhase.Cancelled when observation.Asset is null =>
                            state with { Phase = ComicPanelPhase.Cancelled },
                        _ => null
                    };
                    if (next is null)
                        return await MarkUnconfirmed(scope, item.Panel, state, port, ct).ConfigureAwait(false);
                    if (!await port.CommitAsync(scope, item.Panel, state, next, ct).ConfigureAwait(false))
                        return ComicPanelRunResult.StorageUnavailable;
                    if (next.Phase != ComicPanelPhase.Completed) return ComicPanelRunResult.NeedsReview;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (createdByRun && job is not null) await CancelKnownAsync(port, request, job).ConfigureAwait(false);
                    return ComicPanelRunResult.Stopped;
                }
            }
            return ComicPanelRunResult.Complete;
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private static async Task CancelKnownAsync(IComicPanelRenderPort port, ComicPanelRequest request, ComicPanelJob job)
    {
        // This best-effort cleanup uses the exact known job; Stop is not a terminal receipt.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await port.CancelOwnedAsync(request, job, cleanup.Token).WaitAsync(cleanup.Token).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static async Task<ComicPanelRunResult> MarkUnconfirmed(ComicPanelScope scope, ComicPanelPlan panel,
        ComicPanelState state, IComicPanelRenderPort port, CancellationToken ct) =>
        await port.CommitAsync(scope, panel, state, state with { Phase = ComicPanelPhase.Unconfirmed }, ct)
            .ConfigureAwait(false) ? ComicPanelRunResult.NeedsReview : ComicPanelRunResult.StorageUnavailable;

    private static bool ValidPanel(ComicPanelItem item, int number)
    {
        ComicPanelPlan p = item.Panel;
        ComicPanelState s = item.State;
        if (!CanonicalId(p.PanelId) || p.Number != number || string.IsNullOrWhiteSpace(p.Caption) ||
            p.Caption.Length > 2_000 || string.IsNullOrWhiteSpace(p.Prompt) || p.Prompt.Length > 4_000)
            return false;
        return s.Phase switch
        {
            ComicPanelPhase.NotStarted => s.AttemptId is null && s.JobId is null && s.Asset is null && s.Reference is null,
            ComicPanelPhase.Submitting => CanonicalId(s.AttemptId) && s.JobId is null && s.Asset is null,
            ComicPanelPhase.Unconfirmed => CanonicalId(s.AttemptId) && (s.JobId is null || CanonicalId(s.JobId)) && s.Asset is null,
            ComicPanelPhase.Accepted or ComicPanelPhase.Cancelled or ComicPanelPhase.Failed =>
                CanonicalId(s.AttemptId) && CanonicalId(s.JobId) && s.Asset is null,
            ComicPanelPhase.Completed => CanonicalId(s.AttemptId) && CanonicalId(s.JobId) && ValidAsset(s.Asset),
            _ => false
        };
    }

    private static bool ValidAsset(ComicPanelAsset? asset) =>
        asset is { Length: > 0 and <= MaximumAssetBytes, MediaType: "image/png" or "image/jpeg" } &&
        StableKey(asset.AttachmentId) && Digest(asset.Sha256);
    private static bool StableKey(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool CanonicalId(string? value) => value is { Length: 32 } && Hex(value) && value.Any(c => c != '0');
    private static bool Digest(string? value) => value is { Length: 64 } && Hex(value);
    private static bool Hex(string value) => value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
