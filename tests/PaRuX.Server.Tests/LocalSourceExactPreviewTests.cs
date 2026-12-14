using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalSourceExactPreviewTests
{
    private const string Id = "notes-folder";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("exact", 200)]
    [InlineData("legacy", 200)]
    [InlineData("different-path", 409)]
    [InlineData("same-path", 409)]
    [InlineData("paused", 409)]
    [InlineData("restart", 409)]
    [InlineData("missing", 400)]
    [InlineData("browser", 403)]
    [InlineData("paired", 403)]
    [InlineData("owner-not-loopback", 403)]
    public async Task Preview_reads_only_the_exact_reviewed_markdown_selection(string scenario, int status)
    {
        var root = Directory.CreateTempSubdirectory("parux-local-preview-");
        try
        {
            string state = root.CreateSubdirectory("state").FullName;
            string first = root.CreateSubdirectory("first").FullName;
            string second = root.CreateSubdirectory("second").FullName;
            File.WriteAllText(Path.Combine(first, "one.md"), "# First\nsynthetic original note");
            File.WriteAllText(Path.Combine(second, "two.md"), "# Second\nsynthetic replacement note");
            var service = new DesktopIntegrationService(state);
            Guid reviewed = service.Connect(Id, first).SelectionRevision!.Value;
            if (scenario == "legacy")
            {
                // The established consumer still reads its current authorized source.
                Assert.Contains("synthetic original note", Assert.Single(service.Read(Id)).Body);
                return;
            }
            if (scenario == "different-path") service.Connect(Id, second);
            if (scenario == "same-path") service.Connect(Id, first);
            if (scenario == "paused") service.SetReadsPaused(Id, reviewed, true);
            if (scenario == "restart") service = new DesktopIntegrationService(state);
            string store = Path.Combine(state, "desktop-integrations.json");
            byte[] before = File.ReadAllBytes(store);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(service);
            await using var app = builder.Build();
            AppConnectorDiscoveryEndpoints.MapAppConnectorDiscovery(app);
            RouteEndpoint route = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
                .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == LocalSourcePreviewReceipt.Route);

            var ctx = new DefaultHttpContext { RequestServices = app.Services };
            using var response = new MemoryStream();
            ctx.Response.Body = response;
            ctx.Items["PaRuXOwner"] = scenario switch { "browser" => "web-ui:fixture", "paired" => "paired:fixture", _ => "desktop" };
            ctx.Connection.RemoteIpAddress = scenario == "owner-not-loopback" ? IPAddress.Parse("192.0.2.2") : IPAddress.Loopback;
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Path = LocalSourcePreviewReceipt.Route.Replace("{id}", Id, StringComparison.Ordinal);
            ctx.Request.RouteValues["id"] = Id;
            ctx.Request.QueryString = new QueryString(scenario == "missing" ? "?limit=1" : $"?revision={reviewed:D}&limit=1");
            await route.RequestDelegate!(ctx);
            Assert.Equal(status, ctx.Response.StatusCode);
            response.Position = 0;
            string json = await new StreamReader(response).ReadToEndAsync();
            if (status == 200)
            {
                var receipt = JsonSerializer.Deserialize<LocalSourcePreviewReceipt>(json, Wire);
                Assert.True(receipt!.Matches(Id, reviewed));
                Assert.False(receipt.Matches(Id, Guid.NewGuid()));
                Assert.Contains("synthetic original note", Assert.Single(receipt.Items).Excerpt);
            }
            else
            {
                Assert.Equal(before, File.ReadAllBytes(store));
                Assert.DoesNotContain("synthetic original note", json);
            }
            Assert.DoesNotContain("synthetic replacement note", json);
            if (status != 403) Assert.Equal("no-store", ctx.Response.Headers.CacheControl);
        }
        finally { root.Delete(recursive: true); }
    }
}
