using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One desktop-owner-reviewed disabled enrollment. No session or role activation.</summary>
internal sealed class CorporateNamedAccountEnrollmentActions(Func<bool> corporate,
    Func<CorporateHumanInstallationBootstrap?> bootstrap, TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private Pending? _pending;
    private CreatedReceipt? _receipt;
    private bool _committing;
    private bool _retired;
    private sealed record Pending(string Nonce, long ReviewedAt, CorporateHumanInstallationBootstrap.EnrollmentReview Enrollment)
    {
        public override string ToString() => nameof(Pending);
    }

    private sealed class CreatedReceipt(string nonce, long reviewedAt, CorporateHumanInstallationBootstrap issuer,
        Func<HttpContext, bool> binding)
    {
        internal string Nonce { get; } = nonce;
        internal long ReviewedAt { get; } = reviewedAt;
        internal CorporateHumanInstallationBootstrap Issuer { get; } = issuer;
        internal Func<HttpContext, bool> Binding { get; } = binding;
    }

    private bool Allowed(HttpContext context)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return false;
        if (corporate()) return !context.RequestAborted.IsCancellationRequested;
        lock (_gate)
        {
            _pending = null;
            _receipt = null;
            _retired = true;
        }
        return false;
    }

    internal async Task<IResult> RunAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Allowed(context)) return Denied();
        object? request = await ReadExactAsync(context.Request, context.RequestAborted);
        if (!Allowed(context)) return Denied();
        if (request is CorporateEnrollmentReceiptRequest check) return ReadCreatedReceipt(context, check.CheckReceipt);
        if (request is CorporateEnrollmentProposal proposal)
        {
            lock (_gate)
            {
                if (!Allowed(context)) return Denied();
                if (_committing) return Reply(CorporateNamedAccountSetup.Changed);
                _pending = null;
                long now = clock.GetTimestamp();
                var role = proposal.Role == CorporateNamedAccountReview.Viewer ? CorporateHumanRole.Viewer : CorporateHumanRole.Operator;
                var issuer = bootstrap();
                if (issuer is null) return Reply(CorporateNamedAccountSetup.Unavailable);
                var (review, duplicate) = issuer.ReviewEnrollment(context, proposal.DisplayName, role);
                if (!Allowed(context)) return Denied();
                if (duplicate) return Reply(CorporateNamedAccountEnrollment.Duplicate);
                if (review is null || !Fresh(now)) return Reply(CorporateNamedAccountSetup.Unavailable);
                string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                _pending = new(nonce, now, review);
                return Reply(CorporateNamedAccountEnrollment.Ready, nonce);
            }
        }
        if (request is not CorporateEnrollmentConfirmation confirmation) return Results.BadRequest();

        Pending pending;
        lock (_gate)
        {
            if (!Allowed(context)) return Denied();
            if (_committing || _pending is not { } latest || latest.Nonce != confirmation.Review || !Fresh(latest.ReviewedAt))
                return Reply(CorporateNamedAccountSetup.Changed);
            pending = latest;
            _pending = null;
            _receipt = null;
            _committing = true;
            _retired = false;
        }

        bool Current()
        {
            if (!Fresh(pending.ReviewedAt) || !Allowed(context)
                || !pending.Enrollment.Issuer.SameConfiguredRoots(bootstrap()) || !Allowed(context))
                return false;
            lock (_gate) return !_retired;
        }
        try
        {
            var outcome = pending.Enrollment.Issuer.ConfirmEnrollment(context, pending.Enrollment, confirmation.Password, Current);
            // Capture only the durable commit, not the enrollment row or any
            // credential. A disconnected confirmation can still have committed.
            if (outcome == CorporateHumanVaultOutcome.Applied)
                lock (_gate)
                    if (!_retired && Fresh(pending.ReviewedAt))
                        _receipt = new(pending.Nonce, pending.ReviewedAt, pending.Enrollment.Issuer, pending.Enrollment.Binding);
            if (!Allowed(context)) return Denied();
            return Reply(outcome switch
            {
                CorporateHumanVaultOutcome.Applied => CorporateNamedAccountEnrollment.Created,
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

    private IResult ReadCreatedReceipt(HttpContext context, string nonce)
    {
        CreatedReceipt receipt;
        lock (_gate)
        {
            if (_receipt is { } elapsed && !Fresh(elapsed.ReviewedAt)) _receipt = null;
            if (!Allowed(context)) return Denied();
            if (_committing || _receipt is not { } latest || latest.Nonce != nonce)
                return Reply(CorporateNamedAccountSetup.Unavailable);
            receipt = latest;
        }

        bool sameInstallation = receipt.Issuer.SameConfiguredRoots(bootstrap())
            && receipt.Issuer.IsCurrentAccessReceiptBinding(context, receipt.Binding);
        lock (_gate)
        {
            if (!Allowed(context)) return Denied();
            if (_committing || !ReferenceEquals(_receipt, receipt))
                return Reply(CorporateNamedAccountSetup.Unavailable);
            if (!sameInstallation || !Fresh(receipt.ReviewedAt) || !receipt.Issuer.SameConfiguredRoots(bootstrap()))
            {
                _receipt = null;
                return Reply(CorporateNamedAccountSetup.Unavailable);
            }

            // Only one positively bound read consumes the receipt. An absent
            // receipt never says whether the enrollment happened.
            if (!Allowed(context)) return Denied();
            _receipt = null;
            return Reply(CorporateNamedAccountEnrollment.Created);
        }
    }

    private bool Fresh(long reviewedAt)
    {
        long now = clock.GetTimestamp();
        return now >= reviewedAt && clock.GetElapsedTime(reviewedAt, now) <= Lifetime;
    }

    private static IResult Denied() => Results.StatusCode(StatusCodes.Status403Forbidden);
    private static IResult Reply(string state, string? review = null) =>
        Results.Ok(new CorporateNamedAccountEnrollment(state, review));

    private static async Task<object?> ReadExactAsync(HttpRequest request, CancellationToken token)
    {
        if (!request.HasJsonContentType() || request.ContentLength is > CorporateNamedAccountEnrollment.MaximumRequestBytes)
            return null;
        byte[] data = new byte[CorporateNamedAccountEnrollment.MaximumRequestBytes + 1];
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
            string? name = null, role = null, review = null, receipt = null;
            JsonElement password = default;
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String) return null;
                if (field.NameEquals("displayName") && name is null) name = field.Value.GetString();
                else if (field.NameEquals("role") && role is null) role = field.Value.GetString();
                else if (field.NameEquals("review") && review is null) review = field.Value.GetString();
                else if (field.NameEquals("checkReceipt") && receipt is null) receipt = field.Value.GetString();
                else if (field.NameEquals("password") && password.ValueKind == JsonValueKind.Undefined) password = field.Value;
                else return null;
            }
            if (receipt is not null)
                return name is null && role is null && review is null && password.ValueKind == JsonValueKind.Undefined
                    && CorporateNamedAccountSetup.IsReview(receipt) ? new CorporateEnrollmentReceiptRequest(receipt) : null;
            if (review is null && password.ValueKind == JsonValueKind.Undefined && name is not null
                && CorporateNamedAccountEnrollment.NormalizeDisplayName(name) is string normalized
                && string.Equals(name, normalized, StringComparison.Ordinal) && CorporateNamedAccountEnrollment.IsRole(role))
                return new CorporateEnrollmentProposal(normalized, role!);
            if (name is null && role is null && CorporateNamedAccountSetup.IsReview(review) && password.ValueKind == JsonValueKind.String)
                return new CorporateEnrollmentConfirmation(review!, password.GetString()!);
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
