namespace PaRuX.Server.Connectors;

internal sealed class MicrosoftOAuthDesktopLoopbackResult(MicrosoftOAuthCallbackStatus status,
    MicrosoftOAuthDesktopLoopbackResult.Handoff? handoff = null)
{
    internal MicrosoftOAuthCallbackStatus Status { get; } = status;

    // The callback status is a browser receipt, not permission to exchange a code.
    internal MicrosoftOAuthCallbackAuthorization? TryTakeAuthorization(Guid verifiedOwnerSession,
        CancellationToken verifiedOwnerEpoch) => handoff?.TryTake(verifiedOwnerSession, verifiedOwnerEpoch);

    internal ExchangeClaim? TryTakeExchange(MicrosoftOAuthTransactions.Binding expected,
        CancellationToken verifiedOwnerEpoch) => handoff?.TryTakeExchange(expected, verifiedOwnerEpoch);

    internal sealed record ExchangeClaim(MicrosoftOAuthCallbackAuthorization Authorization, ExchangeAuthority Authority)
    {
        public override string ToString() => "Microsoft OAuth exchange claim (redacted)";
    }

    internal sealed class ExchangeAuthority(InternetSettingsService internet, CancellationToken internetEpoch,
        CancellationToken ownerEpoch, CancellationToken originalCaller, TimeProvider clock, long started)
    {
        internal InternetSettingsService Internet { get; } = internet;
        internal CancellationToken InternetEpoch { get; } = internetEpoch;
        internal CancellationToken OwnerEpoch { get; } = ownerEpoch;
        internal CancellationToken OriginalCaller { get; } = originalCaller;
        internal TimeProvider Clock { get; } = clock;
        internal bool IsCurrent => OwnerEpoch.CanBeCanceled && !OwnerEpoch.IsCancellationRequested
            && !OriginalCaller.IsCancellationRequested && !InternetEpoch.IsCancellationRequested
            && Internet.SwitchOffToken == InternetEpoch
            && Clock.GetElapsedTime(started) is var elapsed && elapsed >= TimeSpan.Zero
            && elapsed < MicrosoftOAuthTransactions.Lifetime;
    }

    internal sealed class Handoff(MicrosoftOAuthCallbackAuthorization authorization, Guid ownerSession,
        CancellationToken ownerEpoch, InternetSettingsService internet, CancellationToken internetEpoch, CancellationToken caller,
        TimeProvider clock, long started)
    {
        private MicrosoftOAuthCallbackAuthorization? _authorization = authorization;

        private bool IsCurrent()
        {
            TimeSpan elapsed = clock.GetElapsedTime(started);
            return !ownerEpoch.IsCancellationRequested && !internetEpoch.IsCancellationRequested
                && !caller.IsCancellationRequested && elapsed >= TimeSpan.Zero
                && elapsed < MicrosoftOAuthTransactions.Lifetime;
        }

        internal ExchangeClaim? TryTakeExchange(MicrosoftOAuthTransactions.Binding expected, CancellationToken epoch)
        {
            if (Volatile.Read(ref _authorization)?.Exchange.Binding != expected
                || !MicrosoftOAuthTransactions.ValidBinding(expected))
                return null;
            return TryTake(expected.OwnerSessionId, epoch) is { } value
                ? new(value, new(internet, internetEpoch, ownerEpoch, caller, clock, started)) : null;
        }

        internal MicrosoftOAuthCallbackAuthorization? TryTake(Guid requestedOwner, CancellationToken requestedEpoch)
        {
            if (requestedOwner != ownerSession || requestedEpoch != ownerEpoch) return null;
            if (!IsCurrent())
            {
                Interlocked.Exchange(ref _authorization, null);
                return null;
            }
            // Only the exact owner can consume this handoff, once. The exchange
            // adapter must still use the same epochs to fence any later network work.
            MicrosoftOAuthCallbackAuthorization? value = Interlocked.Exchange(ref _authorization, null);
            return IsCurrent() ? value : null;
        }
    }
}

/// <summary>One reviewed Microsoft native authorization callback. The caller must pass a
/// verified local owner/role epoch and publisher-approved registration; this has no public
/// route and never launches a browser, exchanges tokens, or reads provider data.</summary>
internal static class MicrosoftOAuthDesktopLoopback
{
    internal static async Task<MicrosoftOAuthDesktopLoopbackResult> ReadOnceAsync(
        MicrosoftOAuthTransactions.Binding binding, Guid verifiedOwnerSession, CancellationToken ownerEpoch,
        bool reviewed, InternetSettingsService internet, Action<Uri> reviewAuthorization,
        CancellationToken caller = default, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(reviewAuthorization);
        TimeProvider time = clock ?? TimeProvider.System;
        long startedAt = time.GetTimestamp();
        CancellationToken internetEpoch = internet.SwitchOffToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller, ownerEpoch, internetEpoch);
        lifetime.CancelAfter(MicrosoftOAuthTransactions.Lifetime);
        CancellationToken ct = lifetime.Token;
        if (ct.IsCancellationRequested) return new(MicrosoftOAuthCallbackStatus.Cancelled);
        if (!reviewed || verifiedOwnerSession != binding.OwnerSessionId || !ownerEpoch.CanBeCanceled ||
            !internet.GetEnabled() ||
            !MicrosoftOAuthTransactions.ValidBinding(binding))
            return new(MicrosoftOAuthCallbackStatus.Rejected);
        int expectedPort = new Uri(binding.RedirectUri).Port;
        using var transactions = new MicrosoftOAuthTransactions(time);
        await using WebApplication app = DesktopOAuthLoopbackHost.Create(expectedPort);
        var completion = new TaskCompletionSource<MicrosoftOAuthDesktopLoopbackResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        app.Run(HandleAsync);
        bool started = false;
        try
        {
            try
            {
                await app.StartAsync(ct).ConfigureAwait(false);
                started = true;
            }
            catch (Exception ex) when (ex is IOException)
            {
                return new(ct.IsCancellationRequested ? MicrosoftOAuthCallbackStatus.Cancelled : MicrosoftOAuthCallbackStatus.Rejected);
            }

            // Unlike the Google Desktop registration, this reviewed Microsoft
            // configuration uses a registered IPv4 literal and the exact fixed port.
            // Binding failure must not silently choose another callback endpoint.
            if (DesktopOAuthLoopbackHost.ObservedPort(app) != expectedPort ||
                !transactions.TryBegin(binding, out var authorization) || authorization is null)
                return new(MicrosoftOAuthCallbackStatus.Rejected);
            ct.ThrowIfCancellationRequested();
            Volatile.Write(ref active, 1);
            reviewAuthorization(AuthorizationUri(binding, authorization));
            MicrosoftOAuthDesktopLoopbackResult received = await completion.Task.WaitAsync(ct).ConfigureAwait(false);
            return ct.IsCancellationRequested ? new(MicrosoftOAuthCallbackStatus.Cancelled) : received;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(MicrosoftOAuthCallbackStatus.Cancelled);
        }
        finally
        {
            Volatile.Write(ref active, 0);
            if (started) await DesktopOAuthLoopbackHost.StopAsync(app).ConfigureAwait(false);
        }

        async Task HandleAsync(HttpContext context)
        {
            if (Volatile.Read(ref active) == 0 || ct.IsCancellationRequested ||
                DesktopOAuthLoopbackHost.GetEndpoint(context, MicrosoftOAuthTransactions.CallbackPath, expectedPort)
                    is not { } endpoint)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
            MicrosoftOAuthCallbackStatus status = MicrosoftOAuthCallback.Handle(transactions, binding, binding.RedirectUri,
                endpoint.Local, endpoint.Remote, context.Request.Method, MicrosoftOAuthTransactions.CallbackPath,
                endpoint.RawQuery, out var code, request.Token);
            if (status is not (MicrosoftOAuthCallbackStatus.CodeAccepted or MicrosoftOAuthCallbackStatus.ProviderDenied))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            try
            {
                await DesktopOAuthLoopbackHost.FinishBrowserReplyAsync(context, request.Token).ConfigureAwait(false);
                completion.TrySetResult(request.IsCancellationRequested
                    ? new(MicrosoftOAuthCallbackStatus.Cancelled)
                    : new(status, code is null ? null : new MicrosoftOAuthDesktopLoopbackResult.Handoff(
                        code, verifiedOwnerSession, ownerEpoch, internet, internetEpoch, caller, time, startedAt)));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                completion.TrySetResult(new(MicrosoftOAuthCallbackStatus.Cancelled));
            }
        }
    }

    private static Uri AuthorizationUri(MicrosoftOAuthTransactions.Binding binding,
        MicrosoftOAuthTransactions.AuthorizationRequest request)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["client_id"] = binding.ClientId.ToString("D"),
            ["response_type"] = "code",
            ["response_mode"] = "query",
            ["redirect_uri"] = binding.RedirectUri,
            ["scope"] = binding.Scope,
            // A reviewed linking attempt is selecting an account, not silently
            // accepting whichever session the system browser already holds.
            ["prompt"] = "select_account",
            ["state"] = request.State,
            ["code_challenge"] = request.CodeChallenge,
            ["code_challenge_method"] = request.CodeChallengeMethod
        };
        return new Uri("https://login.microsoftonline.com/" + binding.TenantId.ToString("D") + "/oauth2/v2.0/authorize?"
            + string.Join('&', query.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value))));
    }
}
