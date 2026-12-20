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
        Assert.Contains("HttpMethod.Post, CorporateNamedAccountSetup.Route", reader);
        Assert.Contains("CorporateNamedAccountSetup.MaximumBytes,", reader);
        Assert.DoesNotContain("allowExplicitRetry: true", reader);
        Assert.Contains("await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()", named);
        Assert.Contains("peer, step, nonce, visit.Token", named);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", named);

    }

    [Theory]
    [InlineData("browser", "127.0.0.1", true)]
    [InlineData("paired", "127.0.0.1", true)]
    [InlineData("api-key", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Setup_never_consults_the_installation_for_a_denied_principal(string? principal, string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => throw new InvalidOperationException());
        var context = Principal(principal, remote);
        Assert.Equal(403, (await Setup(app, Command("installation", null), context)).Status);
        Assert.Equal(403, (await Setup(app, Command("installation", new string('A', 32)), context)).Status);
    }

    [Theory]
    [InlineData("""{"step":"installation"}""")]
    [InlineData("""{"step":"installation","review":null,"review":null}""")]
    [InlineData("""{"step":"installation","step":"installation","review":null}""")]
    [InlineData("""{"step":"installation","review":null,"path":"fixture"}""")]
    [InlineData("""{"step":"installation","review":""}""")]
    [InlineData("""{"step":"installation","review":42}""")]
    [InlineData("""{"step":"enroll","review":null}""")]
    [InlineData("""{"Step":"installation","review":null}""")]
    public async Task Setup_requires_an_exact_shape_before_storage_access(string command)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException());
        Assert.Equal(400, (await Setup(app, command)).Status);
        Assert.Equal(400, (await Setup(app, command.PadRight(257))).Status);
    }

    [Fact]
    public async Task Separately_reviewed_actions_create_only_anchor_then_empty_reopened_vault()
    {
        using var sandbox = new Sandbox();
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        var owner = Principal("desktop");
        Assert.Equal("unavailable", Parse(await Setup(app, Command("empty-vault", null))).State);
        var installation = Parse(await Setup(app, Command("installation", null)));
        Assert.True(CorporateNamedAccountSetup.IsReview(installation.Review));
        Assert.False(Directory.Exists(sandbox.Root));
        Assert.Equal("review-changed", Parse(await Setup(app, Command("empty-vault", installation.Review))).State);
        Assert.Equal("published", Parse(await Setup(app, Command("installation", installation.Review))).State);
        Assert.Equal("review-changed", Parse(await Setup(app, Command("installation", installation.Review))).State);
        AssertReview((await Read(app, owner)).Body, CorporateNamedAccountReview.BootstrapReady);
        Assert.False(File.Exists(sandbox.Database));

        var vault = Parse(await Setup(app, Command("empty-vault", null)));
        Assert.True(CorporateNamedAccountSetup.IsReview(vault.Review));
        Assert.False(File.Exists(sandbox.Database));
        Assert.Equal("published", Parse(await Setup(app, Command("empty-vault", vault.Review))).State);
        Assert.Equal("review-changed", Parse(await Setup(app, Command("empty-vault", vault.Review))).State);
        Assert.Equal("unavailable", Parse(await Setup(app, Command("empty-vault", null))).State);
        var reopened = sandbox.Open().ReviewAccounts(owner);
        Assert.Equal(CorporateHumanInstallationState.ReviewedAccounts, reopened.State);
        Assert.Empty(reopened.Accounts!.Accounts);
        var audit = new CorporateHumanAccountVault(sandbox.Vault, sandbox.InstallationId(), sandbox.Protector, () => true)
            .ReadOwnerAudit(owner, 10)!;
        Assert.Equal(0, audit.ThroughRevision);
        Assert.Empty(audit.Entries);
        Assert.Equal(0, audit.EarlierEventsNotRetained);
        var reply = await Read(app, owner);
        AssertReview(reply.Body, CorporateNamedAccountReview.Reviewed);
        Assert.DoesNotContain(sandbox.InstallationId(), reply.Body);
        Assert.DoesNotContain(sandbox.Server, reply.Body);
    }

    [Fact]
    public async Task Monotonic_expiry_supersession_changed_owner_and_retired_requests_do_not_publish()
    {
        using var sandbox = new Sandbox();
        var clock = new SetupClock();
        string ownerId = "fixture-owner";
        bool corporate = true;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => new(sandbox.Package, sandbox.Server,
            sandbox.Protector, () => corporate, () => ownerId), clock);
        async Task<string?> Review() => Parse(await Setup(app, Command("installation", null))).Review;
        async Task<string> Confirm(string? nonce) => Parse(await Setup(app, Command("installation", nonce))).State;
        string? expired = await Review();
        clock.Advance();
        Assert.Equal("review-changed", await Confirm(expired));
        string? old = await Review();
        string? current = await Review();
        Assert.NotEqual(old, current);
        Assert.Equal("review-changed", await Confirm(old));
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        var retired = Principal("desktop");
        retired.RequestAborted = aborted.Token;
        Assert.Equal(403, (await Setup(app, Command("installation", current), retired)).Status);
        corporate = false;
        Assert.Equal(403, (await Setup(app, Command("installation", current))).Status);
        corporate = true;
        Assert.Equal("review-changed", await Confirm(current));
        string? wrongOwner = await Review();
        ownerId = "second-fixture-owner";
        Assert.Equal("review-changed", await Confirm(wrongOwner));
        Assert.False(Directory.Exists(sandbox.Root));
        Assert.Equal("published", await Confirm(await Review()));
    }

    [Fact]
    public async Task Changed_local_configuration_or_conflicting_sidecar_never_creates_a_vault()
    {
        using var first = new Sandbox();
        using var second = new Sandbox();
        Sandbox selected = first;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => selected.Open());
        var reviewed = Parse(await Setup(app, Command("installation", null)));
        selected = second;
        Assert.Equal("review-changed", Parse(await Setup(app, Command("installation", reviewed.Review))).State);
        Assert.False(Directory.Exists(first.Root));
        Assert.False(Directory.Exists(second.Root));
        selected = first;
        reviewed = Parse(await Setup(app, Command("installation", null)));
        Assert.Equal("published", Parse(await Setup(app, Command("installation", reviewed.Review))).State);
        var vault = Parse(await Setup(app, Command("empty-vault", null)));
        string conflict = first.Database + "-journal";
        File.WriteAllText(conflict, "fixture");
        Assert.True(LocalFileProtection.RestrictToCurrentUser(conflict));
        Assert.Equal("review-changed", Parse(await Setup(app, Command("empty-vault", vault.Review))).State);
        Assert.False(File.Exists(first.Database));
        Assert.Equal("fixture", File.ReadAllText(conflict));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task One_confirmation_can_stage_storage_and_a_retired_publication_cannot_move_it_live(
        bool retire, bool emptyVault)
    {
        using var sandbox = new Sandbox();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var abort = new CancellationTokenSource();
        bool arm = !emptyVault;
        var protection = new PausedProtection(sandbox.Protector, () =>
        {
            if (!arm) return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, protection, () => true, () => "fixture-owner"));
        if (emptyVault)
        {
            var installation = Parse(await Setup(app, Command("installation", null)));
            Assert.Equal("published", Parse(await Setup(app, Command("installation", installation.Review))).State);
            arm = true;
        }
        string step = emptyVault ? "empty-vault" : "installation";
        var firstReview = Parse(await Setup(app, Command(step, null)));
        var context = Principal("desktop");
        context.RequestAborted = abort.Token;
        var inFlight = Task.Run(() => Setup(app, Command(step, firstReview.Review), context));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal("review-changed", Parse(await Setup(app, Command(step, firstReview.Review))).State);
            Assert.Equal("review-changed", Parse(await Setup(app, Command(step, null))).State);
            Assert.False(emptyVault ? File.Exists(sandbox.Database) : Directory.Exists(sandbox.Root));
            if (retire) abort.Cancel();
        }
        finally { release.Set(); }
        var result = await inFlight;
        Assert.Equal(!retire, emptyVault ? File.Exists(sandbox.Database) : Directory.Exists(sandbox.Root));
        if (retire)
        {
            Assert.Equal(403, result.Status);
            arm = false;
            var newReview = Parse(await Setup(app, Command(step, null)));
            Assert.Equal("published", Parse(await Setup(app, Command(step, newReview.Review))).State);
        }
        else Assert.Equal("published", Parse(result).State);
        Assert.Empty(Directory.GetFileSystemEntries(sandbox.Server, "*.init-*"));
        Assert.Empty(Directory.GetFileSystemEntries(sandbox.Vault, "*.init"));
    }

    private sealed class PausedProtection(ISecretProtector inner, Action pause) : ISecretProtector
    {
        public string Description => inner.Description;
        public string Protect(string purpose, string plaintext)
        {
            pause();
            return inner.Protect(purpose, plaintext);
        }
        public string? Unprotect(string purpose, string blob) => inner.Unprotect(purpose, blob);
    }

    private sealed class SetupClock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _time;
        internal void Advance() => _time += TimeSpan.FromMinutes(3).Ticks;
    }

    private static string Command(string step, string? review) => JsonSerializer.Serialize(new { step, review });

    private static CorporateNamedAccountSetup Parse((int Status, string Body) reply)
    {
        Assert.Equal(200, reply.Status);
        using var json = JsonDocument.Parse(reply.Body);
        Assert.Equal(new[] { "state", "review" }, json.RootElement.EnumerateObject().Select(field => field.Name));
        return JsonSerializer.Deserialize<CorporateNamedAccountSetup>(reply.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static RouteEndpoint Route(WebApplication app, string path) =>
        Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(),
            endpoint => endpoint.RoutePattern.RawText == path);

    private static async Task<(int Status, string Body)> Setup(WebApplication app, string payload, HttpContext? context = null)
    {
        context ??= Principal("desktop");
        var route = Route(app, CorporateNamedAccountSetup.Route);
        Assert.Equal(new[] { "POST" }, route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
        Assert.NotNull(route.Metadata.GetMetadata<PaRuX.Server.Gateway.DesktopOwnerOnlyMarker>());
        await using var body = new MemoryStream();
        await using var request = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(payload));
        context.Request.Path = CorporateNamedAccountSetup.Route;
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = request; // Also tests bounds without a Content-Length header.
        context.SetEndpoint(route);
        context.RequestServices = app.Services;
        context.Response.Body = body;
        await route.RequestDelegate!(context);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private static void AssertReview(string body, string expectedState)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Equal(new[] { "state", "accounts" }, json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(expectedState, json.RootElement.GetProperty("state").GetString());
    }

    private static async Task<(int Status, string Body, string Cache)> Read(WebApplication app, HttpContext context)
    {
        var route = Route(app, CorporateNamedAccountReview.Route);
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
