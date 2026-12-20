using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateNamedAccountReviewTests
{
    [Theory]
    [InlineData("browser", "127.0.0.1", true)]
    [InlineData("paired", "127.0.0.1", true)]
    [InlineData("api-key", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Real_endpoint_denial_does_not_read_the_bootstrap(string? principal, string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate,
            () => throw new InvalidOperationException("The view was consulted without owner authority."));
        var response = await Read(app, Principal(principal, remote));
        Assert.Equal(403, response.Status);
        Assert.Empty(response.Body);
    }

    [Fact]
    public async Task Corporate_retirement_during_bootstrap_lookup_cannot_publish_readback()
    {
        bool corporate = true;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => { corporate = false; return null; });
        var reply = await Read(app, Principal("desktop"));
        Assert.Equal(403, reply.Status);
        Assert.Empty(reply.Body);
    }

    [Fact]
    public async Task Actual_owner_route_keeps_read_only_status_separate_from_private_installed_accounts()
    {
        using var sandbox = new Sandbox();
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        var owner = Principal("desktop");
        var absent = await Read(app, owner);
        Assert.Equal(200, absent.Status);
        Assert.Equal("no-store", absent.Cache);
        AssertReview(absent.Body, CorporateNamedAccountReview.Unconfigured);
        Assert.False(Directory.Exists(sandbox.Root));
        var setup = sandbox.Open();
        Assert.Equal(CorporateHumanSetupOutcome.Published, setup.PublishReviewedSetup(owner, setup.ReviewSetup(owner)!));
        var identified = await Read(app, Principal("desktop"));
        AssertReview(identified.Body, CorporateNamedAccountReview.BootstrapReady);
        Assert.False(File.Exists(sandbox.Database));

        // Fixture enrollment is a separate owner action; no read route can do it.
        string install = sandbox.InstallationId();
        var vault = new CorporateHumanAccountVault(sandbox.Vault, install, sandbox.Protector, () => true);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Initialize(owner));
        var accepted = vault.Enroll(owner, new(install, 0), "Élodie Fixture", CorporateHumanRole.Viewer, "synthetic initial passphrase");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, accepted.Outcome);
        var withheld = vault.Enroll(owner, new(install, 1), "private://fixture", CorporateHumanRole.Operator, "synthetic secondary passphrase");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, withheld.Outcome);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ChangeAccess(owner, new(install, 2), withheld.Account!.Id,
            1, CorporateHumanRole.Operator, true).Outcome);

        var confirmed = await Read(app, Principal("desktop"));
        Assert.Equal(200, confirmed.Status);
        Assert.Equal("no-store", confirmed.Cache);
        AssertReview(confirmed.Body, CorporateNamedAccountReview.Reviewed);
        using var json = JsonDocument.Parse(confirmed.Body);
        var rows = json.RootElement.GetProperty("accounts").EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row => Assert.Equal(new[] { "displayName", "role", "enabled" },
            row.EnumerateObject().Select(property => property.Name)));
        var visible = Assert.Single(rows, row => row.GetProperty("displayName").ValueKind == JsonValueKind.String);
        Assert.Equal("Élodie Fixture", visible.GetProperty("displayName").GetString());
        Assert.False(visible.GetProperty("enabled").GetBoolean());
        var hidden = Assert.Single(rows, row => row.GetProperty("displayName").ValueKind == JsonValueKind.Null);
        Assert.Equal("operator", hidden.GetProperty("role").GetString());
        Assert.True(hidden.GetProperty("enabled").GetBoolean());
        foreach (string privateText in new[] { install, accepted.Account!.Id, withheld.Account!.Id,
                     "private://fixture", "synthetic initial passphrase", sandbox.Server, "sessionGeneration", "verifiers" })
            Assert.DoesNotContain(privateText, confirmed.Body, StringComparison.OrdinalIgnoreCase);
        var paired = await Read(app, Principal("paired"));
        Assert.Equal(403, paired.Status);
        Assert.Empty(paired.Body);
    }

    [Theory]
    [InlineData("protected-location-required", "ProtectedLocationRequired")]
    [InlineData("identity-or-location-unconfirmed", "IdentityOrLocationUnconfirmed")]
    [InlineData("unavailable", "Unavailable")]
    public void Explicit_readback_states_never_invent_accounts(string expected, string state)
    {
        var review = CorporateNamedAccountReviewEndpoints.Project(new(Enum.Parse<CorporateHumanInstallationState>(state)));
        Assert.Equal(expected, review.State);
        Assert.True(review.IsDisplayable());
        Assert.Empty(review.Accounts);
    }

    [Fact]
    public async Task Whole_body_policy_rejects_even_extra_private_members_of_attested_shape()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"state":"reviewed","accounts":[{"displayName":"Fixture","role":"viewer","enabled":false,"id":"private"}]}
                """, System.Text.Encoding.UTF8, "application/json")
        };
        await Assert.ThrowsAsync<JsonException>(() => PaRuX.Services.ReviewedAuditHttpBody.ReadAsync<CorporateNamedAccountReview>(
            response, CorporateNamedAccountReview.MaximumResponseBytes, default));
    }

    [Theory]
    [InlineData("x/y", false)]
    [InlineData("fixture@example.invalid", false)]
    [InlineData("11111111111111111111111111111111", false)]
    [InlineData("Synthetic\u202EName", false)]
    [InlineData("O’Dell (fixture)", true)]
    [InlineData("Élodie Fixture", true)]
    [InlineData("中 文", true)]
    public void Privacy_projection_keeps_only_safe_human_labels(string name, bool admitted) =>
        Assert.Equal(admitted, CorporateNamedAccountReview.IsDisplayNameSafe(name));

    [Fact]
    public void Settings_opens_only_an_explicit_named_account_read_and_never_uses_device_roles()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string App(params string[] parts) => File.ReadAllText(Path.Combine([root.FullName, "src", "PaRuX.App", .. parts]));
        string named = App("Views", "SettingsView.CorporateNamedAccounts.cs");
        string roles = App("Views", "SettingsView.OwnerRecords.cs");
        string profiles = App("Views", "SettingsView.ProfileSections.cs");
        string client = App("Services", "OwnerRecordsClient.cs");
        Assert.Contains("if (corporate) SettingsContentPanel.Children.Add(BuildCorporateNamedAccountsSection());", roles);
        Assert.Contains("Settings_CorporateNamedAccounts_Section", profiles);
        Assert.Contains("button.Click += async (_, _) => await ReviewCorporateNamedAccountsAsync", named);
        Assert.DoesNotContain("section.Loaded +=", named);
        Assert.Contains("section.Unloaded += (_, _) => Retire();", named);
        Assert.Contains("if (section.Visibility != Visibility.Visible) Retire();", named);
        Assert.Contains("_namedAccountVisit.Retire();", named);
        Assert.Contains("ReadIfCurrentAsync(visit, VisibleRoot", named);
        int check = named.IndexOf("PaRuXServerController.TryReadReviewedCoreIdentity() != peer", StringComparison.Ordinal);
        int mutation = named.IndexOf("list.Children.Add(Line", StringComparison.Ordinal);
        Assert.True(check > 0 && mutation > check);
        Assert.DoesNotContain("ListRolesAsync", named);
        Assert.DoesNotContain("SetRole", named);
        Assert.DoesNotContain("EnsureRunning", named);
        int a = client.IndexOf("ReviewCorporateNamedAccountsAtPeerAsync(", StringComparison.Ordinal);
        string reader = client[a..client.IndexOf("private static void RequireAuditPeer", a, StringComparison.Ordinal)];
        Assert.Contains("ArgumentNullException.ThrowIfNull(peer);", reader);
        Assert.Contains("HttpMethod.Get, CorporateNamedAccountReview.Route", reader);
        Assert.Contains("MaximumResponseBytes, peer: peer", reader);
        Assert.Contains("review.IsDisplayable()", reader);
        Assert.DoesNotContain("EnsureRunning", reader);
    }

    private static void AssertReview(string body, string expectedState)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Equal(new[] { "state", "accounts" }, json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(expectedState, json.RootElement.GetProperty("state").GetString());
    }

    private static async Task<(int Status, string Body, string Cache)> Read(WebApplication app, HttpContext context)
    {
        var route = Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>());
        Assert.Equal(CorporateNamedAccountReview.Route, route.RoutePattern.RawText);
        Assert.Equal(new[] { "GET" }, route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
        Assert.NotNull(route.Metadata.GetMetadata<PaRuX.Server.Gateway.DesktopOwnerOnlyMarker>());
        await using var body = new MemoryStream();
        context.Request.Path = CorporateNamedAccountReview.Route;
        context.Request.Method = HttpMethods.Get;
        context.SetEndpoint(route);
        context.RequestServices = app.Services;
        context.Response.Body = body;
        await route.RequestDelegate!(context);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()), context.Response.Headers.CacheControl.ToString());
    }

    private static HttpContext Principal(string? principal, string remote = "127.0.0.1")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (principal is not null) context.Items["PaRuXOwner"] = principal;
        return context;
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-named-account-read-");
        public string Package => Path.Combine(_root.FullName, "package");
        public string Server => Path.Combine(Package, "state", "server");
        public string Root => Path.Combine(Server, CorporateHumanInstallationBootstrap.LocalFolder);
        public string Vault => Path.Combine(Root, CorporateHumanInstallationBootstrap.VaultFolder);
        public string Database => Path.Combine(Vault, CorporateHumanAccountVault.FileName);
        public ISecretProtector Protector => OperatingSystem.IsWindows()
            ? new DpapiSecretProtector() : new FileKeySecretProtector(Server);

        public Sandbox()
        {
            Directory.CreateDirectory(Server);
            Assert.True(LocalFileProtection.RestrictToCurrentUser(Server));
        }

        public CorporateHumanInstallationBootstrap Open() =>
            new(Package, Server, Protector, () => true, () => "fixture-owner");

        public string InstallationId()
        {
            static string Bound(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            string purpose = "parux.corporate-human-installation.v1\0fixture-owner\0" + Bound(Package) + "\0" + Bound(Server);
            return Assert.IsType<string>(Protector.Unprotect(purpose,
                File.ReadAllText(Path.Combine(Root, CorporateHumanInstallationBootstrap.AnchorFile))));
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
