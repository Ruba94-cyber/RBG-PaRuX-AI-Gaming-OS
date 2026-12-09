using System.Net;

namespace PaRuX.Server.Connectors;

internal sealed record GoogleDriveDesktopLoopbackResult(GoogleDriveDesktopCallbackStatus Status,
    GoogleDriveDesktopCallbackAuthorization? Authorization = null);

/// <summary>One reviewed desktop attempt on a private IPv4 loopback endpoint. No browser
/// launches, token exchange, account linking, provider reads, or durable credentials.</summary>
internal static class GoogleDriveDesktopLoopback
{
    internal static async Task<GoogleDriveDesktopLoopbackResult> ReadOnceAsync(
        GoogleDriveOwnerContext owner, Guid profileId, string clientId, bool reviewed, InternetSettingsService internet,
        Action<Uri> reviewAuthorizationUri, CancellationToken caller = default)
    {
        ArgumentNullException.ThrowIfNull(reviewAuthorizationUri);
        CancellationToken epoch = internet.SwitchOffToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller, epoch, owner.RoleEpoch);
        lifetime.CancelAfter(TimeSpan.FromMinutes(5));
        CancellationToken ct = lifetime.Token;
        if (ct.IsCancellationRequested)
            return new(GoogleDriveDesktopCallbackStatus.Cancelled);
        if (!reviewed || owner.ProfileId != profileId || !owner.IsCurrent || !internet.GetEnabled()
            || !GoogleDriveDesktopConsent.ValidClient(clientId))
            return new(GoogleDriveDesktopCallbackStatus.Rejected);

        await using WebApplication app = DesktopOAuthLoopbackHost.Create(port: 0);
        var completion = new TaskCompletionSource<GoogleDriveDesktopLoopbackResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        GoogleDriveDesktopConsent? activeConsent = null;
        int localPort = 0;
        app.Run(HandleAsync);
        bool started = false;
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
            started = true;
            if (DesktopOAuthLoopbackHost.ObservedPort(app) is not int observed)
                return new(GoogleDriveDesktopCallbackStatus.Rejected);

            using GoogleDriveDesktopConsent? consent = GoogleDriveDesktopConsent.Begin(owner, profileId, clientId,
                new IPEndPoint(IPAddress.Loopback, observed), reviewed, internet);
            if (ct.IsCancellationRequested)
                return new(GoogleDriveDesktopCallbackStatus.Cancelled);
            if (consent?.ReviewAuthorizationUri(owner) is not { } authorization)
                return new(GoogleDriveDesktopCallbackStatus.Rejected);

            localPort = observed;
            Volatile.Write(ref activeConsent, consent);
            ct.ThrowIfCancellationRequested();
            reviewAuthorizationUri(authorization);
            GoogleDriveDesktopLoopbackResult result = await completion.Task.WaitAsync(ct).ConfigureAwait(false);
            return ct.IsCancellationRequested || !owner.IsCurrent ? new(GoogleDriveDesktopCallbackStatus.Cancelled) : result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(GoogleDriveDesktopCallbackStatus.Cancelled);
        }
        finally
        {
            Volatile.Write(ref activeConsent, null);
            if (started) await DesktopOAuthLoopbackHost.StopAsync(app).ConfigureAwait(false);
        }

        async Task HandleAsync(HttpContext context)
        {
            GoogleDriveDesktopConsent? current = Volatile.Read(ref activeConsent);
            if (current is null || ct.IsCancellationRequested ||
                DesktopOAuthLoopbackHost.GetEndpoint(context, "/", localPort) is not { } endpoint)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
            GoogleDriveDesktopCallbackStatus status = GoogleDriveDesktopCallback.Handle(current, owner,
                endpoint.Local, endpoint.Remote, context.Request.Method, "/",
                endpoint.RawQuery, out var code, request.Token);
            if (status is not (GoogleDriveDesktopCallbackStatus.CodeAccepted or GoogleDriveDesktopCallbackStatus.ProviderDenied))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            try
            {
                await DesktopOAuthLoopbackHost.FinishBrowserReplyAsync(context, request.Token).ConfigureAwait(false);
                completion.TrySetResult(request.IsCancellationRequested
                    ? new(GoogleDriveDesktopCallbackStatus.Cancelled) : new(status, code));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                completion.TrySetResult(new(GoogleDriveDesktopCallbackStatus.Cancelled));
            }
        }
    }

}
