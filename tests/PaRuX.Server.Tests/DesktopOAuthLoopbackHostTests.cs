using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DesktopOAuthLoopbackHostTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/callback")]
    public void Missing_authority_is_rejected_without_processing_the_callback(string path)
    {
        const int port = 32123;
        var context = new DefaultHttpContext();
        context.Features.Get<IHttpRequestFeature>()!.RawTarget = path + "?fixture=value";
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Connection.LocalPort = port;

        Assert.Null(DesktopOAuthLoopbackHost.GetEndpoint(context, path, port));

        context.Request.Host = new HostString("127.0.0.1", port);
        Assert.NotNull(DesktopOAuthLoopbackHost.GetEndpoint(context, path, port));
    }
}
