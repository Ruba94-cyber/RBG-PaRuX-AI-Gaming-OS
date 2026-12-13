using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalSourceExactRemovalTests
{
    private const string Id = "notes-folder";
    private const string Other = "onedrive-documents";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("exact", 200)]
    [InlineData("paused", 200)]
    [InlineData("stale-reselection", 409)]
    [InlineData("same-path-reselection", 409)]
    [InlineData("paused-after-review", 409)]
    [InlineData("core-restarted", 409)]
    [InlineData("wrong-source", 409)]
    [InlineData("missing-row", 409)]
    [InlineData("replayed", 409)]
    [InlineData("missing-revision", 400)]
    [InlineData("browser", 403)]
    [InlineData("paired", 403)]
    [InlineData("owner-not-loopback", 403)]
    public async Task Owner_only_route_removes_only_the_current_reviewed_local_selection(string scenario, int status)
    {
        var root = Directory.CreateTempSubdirectory("parux-local-connector-removal-");
        try
        {
            var service = new DesktopIntegrationService(root.CreateSubdirectory("state").FullName);
            string first = root.CreateSubdirectory("private-synthetic-source").FullName;
            string unaffected = root.CreateSubdirectory("unrelated-synthetic-source").FullName;
            string sourceFile = Path.Combine(first, "synthetic.txt");
            await File.WriteAllTextAsync(sourceFile, "synthetic local document");
            service.Connect(Other, unaffected);
            Guid reviewed = service.Connect(Id, first).SelectionRevision!.Value;
            if (scenario == "paused") reviewed = service.SetReadsPaused(Id, reviewed, true)!.SelectionRevision;
            if (scenario == "paused-after-review") service.SetReadsPaused(Id, reviewed, true);
            if (scenario == "stale-reselection") service.Connect(Id, unaffected);
            if (scenario == "same-path-reselection") service.Connect(Id, first);
            if (scenario == "missing-row") service.Disconnect(Id);
            string stateFile = Path.Combine(root.FullName, "state", "desktop-integrations.json");
            if (scenario == "core-restarted")
                service = new DesktopIntegrationService(Path.GetDirectoryName(stateFile)!);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(service);
            await using var app = builder.Build();
            AppConnectorDiscoveryEndpoints.MapAppConnectorDiscovery(app);
            RouteEndpoint route = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
                .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == LocalSourceRemovalRequest.Route);

            async Task<(int Code, string Body, string Cache)> Invoke()
            {
                var ctx = new DefaultHttpContext { RequestServices = app.Services };
                using var response = new MemoryStream();
                ctx.Response.Body = response;
                ctx.Connection.RemoteIpAddress = scenario == "owner-not-loopback" ? IPAddress.Parse("192.0.2.2") : IPAddress.Loopback;
                ctx.Items["PaRuXOwner"] = scenario switch { "browser" => "web-ui:fixture", "paired" => "paired:fixture", _ => "desktop" };
                ctx.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
                ctx.Request.Method = HttpMethods.Post;
                ctx.Request.ContentType = "application/json";
                string id = scenario == "wrong-source" ? Other : Id;
                ctx.Request.Path = LocalSourceRemovalRequest.Route.Replace("{id}", id, StringComparison.Ordinal);
                ctx.Request.RouteValues["id"] = id;
                using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
                    new LocalSourceRemovalRequest(scenario == "missing-revision" ? Guid.Empty : reviewed), Wire));
                ctx.Request.ContentLength = body.Length;
                ctx.Request.Body = body;
                await route.RequestDelegate!(ctx);
                return (ctx.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()), ctx.Response.Headers.CacheControl.ToString());
            }

            if (scenario == "replayed") Assert.Equal(200, (await Invoke()).Code);
            byte[] baseline = await File.ReadAllBytesAsync(stateFile);
            var outcome = await Invoke();
            Assert.Equal(status, outcome.Code);
            if (outcome.Code != 403) Assert.Equal("no-store", outcome.Cache);
            if (status == 200)
            {
                var receipt = JsonSerializer.Deserialize<LocalSourceRemovalReceipt>(outcome.Body, Wire);
                Assert.True(receipt!.Matches(Id, reviewed));
                var reopened = new DesktopIntegrationService(Path.GetDirectoryName(stateFile)!);
                Assert.True(receipt.ConfirmsCurrentAbsence(reopened.GetStatuses()));
                Assert.DoesNotContain(Id, reopened.ConfiguredSourceIds());
            }
            else
            {
                Assert.Equal(baseline, await File.ReadAllBytesAsync(stateFile));
            }
            Assert.Contains(Other, service.ConfiguredSourceIds());
            Assert.Equal("synthetic local document", await File.ReadAllTextAsync(sourceFile));
            Assert.DoesNotContain(first, outcome.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic local document", outcome.Body, StringComparison.Ordinal);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Paused_selection_removal_does_not_reactivate_a_legacy_active_shadow_or_mutate_on_failed_save()
    {
        var active = new DesktopIntegrationService.ConnectedSource { Path = "inert-active" };
        var paused = new DesktopIntegrationService.ConnectedSource { Path = "inert-paused" };
        var unrelated = new DesktopIntegrationService.ConnectedSource { Path = "inert-other" };
        var retained = new Dictionary<string, DesktopIntegrationService.ConnectedSource>(StringComparer.Ordinal)
        {
            [Id] = active, [DesktopIntegrationService.PausedKey(Id)] = paused, [Other] = unrelated
        };
        Assert.Null(DesktopIntegrationService.RemoveCurrentSelection(retained, Id, active.Revision,
            _ => throw new InvalidOperationException("The legacy shadow is not the selected row.")));
        Assert.Throws<IOException>(() => DesktopIntegrationService.RemoveCurrentSelection(retained, Id, paused.Revision,
            _ => throw new IOException("Synthetic disk failure")));
        Assert.Equal(3, retained.Count);
        Assert.Same(paused, DesktopIntegrationService.GetSelection(retained, Id, out bool wasPaused));
        Assert.True(wasPaused);
        var receipt = DesktopIntegrationService.RemoveCurrentSelection(retained, Id, paused.Revision, saved =>
        {
            Assert.Same(unrelated, Assert.Single(saved).Value);
            Assert.False(DesktopIntegrationService.TryRecordCurrentSelection(saved, Id, active, 1, null, DateTime.UtcNow));
            Assert.False(DesktopIntegrationService.TryRecordCurrentSelection(saved, Id, paused, 1, null, DateTime.UtcNow));
        });
        Assert.True(receipt!.Matches(Id, paused.Revision));
    }

    [Theory]
    [InlineData("absent", true)]
    [InlineData("missing", false)]
    [InlineData("duplicate", false)]
    [InlineData("aliased-id", false)]
    [InlineData("reselected", false)]
    [InlineData("paused", false)]
    [InlineData("residual-path", false)]
    [InlineData("residual-revision", false)]
    [InlineData("null-row", false)]
    public void Explicit_absence_readback_is_required_before_claiming_removal(string scenario, bool confirmed)
    {
        Guid revision = Guid.NewGuid();
        var receipt = new LocalSourceRemovalReceipt(Id, revision);
        DesktopIntegrationStatus row = new() { Id = Id, Detected = true };
        var rows = new List<DesktopIntegrationStatus> { row };
        switch (scenario)
        {
            case "missing": rows.Clear(); break;
            case "duplicate": rows.Add(new() { Id = Id }); break;
            case "aliased-id": row.Id = "NOTES-FOLDER"; break;
            case "reselected": row.Connected = true; break;
            case "paused": row.ReadsPaused = true; break;
            case "residual-path": row.ConnectedPath = "inert"; break;
            case "residual-revision": row.SelectionRevision = Guid.NewGuid(); break;
            case "null-row": rows.Add(null!); break;
        }
        Assert.Equal(confirmed, receipt.ConfirmsCurrentAbsence(rows));
        Assert.False(receipt.Matches(Other, revision));
        Assert.False(receipt.Matches(Id, Guid.NewGuid()));
        Assert.False(new LocalSourceRemovalReceipt(Id, Guid.Empty).Matches(Id, Guid.Empty));
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }
}
