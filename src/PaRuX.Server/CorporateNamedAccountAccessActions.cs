using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One desktop-owner-reviewed access change, generation invalidation or credential recovery. No sign-in.</summary>
internal sealed class CorporateNamedAccountAccessActions(Func<bool> corporate,
    Func<CorporateHumanInstallationBootstrap?> bootstrap, TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private Pending? _pending;
    private Snapshot? _snapshot;
    private AppliedReceipt? _receipt;
    private sealed class AppliedReceipt(string nonce, long reviewedAt, CorporateHumanInstallationBootstrap issuer,
        string installationId, Func<HttpContext, bool> binding)
    {
        internal string Nonce { get; } = nonce;
        internal long ReviewedAt { get; } = reviewedAt;
        internal CorporateHumanInstallationBootstrap Issuer { get; } = issuer;
        internal string InstallationId { get; } = installationId;
        internal Func<HttpContext, bool> Binding { get; } = binding;
    }
    private sealed class Snapshot(string nonce, long reviewedAt, CorporateHumanInstallationBootstrap issuer,
        CorporateHumanReviewStamp stamp)
    {
        internal string Nonce { get; } = nonce;
        internal long ReviewedAt { get; } = reviewedAt;
        internal CorporateHumanInstallationBootstrap Issuer { get; } = issuer;
        internal CorporateHumanReviewStamp Stamp { get; } = stamp;
    }
    private bool _committing;
    private bool _retired;
    private sealed record Pending(string Nonce, long ReviewedAt, CorporateHumanInstallationBootstrap.AccessReview Access)
    {
        public override string ToString() => nameof(Pending);
    }

    private bool Allowed(HttpContext context)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return false;
        if (corporate()) return !context.RequestAborted.IsCancellationRequested;
        lock (_gate)
        {
            _pending = null;
            _snapshot = null;
            _receipt = null;
            _retired = true;
        }
        return false;
    }

    internal IResult Read(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Allowed(context)) return Denied();
        lock (_gate)
        {
            if (_committing) return Results.Ok(new CorporateNamedAccountAccessSnapshot(
                CorporateNamedAccountReviewEndpoints.Project(null), null));
            if (!Allowed(context)) return Denied();
            _snapshot = null;
            _pending = null;
            var issuer = bootstrap();
            var view = issuer?.ReviewAccounts(context);
            if (!Allowed(context) || view is { State: CorporateHumanInstallationState.Denied }) return Denied();
            var projection = CorporateNamedAccountReviewEndpoints.Project(view);
            string? selection = null;
            if (issuer is not null && view is { State: CorporateHumanInstallationState.ReviewedAccounts, Accounts: { } registry })
            {
                selection = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                _snapshot = new(selection, clock.GetTimestamp(), issuer, new(registry.InstallationId, registry.Revision));
                context.Response.Headers[CorporateNamedAccountAccess.RenameCapabilityHeader] = "1";
                context.Response.Headers[CorporateNamedOwnerActivity.CapabilityHeader] = "1";
                context.Response.Headers[CorporateNamedAccountEnrollment.ReceiptCapabilityHeader] = "1";
            }
            return Results.Ok(new CorporateNamedAccountAccessSnapshot(projection, selection));
        }
    }

    internal CorporateHumanReviewStamp? NamedSignInStamp(HttpContext context, string selected)
    {
        if (!Allowed(context)) return null;
        lock (_gate)
        {
            if (_committing || _snapshot is not { } shown || shown.Nonce != selected
                || !Fresh(shown.ReviewedAt) || !shown.Issuer.SameConfiguredRoots(bootstrap()) || !Allowed(context))
                return null;
            return shown.Stamp;
        }
    }

    internal string? WhileNamedSignInReviewed(HttpContext context, string selected, CorporateHumanReviewStamp expected,
        Func<string?> issue)
    {
        // Follow the existing review->vault order. The access action never
        // waits for a new review slot while an earlier operation holds it.
        if (!Monitor.TryEnter(_gate)) return null;
        try
        {
            return NamedSignInStamp(context, selected) == expected ? issue() : null;
        }
        finally { Monitor.Exit(_gate); }
    }

    internal async Task<IResult> ReadOwnerHistoryAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Allowed(context)) return Denied();
        var request = await ReadOwnerHistoryRequestAsync(context.Request, context.RequestAborted);
        if (!Allowed(context)) return Denied();
        if (request is null) return Results.BadRequest();

        Snapshot? shown;
        lock (_gate)
        {
            shown = _snapshot;
            if (shown?.Nonce != request.Selection || !OwnsReview())
                return Allowed(context) ? Unconfirmed() : Denied();
        }

        var history = shown!.Issuer.ReadNamedOwnerHistory(context, shown.Stamp, request, OwnsReview);
        bool available = history?.IsDisplayable(request.RequestId) == true && OwnsReview();
        return !Allowed(context) ? Denied() : available ? Results.Ok(history) : Unconfirmed();

        bool OwnsReview()
        {
            lock (_gate)
                return !_committing && shown is not null && ReferenceEquals(shown, _snapshot) && Fresh(shown.ReviewedAt)
                    && Allowed(context) && shown.Issuer.SameConfiguredRoots(bootstrap()) && Allowed(context);
        }

        IResult Unconfirmed() => Results.Ok(new CorporateNamedOwnerHistory(
            CorporateNamedOwnerHistory.Unavailable, request.RequestId, []));
    }

    internal async Task<IResult> ReadOwnerActivityAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Allowed(context)) return Denied();
        var request = await ReadHistoryBodyAsync<CorporateNamedOwnerActivityRequest>(context.Request, context.RequestAborted,
            CorporateNamedOwnerActivity.MaximumRequestBytes);
        if (!Allowed(context)) return Denied();
        if (request?.IsValid() != true) return Results.BadRequest();

        Snapshot? shown;
        lock (_gate)
        {
            shown = _snapshot;
            if (shown?.Nonce != request.Selection || !OwnsReview())
                return Allowed(context) ? Unconfirmed() : Denied();
        }

        var history = shown!.Issuer.ReadNamedOwnerActivity(context, shown.Stamp, request, OwnsReview);
        bool available = history?.IsDisplayable(request.RequestId) == true && OwnsReview();
        return !Allowed(context) ? Denied() : available ? Results.Ok(history) : Unconfirmed();

        bool OwnsReview()
        {
            lock (_gate)
                return !_committing && shown is not null && ReferenceEquals(shown, _snapshot) && Fresh(shown.ReviewedAt)
                    && Allowed(context) && shown.Issuer.SameConfiguredRoots(bootstrap()) && Allowed(context);
        }

        IResult Unconfirmed() => Results.Ok(new CorporateNamedOwnerActivity(
            CorporateNamedOwnerActivity.Unavailable, request.RequestId, false, []));
    }

    private static async Task<CorporateNamedOwnerHistoryRequest?> ReadOwnerHistoryRequestAsync(HttpRequest request, CancellationToken ct)
    {
        var parsed = await ReadHistoryBodyAsync<CorporateNamedOwnerHistoryRequest>(request, ct,
            CorporateNamedOwnerHistory.MaximumRequestBytes);
        return parsed?.IsValid() == true ? parsed : null;
    }

    private static async Task<T?> ReadHistoryBodyAsync<T>(HttpRequest request, CancellationToken ct, int cap) where T : class
    {
        if (!request.HasJsonContentType() || (request.ContentLength is long length && length > cap)) return null;
        var buffer = new byte[cap + 1];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int next = await request.Body.ReadAsync(buffer.AsMemory(read), budget.Token);
                if (next == 0) break;
                read += next;
            }
            if (read > cap) return null;
            return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, read), HistoryWire);
        }
        catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or InvalidOperationException)
        { return null; }
    }

    private static readonly JsonSerializerOptions HistoryWire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 2
    };

    internal async Task<IResult> RunAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Allowed(context)) return Denied();
        object? request = await ReadExactAsync(context.Request, context.RequestAborted);
        if (!Allowed(context)) return Denied();
        if (request is CorporateNamedAccessReceiptRequest check)
            return ReadAppliedReceipt(context, check.CheckReceipt);
        if (request is CorporateNamedAccessProposal proposal)
        {
            lock (_gate)
            {
                if (!Allowed(context)) return Denied();
                if (_committing) return Reply(CorporateNamedAccountAccess.Busy);
                if (_snapshot is not { } shown || shown.Nonce != proposal.Selection || !Fresh(shown.ReviewedAt)
                    || !shown.Issuer.SameConfiguredRoots(bootstrap())) return Reply(CorporateNamedAccountSetup.Changed);
                _pending = null;
                long now = clock.GetTimestamp();
                var review = shown.Issuer.ReviewNamedAccess(context, proposal, shown.Stamp);
                if (!Allowed(context)) return Denied();
                if (review is null || !Fresh(now)) return Reply(CorporateNamedAccountSetup.Changed);
                string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                _pending = new(nonce, now, review);
                return Reply(CorporateNamedAccountAccess.Ready, nonce);
            }
        }
        string nonceToConfirm;
        string? replacement;
        switch (request)
        {
            case CorporateNamedAccessConfirmation plain:
                (nonceToConfirm, replacement) = (plain.Review, null);
                break;
            case CorporateNamedCredentialConfirmation recovery:
                (nonceToConfirm, replacement) = (recovery.Review, recovery.Password);
                break;
            default:
                return Results.BadRequest();
        }

        Pending pending;
        AppliedReceipt? prior;
        lock (_gate)
        {
            if (!Allowed(context)) return Denied();
            if (_committing) return Reply(CorporateNamedAccountAccess.Busy);
            if (_pending is not { } latest || latest.Nonce != nonceToConfirm || !Fresh(latest.ReviewedAt)
                || (latest.Access.Action == CorporateNamedAccountAccess.Recover) != (replacement is not null))
                return Reply(CorporateNamedAccountSetup.Changed);
            pending = latest;
            _pending = null;
            _snapshot = null;
            prior = _receipt;
            _receipt = null;
            _committing = true;
            _retired = false;
        }

        bool Current()
        {
            if (!Fresh(pending.ReviewedAt) || !Allowed(context)
                || !pending.Access.Issuer.SameConfiguredRoots(bootstrap()) || !Allowed(context))
                return false;
            lock (_gate) return !_retired;
        }
        try
        {
            var outcome = pending.Access.Issuer.ConfirmNamedAccess(context, pending.Access, Current, replacement);
            // Capture only a successful durable commit, even if its HTTP response
            // can no longer reach the original caller. Never retain the password or account row.
            if (outcome == CorporateHumanVaultOutcome.Applied)
                lock (_gate)
                    if (!_retired && Fresh(pending.ReviewedAt))
                        _receipt = new(pending.Nonce, pending.ReviewedAt, pending.Access.Issuer,
                            pending.Access.Stamp.InstallationId, pending.Access.Binding);
            // A definite refusal on the same live vault did not supersede the
            // earlier historical result. Keep its exact nonce and original clock;
            // ambiguous writes, successful supersession and changed custody retire it.
            if (outcome is CorporateHumanVaultOutcome.InvalidCredential or CorporateHumanVaultOutcome.ReviewChanged
                && prior is not null && prior.InstallationId == pending.Access.Stamp.InstallationId
                && Fresh(prior.ReviewedAt) && Current() && prior.Issuer.SameConfiguredRoots(bootstrap())
                && prior.Issuer.IsCurrentAccessReceiptBinding(context, prior.Binding) && Current())
                lock (_gate)
                    if (!_retired && Fresh(prior.ReviewedAt))
                        _receipt = prior;
            if (!Allowed(context)) return Denied();
            return Reply(outcome switch
            {
                CorporateHumanVaultOutcome.Applied => CorporateNamedAccountAccess.Applied,
                CorporateHumanVaultOutcome.InvalidCredential => CorporateNamedAccountEnrollment.InvalidPassword,
                CorporateHumanVaultOutcome.ReviewChanged or CorporateHumanVaultOutcome.Denied => CorporateNamedAccountSetup.Changed,
                _ => CorporateNamedAccountSetup.Unavailable
            });
        }
        finally
        {
            lock (_gate) _committing = false;
        }
    }

    private IResult ReadAppliedReceipt(HttpContext context, string nonce)
    {
        AppliedReceipt? receipt;
        lock (_gate)
        {
            if (_receipt is { } elapsed && !Fresh(elapsed.ReviewedAt)) _receipt = null;
            receipt = _receipt;
            if (_committing || receipt is null || receipt.Nonce != nonce)
                return Allowed(context) ? Reply(CorporateNamedAccountSetup.Unavailable) : Denied();
        }
        bool binding = receipt.Issuer.SameConfiguredRoots(bootstrap()) && receipt.Issuer.IsCurrentAccessReceiptBinding(context, receipt.Binding);
        lock (_gate)
        {
            if (!Allowed(context)) return Denied();
            if (_committing || !ReferenceEquals(_receipt, receipt)) return Reply(CorporateNamedAccountSetup.Unavailable);
            if (!binding || !Fresh(receipt.ReviewedAt) || !receipt.Issuer.SameConfiguredRoots(bootstrap()))
            {
                _receipt = null;
                return Reply(CorporateNamedAccountSetup.Unavailable);
            }
            return Allowed(context) ? Reply(CorporateNamedAccountAccess.Applied) : Denied();
        }
    }

    private bool Fresh(long reviewedAt)
    {
        long now = clock.GetTimestamp();
        return now >= reviewedAt && clock.GetElapsedTime(reviewedAt, now) <= Lifetime;
    }

    private static IResult Denied() => Results.StatusCode(StatusCodes.Status403Forbidden);
    private static IResult Reply(string state, string? review = null) =>
        Results.Ok(new CorporateNamedAccountAccess(state, review));

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };

    private static async Task<object?> ReadExactAsync(HttpRequest request, CancellationToken token)
    {
        if (!request.HasJsonContentType() || request.ContentLength is > CorporateNamedAccountAccess.MaximumRenameRequestBytes)
            return null;
        byte[] data = new byte[CorporateNamedAccountAccess.MaximumRenameRequestBytes + 1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            int length = 0;
            while (length < data.Length)
            {
                int read = await request.Body.ReadAsync(data.AsMemory(length), timeout.Token);
                if (read == 0) break;
                length += read;
            }
            if (length == data.Length) return null;
            using var document = JsonDocument.Parse(data.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            bool needsRenameLimit = length > CorporateNamedAccountAccess.MaximumRequestBytes;
            if (document.RootElement.TryGetProperty("checkReceipt", out _))
            {
                if (needsRenameLimit) return null;
                var check = document.RootElement.Deserialize<CorporateNamedAccessReceiptRequest>(Wire);
                return CorporateNamedAccountSetup.IsReview(check?.CheckReceipt) ? check : null;
            }
            if (document.RootElement.TryGetProperty("review", out _))
            {
                if (needsRenameLimit) return null;
                if (document.RootElement.TryGetProperty("password", out _))
                {
                    var recovery = document.RootElement.Deserialize<CorporateNamedCredentialConfirmation>(Wire);
                    return recovery?.Password is not null && CorporateNamedAccountSetup.IsReview(recovery.Review) ? recovery : null;
                }
                var confirm = document.RootElement.Deserialize<CorporateNamedAccessConfirmation>(Wire);
                return CorporateNamedAccountSetup.IsReview(confirm?.Review) ? confirm : null;
            }
            var proposal = document.RootElement.Deserialize<CorporateNamedAccessProposal>(Wire);
            return proposal is not null && proposal.IsValid()
                && (!needsRenameLimit || proposal.Action == CorporateNamedAccountAccess.Rename) ? proposal : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
