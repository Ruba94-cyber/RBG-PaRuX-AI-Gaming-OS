using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateViewerRuntimeStatusTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-viewer-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Viewer_response_serializes_only_fixed_labels_and_the_basic_backend_flags()
    {
        var status = new RuntimeManagerStatus
        {
            Backends =
            [
                new() { Backend = "text-cpu", Installed = true, Running = true, Healthy = true, ProcessId = 42, Version = "fixture-version" },
                new() { Backend = "text-vulkan", Installed = true, Running = false, Healthy = false },
                new() { Backend = "fixture-unapproved-label", Installed = true, Running = true },
            ],
            ActiveModelPath = "fixture-model-path",
            ActiveVisionProjectorPath = "fixture-projector-path",
            TextReloadOnDemandModelPath = "fixture-reload-path",
            CurrentManagedProviderEndpoint = "fixture-listener",
            LaunchPlanExplanation = "fixture-diagnostic",
            TextLaunchTrace = ["fixture-log"],
            RamTotalBytes = 1234,
        };
        var result = Assert.IsAssignableFrom<IValueHttpResult>(CorporateViewerRuntimeStatus.CreateResult(status));
        var dto = Assert.IsType<CorporateViewerRuntimeStatus>(result.Value);
        string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(new[] { "backends", "basicStatusOnly" },
            parsed.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.True(parsed.RootElement.GetProperty("basicStatusOnly").GetBoolean());
        var backends = parsed.RootElement.GetProperty("backends");
        Assert.Equal(2, backends.GetArrayLength());
        Assert.Equal(new[] { "backend", "healthy", "installed", "running" },
            backends[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("text-cpu", backends[0].GetProperty("backend").GetString());
        Assert.True(backends[0].GetProperty("installed").GetBoolean());
        Assert.True(backends[0].GetProperty("running").GetBoolean());
        Assert.True(backends[0].GetProperty("healthy").GetBoolean());
        Assert.Equal("text-vulkan", backends[1].GetProperty("backend").GetString());
        Assert.False(backends[1].GetProperty("running").GetBoolean());
        Assert.False(backends[1].GetProperty("healthy").GetBoolean());
        Assert.DoesNotContain("fixture-", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "web:fixture", PrincipalRoles.Viewer, true)]
    [InlineData(true, "web:fixture", PrincipalRoles.Operator, false)]
    [InlineData(false, "web:fixture", PrincipalRoles.Viewer, false)]
    [InlineData(true, "desktop", null, false)]
    public async Task Marker_comes_only_from_an_admitted_corporate_viewer(
        bool corporate, string owner, string? role, bool expected)
    {
        var store = new PrincipalRoleStore(Path.Combine(_directory, "roles.json"), corporate);
        if (role is not null)
            Assert.Null(store.SetAsDesktopOwner(owner, role));
        var context = RuntimeRequest(owner);
        // Ordinary request data cannot synthesize an admission witness.
        context.Items["CorporateViewerAdmission"] = true;
        Assert.False(PrincipalRoleStore.IsAdmittedCorporateViewer(context));
        bool reached = false;
        await PrincipalRoleStore.EnforceAsync(context, store, ctx =>
        {
            reached = true;
            Assert.Equal(expected, PrincipalRoleStore.IsAdmittedCorporateViewer(ctx));
            return Task.CompletedTask;
        });

        Assert.True(reached);
        Assert.False(PrincipalRoleStore.IsAdmittedCorporateViewer(context));
    }

    [Fact]
    public async Task Upgrade_does_not_change_an_already_admitted_viewer_response()
    {
        var store = new PrincipalRoleStore(Path.Combine(_directory, "roles.json"), corporate: true);
        const string owner = "web:fixture";
        Assert.Null(store.SetAsDesktopOwner(owner, PrincipalRoles.Viewer));
        var context = RuntimeRequest(owner);
        await PrincipalRoleStore.EnforceAsync(context, store, async first =>
        {
            Assert.Null(store.SetAsDesktopOwner(owner, PrincipalRoles.Operator, PrincipalRoles.Viewer));
            await PrincipalRoleStore.EnforceAsync(RuntimeRequest(owner), store, newer =>
            {
                Assert.False(PrincipalRoleStore.IsAdmittedCorporateViewer(newer));
                return Task.CompletedTask;
            });
            Assert.True(PrincipalRoleStore.IsAdmittedCorporateViewer(first));
        });
        Assert.False(PrincipalRoleStore.IsAdmittedCorporateViewer(context));
    }

    [Fact]
    public async Task Viewer_marker_is_removed_when_response_production_fails()
    {
        var store = new PrincipalRoleStore(Path.Combine(_directory, "roles.json"), corporate: true);
        const string owner = "web:fixture";
        Assert.Null(store.SetAsDesktopOwner(owner, PrincipalRoles.Viewer));
        var context = RuntimeRequest(owner);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PrincipalRoleStore.EnforceAsync(context, store, admitted =>
            {
                Assert.True(PrincipalRoleStore.IsAdmittedCorporateViewer(admitted));
                throw new InvalidOperationException("Fixture downstream failure.");
            }));
        Assert.False(PrincipalRoleStore.IsAdmittedCorporateViewer(context));
    }

    private static HttpContext RuntimeRequest(string owner)
    {
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = owner;
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/v1/runtime/status";
        return context;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
