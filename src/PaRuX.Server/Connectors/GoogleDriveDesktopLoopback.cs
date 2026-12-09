using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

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

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            EnvironmentName = Environments.Production
        });
        // Do not inherit URL bindings, developer middleware, host lifetime or
        // access logging for a listener whose request target contains secrets.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.Services.Replace(ServiceDescriptor.Singleton<IHostLifetime, AttemptHostLifetime>());
        builder.WebHost.UseSetting(WebHostDefaults.PreferHostingUrlsKey, "false");
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            server.Limits.MaxConcurrentConnections = 8;
            server.Limits.MaxRequestLineSize = 16 * 1024;
            server.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
            server.Limits.MaxRequestHeaderCount = 32;
            server.Limits.MaxRequestBodySize = 0;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(5);
        });

        await using WebApplication app = builder.Build();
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
            IServerAddressesFeature? bindings =
                app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            if (bindings?.Addresses is not { Count: 1 } addresses
                || !Uri.TryCreate(addresses.Single(), UriKind.Absolute, out Uri? address)
                || address.Scheme != "http" || address.Host != "127.0.0.1" || address.Port is < 1024 or > 65535
                || address.AbsolutePath != "/" || !string.IsNullOrEmpty(address.UserInfo)
                || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
                return new(GoogleDriveDesktopCallbackStatus.Rejected);

            using GoogleDriveDesktopConsent? consent = GoogleDriveDesktopConsent.Begin(owner, profileId, clientId,
                new IPEndPoint(IPAddress.Loopback, address.Port), reviewed, internet);
            if (ct.IsCancellationRequested)
                return new(GoogleDriveDesktopCallbackStatus.Cancelled);
            if (consent?.ReviewAuthorizationUri(owner) is not { } authorization)
                return new(GoogleDriveDesktopCallbackStatus.Rejected);

            localPort = address.Port;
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
            if (started)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await app.StopAsync(stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }

        async Task HandleAsync(HttpContext context)
        {
            GoogleDriveDesktopConsent? current = Volatile.Read(ref activeConsent);
            string? target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (current is null || ct.IsCancellationRequested || target is null
                || !target.StartsWith("/?", StringComparison.Ordinal)
                || !context.Request.Host.Value.Equals(FormattableString.Invariant($"127.0.0.1:{localPort}"),
                    StringComparison.Ordinal)
                || context.Request.ContentLength is > 0
                || context.Request.Headers.ContainsKey("Transfer-Encoding")
                || context.Connection.LocalIpAddress is not { } localIp
                || context.Connection.RemoteIpAddress is not { } remoteIp
                || context.Connection.LocalPort != localPort)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, context.RequestAborted);
            GoogleDriveDesktopCallbackStatus status = GoogleDriveDesktopCallback.Handle(current, owner,
                new IPEndPoint(localIp, context.Connection.LocalPort), remoteIp, context.Request.Method,
                "/", target[1..], out var code, request.Token);
            if (status is not (GoogleDriveDesktopCallbackStatus.CodeAccepted or GoogleDriveDesktopCallbackStatus.ProviderDenied))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.ContentType = "text/plain; charset=utf-8";
            try
            {
                await context.Response.WriteAsync("Response received. Return to PaRuX.", request.Token).ConfigureAwait(false);
                await context.Response.CompleteAsync().ConfigureAwait(false);
                completion.TrySetResult(request.IsCancellationRequested
                    ? new(GoogleDriveDesktopCallbackStatus.Cancelled) : new(status, code));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                completion.TrySetResult(new(GoogleDriveDesktopCallbackStatus.Cancelled));
            }
        }
    }

    private sealed class AttemptHostLifetime : IHostLifetime
    {
        public AttemptHostLifetime() { }

        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
