using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PaRuX.Server.Connectors;

/// <summary>Private single-attempt callback transport, never production app routes or access logging.</summary>
internal static class DesktopOAuthLoopbackHost
{
    internal static WebApplication Create(int port)
    {
        if (port != 0 && (port < 1024 || port > 65535)) throw new ArgumentOutOfRangeException(nameof(port));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.Services.Replace(ServiceDescriptor.Singleton<IHostLifetime, AttemptHostLifetime>());
        builder.WebHost.UseSetting(WebHostDefaults.PreferHostingUrlsKey, "false");
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
            server.Limits.MaxConcurrentConnections = 8;
            server.Limits.MaxRequestLineSize = 16 * 1024;
            server.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
            server.Limits.MaxRequestHeaderCount = 32;
            server.Limits.MaxRequestBodySize = 0;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(5);
        });
        return builder.Build();
    }

    internal static int? ObservedPort(WebApplication app)
    {
        IServerAddressesFeature? bindings =
            app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        return bindings?.Addresses is { Count: 1 } addresses
            && Uri.TryCreate(addresses.Single(), UriKind.Absolute, out Uri? address)
            && address.Scheme == "http" && address.Host == "127.0.0.1" && address.Port is >= 1024 and <= 65535
            && address.AbsolutePath == "/" && string.IsNullOrEmpty(address.UserInfo)
            && string.IsNullOrEmpty(address.Query) && string.IsNullOrEmpty(address.Fragment)
            ? address.Port : null;
    }

    internal sealed record CallbackEndpoint(IPEndPoint Local, IPAddress Remote, string RawQuery);

    internal static CallbackEndpoint? GetEndpoint(HttpContext context, string path, int expectedPort)
    {
        string? target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (target is null || target.Length <= path.Length
            || !target.AsSpan(0, path.Length).SequenceEqual(path) || target[path.Length] != '?'
            || !string.Equals(context.Request.Host.Value, FormattableString.Invariant($"127.0.0.1:{expectedPort}"),
                StringComparison.Ordinal)
            || context.Request.ContentLength is > 0
            || context.Request.Headers.ContainsKey("Transfer-Encoding")
            || context.Connection.LocalIpAddress is not { } localIp || !IPAddress.Loopback.Equals(localIp)
            || context.Connection.RemoteIpAddress is not { } remoteIp || !IPAddress.Loopback.Equals(remoteIp)
            || context.Connection.LocalPort != expectedPort)
            return null;
        return new(new IPEndPoint(localIp, expectedPort), remoteIp, target[path.Length..]);
    }

    internal static async Task FinishBrowserReplyAsync(HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("Response received. Return to PaRuX.", ct).ConfigureAwait(false);
        await context.Response.CompleteAsync().ConfigureAwait(false);
    }

    internal static async Task StopAsync(WebApplication app)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await app.StopAsync(stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private sealed class AttemptHostLifetime : IHostLifetime
    {
        public AttemptHostLifetime() { }
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
