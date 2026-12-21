using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed partial class CorporateNamedAccountReviewTests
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
    public void Setup_readback_is_only_an_explicit_current_owner_read_after_unconfirmed_submission()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string App(params string[] parts) => File.ReadAllText(Path.Combine([root.FullName, "src", "PaRuX.App", .. parts]));
        string named = App("Views", "SettingsView.CorporateNamedAccounts.cs");
        int begin = named.IndexOf("async Task SetupAsync(", StringComparison.Ordinal);
        int end = named.IndexOf("if (review.State is CorporateNamedAccountReview.Unconfigured", begin, StringComparison.Ordinal);
        string setup = named[begin..end];
        int submitted = setup.IndexOf("submitted = true;", StringComparison.Ordinal);
        Assert.True(submitted > setup.IndexOf("await dialog.ShowAsync()", StringComparison.Ordinal) &&
            setup.IndexOf("peer, step, nonce, visit.Token", StringComparison.Ordinal) > submitted);
        Assert.Contains("if (submitted) OfferNamedSetupReadback(", setup);
        Assert.Contains("if (confirmed.State != CorporateNamedAccountSetup.Published)", setup);
        int readbackBegin = named.IndexOf("private void OfferNamedSetupReadback(", StringComparison.Ordinal);
        Assert.True(readbackBegin >= 0);
        string readback = named[readbackBegin..named.IndexOf("private async Task ChangeNamedAccountAccessAsync(", readbackBegin,
            StringComparison.Ordinal)];
        int click = readback.IndexOf("check.Click +=", StringComparison.Ordinal);
        int fetch = readback.IndexOf("await OwnerRecordsClient.Current.ReviewCorporateNamedAccountsAtPeerAsync(peer, visit.Token)",
            StringComparison.Ordinal);
        Assert.True(click >= 0 && fetch > click);
        Assert.Contains("if (!OwnsCheck() || !current() || !OwnsCheck()) return;", readback[fetch..]);
        Assert.Contains("owns() && list.Children.Contains(check)", readback);
        Assert.Contains("CorporateNamedAccountReview.Reviewed", readback);
        Assert.Contains("CorporateNamedAccountReview.BootstrapReady", readback);
        Assert.DoesNotContain("observed.Accounts", readback);
        Assert.DoesNotContain("ReviewOrConfirmCorporateNamedSetup", readback);
        Assert.DoesNotContain("EnsureRunning", readback);

        string client = App("Services", "OwnerRecordsClient.cs");
        int a = client.IndexOf("ReviewCorporateNamedAccountsAtPeerAsync(", StringComparison.Ordinal);
        string reader = client[a..client.IndexOf("ReviewOrConfirmCorporateNamedSetupAtPeerAsync(", a, StringComparison.Ordinal)];
        Assert.Contains("HttpMethod.Get, CorporateNamedAccountReview.Route", reader);
        Assert.Contains("peer: peer, requireNoStore: true", reader);
        Assert.DoesNotContain("HttpMethod.Post", reader);
    }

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
        Assert.Contains("RetireNamedDesktopSession(endOnPeer: true);", named);
        Assert.Contains("EndRetiredNamedDesktopSessionAsync(retired.Peer, retired.Capability)", named);
        Assert.Contains("EndRetiredNamedDesktopSessionAsync(peer, result.Capability!)", named);
        Assert.Contains("new CancellationTokenSource(TimeSpan.FromSeconds(2))", named);
        Assert.Contains("CorporateNamedHumanSignIn.End, capability, timeout.Token", named);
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
        Assert.Contains("HttpMethod.Post, CorporateNamedAccountEnrollment.Route", reader);
        Assert.Contains("CorporateNamedAccountEnrollment.MaximumResponseBytes, peer: peer", reader);
        Assert.Contains("ReviewDisabledCorporateEnrollmentAtPeerAsync", named);
        Assert.Contains("PasswordRevealMode = PasswordRevealMode.Hidden", named);
        Assert.Contains("password.Password = repeat.Password = string.Empty", named);
        Assert.DoesNotContain("Clipboard", named);
        Assert.DoesNotContain("Log.", named);

        Assert.Contains("HttpMethod.Post, CorporateNamedAccountSetup.Route", reader);
        Assert.Contains("CorporateNamedAccountSetup.MaximumBytes,", reader);
        Assert.DoesNotContain("allowExplicitRetry: true", reader);
        Assert.Contains("HttpMethod.Get, CorporateNamedAccountAccess.Route", reader);
        Assert.Contains("HttpMethod.Post, CorporateNamedAccountAccess.Route", reader);
        Assert.Contains("ReviewNamedCorporateAccessAtPeerAsync(peer, ct)", named);
        Assert.Contains("peer, null, nonce, visit.Token", named);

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
        internal void Advance() => Advance(TimeSpan.FromMinutes(3));
        internal void Advance(TimeSpan by) => _time += by.Ticks;
    }

    private static string Command(string step, string? review) => JsonSerializer.Serialize(new { step, review });

    private static CorporateNamedAccountSetup Parse((int Status, string Body) reply)
    {
        Assert.Equal(200, reply.Status);
        using var json = JsonDocument.Parse(reply.Body);
        Assert.Equal(new[] { "state", "review" }, json.RootElement.EnumerateObject().Select(field => field.Name));
        return JsonSerializer.Deserialize<CorporateNamedAccountSetup>(reply.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static RouteEndpoint Route(WebApplication app, string path, string method = "GET") =>
        Assert.Single(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(),
            endpoint => endpoint.RoutePattern.RawText == path
                && endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));

    private static Task<(int Status, string Body)> Setup(WebApplication app, string payload, HttpContext? context = null) =>
        Post(app, CorporateNamedAccountSetup.Route, payload, context);

    private static async Task<(int Status, string Body)> Post(WebApplication app, string path, string payload, HttpContext? context,
        Action<string, string, string>? audit = null, bool dropReply = false)
    {
        context ??= Principal("desktop");
        var route = Route(app, path, "POST");
        Assert.Equal(new[] { "POST" }, route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
        Assert.NotNull(route.Metadata.GetMetadata<PaRuX.Server.Gateway.DesktopOwnerOnlyMarker>());
        await using var body = dropReply ? new DroppedNamedReply() : new MemoryStream();
        await using var request = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(payload));
        context.Request.Path = path;
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = request; // Also tests bounds without a Content-Length header.
        context.SetEndpoint(route);
        context.RequestServices = app.Services;
        context.Response.Body = body;
        if (audit is null) await route.RequestDelegate!(context);
        else await CorporateAuditMiddleware.InvokeAsync(context, route.RequestDelegate!, audit);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private sealed class DroppedNamedReply : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Synthetic response loss.");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("Synthetic response loss."));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Synthetic response loss."));
    }

    [Theory]
    [InlineData("browser", "127.0.0.1", true)]
    [InlineData("paired", "127.0.0.1", true)]
    [InlineData("api-key", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Disabled_enrollment_routes_do_not_read_storage_for_denied_principals(string? principal, string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => throw new InvalidOperationException());
        Assert.Equal(403, (await Enrollment(app, EnrollName("Fixture"), Principal(principal, remote))).Status);
        Assert.Equal(403, (await Enrollment(app, EnrollSecret(new string('A', 32)), Principal(principal, remote))).Status);
    }

    [Theory]
    [InlineData("""{"displayName":"Fixture","role":"viewer","password":"fixture"}""")]
    [InlineData("""{"displayName":"Fixture","role":"owner"}""")]
    [InlineData("""{"displayName":"Fixture","role":"viewer","enabled":true}""")]
    [InlineData("""{"displayName":"   Fixture","role":"viewer"}""")]
    [InlineData("""{"displayName":"fixture@example.invalid","role":"viewer"}""")]
    [InlineData("""{"displayName":"Fixture","role":"viewer","role":"viewer"}""")]
    [InlineData("""{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","password":"fixture","password":"fixture"}""")]
    [InlineData("""{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","password":null}""")]
    [InlineData("""{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","password":"fixture","role":"operator"}""")]
    public async Task Enrollment_proposal_and_confirmation_have_disjoint_exact_bounded_shapes(string payload)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException());
        Assert.Equal(400, (await Enrollment(app, payload)).Status);
        Assert.Equal(400, (await Enrollment(app, payload.PadRight(1025))).Status);
    }

    [Fact]
    public async Task Disabled_enrollment_receipt_confirms_one_durable_commit_after_lost_response_and_is_consumed_once()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var builder = WebApplication.CreateBuilder();
        using var logs = new EnrollmentLogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        await using var core = builder.Build();
        core.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        var selectionContext = Principal("desktop");
        Assert.Equal(200, (await AccessSnapshot(core, selectionContext)).Status);
        Assert.Equal("1", selectionContext.Response.Headers["X-PaRuX-Named-Enrollment-Receipt"].ToString());
        string nonce = Assert.IsType<string>(Parse(await Enrollment(core, EnrollName("Receipt Fixture"))).Review);
        string check = JsonSerializer.Serialize(new { checkReceipt = nonce });
        Assert.Equal("unavailable", Parse(await Enrollment(core, check)).State);
        Assert.Equal(0, vault.ReadReviewedAccounts(owner)!.Revision);

        const string password = "synthetic enrollment receipt fixture";
        await Assert.ThrowsAsync<IOException>(() => Post(core, CorporateNamedAccountEnrollment.Route,
            EnrollSecret(nonce, password), Principal("desktop"), dropReply: true));

        var view = vault.ReadReviewedAccounts(owner)!;
        Assert.Equal(1, view.Revision);
        var account = Assert.Single(view.Accounts).Value;
        Assert.False(account.Enabled);
        Assert.Equal("review-changed", Parse(await Enrollment(core, EnrollSecret(nonce))).State);
        Assert.Equal("unavailable", Parse(await Enrollment(core,
            JsonSerializer.Serialize(new { checkReceipt = new string('B', 32) }))).State);
        Assert.Equal(400, (await Enrollment(core, JsonSerializer.Serialize(new { checkReceipt = nonce, password }))).Status);
        Assert.Equal(400, (await Enrollment(core, "{\"checkReceipt\":\"" + nonce + "\",\"checkReceipt\":\"" + nonce + "\"}")).Status);

        foreach (var actor in new[] { "paired", "browser", "connector", "api-key" })
            Assert.Equal(403, (await Enrollment(core, check, Principal(actor))).Status);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var cancelled = Principal("desktop");
        cancelled.RequestAborted = stop.Token;
        Assert.Equal(403, (await Enrollment(core, check, cancelled)).Status);

        var firstContext = Principal("desktop");
        var secondContext = Principal("desktop");
        var pending = await Task.WhenAll(Task.Run(() => Enrollment(core, check, firstContext)),
            Task.Run(() => Enrollment(core, check, secondContext)));
        Assert.Equal(new[] { "created-disabled", "unavailable" }, pending.Select(x => Parse(x).State).Order());
        Assert.All(pending, row => Assert.Null(Parse(row).Review));
        Assert.Equal("no-store", firstContext.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-store", secondContext.Response.Headers.CacheControl.ToString());
        foreach (string secret in new[] { "Receipt Fixture", password, account.Id, sandbox.InstallationId(), nonce, ReadSyntheticVerifier(sandbox, account.Id) })
        {
            Assert.DoesNotContain(pending, row => row.Body.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(logs.Messages, message => message.Contains(secret, StringComparison.Ordinal));
        }
        Assert.Equal("unavailable", Parse(await Enrollment(core, check)).State);
        Assert.Single(vault.ReadOwnerAudit(owner, 10)!.Entries);
        Assert.Equal(view.Revision, vault.ReadReviewedAccounts(owner)!.Revision);
    }

    [Fact]
    public async Task Enrollment_receipt_retires_on_superseding_confirmation_profile_root_expiry_or_core_restart()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        using var replacement = new Sandbox();
        _ = InitEnrollmentVault(replacement);
        Sandbox configured = sandbox;
        bool corporate = true;
        var clock = new SetupClock();
        await using var core = WebApplication.CreateBuilder().Build();
        core.MapCorporateNamedAccountReview(() => corporate, () => configured.Open(), clock);

        async Task<string> EnrollFixture(string name)
        {
            string nonce = Assert.IsType<string>(Parse(await Enrollment(core, EnrollName(name))).Review);
            Assert.Equal("created-disabled", Parse(await Enrollment(core, EnrollSecret(nonce))).State);
            return JsonSerializer.Serialize(new { checkReceipt = nonce });
        }

        string first = await EnrollFixture("First Fixture");
        string second = await EnrollFixture("Second Fixture");
        Assert.Equal("unavailable", Parse(await Enrollment(core, first)).State);
        await using var restarted = WebApplication.CreateBuilder().Build();
        restarted.MapCorporateNamedAccountReview(() => true, sandbox.Open, clock);
        Assert.Equal("unavailable", Parse(await Enrollment(restarted, second)).State);

        corporate = false;
        Assert.Equal(403, (await Enrollment(core, second)).Status);
        corporate = true;
        Assert.Equal("unavailable", Parse(await Enrollment(core, second)).State);

        string redirected = await EnrollFixture("Third Fixture");
        configured = replacement;
        Assert.Equal("unavailable", Parse(await Enrollment(core, redirected)).State);
        configured = sandbox;
        Assert.Equal("unavailable", Parse(await Enrollment(core, redirected)).State);

        string expired = await EnrollFixture("Fourth Fixture");
        clock.Advance();
        Assert.Equal("unavailable", Parse(await Enrollment(core, expired)).State);
        Assert.Equal(4, vault.ReadOwnerAudit(Principal("desktop"), 10)!.Entries.Count);
    }

    [Fact]
    public async Task Reviewed_enrollment_persists_one_disabled_account_and_one_sealed_audit_event_without_exposing_credentials()
    {
        using var sandbox = new Sandbox();
        var builder = WebApplication.CreateBuilder();
        using var logs = new EnrollmentLogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        await using var app = builder.Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        var routeAudit = new List<string>();
        void Record(string action, string subject, string detail) => routeAudit.Add($"{action} {subject} {detail}");
        Assert.Equal("unavailable", Parse(await Enrollment(app, EnrollName("Fixture"))).State);
        var vault = InitEnrollmentVault(sandbox);
        var proposed = await Post(app, CorporateNamedAccountEnrollment.Route, EnrollName("Élodie Fixture", "operator"), null, Record);
        Assert.DoesNotContain("Élodie Fixture", proposed.Body);
        Assert.DoesNotContain(sandbox.InstallationId(), proposed.Body);
        string review = Assert.IsType<string>(Parse(proposed).Review);
        var owner = Principal("desktop");
        Assert.Empty(vault.ReadReviewedAccounts(owner)!.Accounts);
        const string password = "synthetic enrollment passphrase";
        var confirmed = await Post(app, CorporateNamedAccountEnrollment.Route, EnrollSecret(review, password), null, Record);
        Assert.Equal("created-disabled", Parse(confirmed).State);
        Assert.DoesNotContain(password, confirmed.Body);
        Assert.DoesNotContain(password, File.ReadAllText(sandbox.Database));
        Assert.Equal("review-changed", Parse(await Enrollment(app, EnrollSecret(review))).State);
        Assert.Equal("duplicate-name", Parse(await Enrollment(app, EnrollName("élodie fixture"))).State);

        var snapshot = sandbox.Open().ReviewAccounts(owner).Accounts!;
        Assert.Equal(1, snapshot.Revision);
        var account = Assert.Single(snapshot.Accounts).Value;
        Assert.Equal("Élodie Fixture", account.DisplayName);
        Assert.Equal(CorporateHumanRole.Operator, account.Role);
        Assert.False(account.Enabled);
        var audit = Assert.Single(vault.ReadOwnerAudit(owner, 10)!.Entries);
        Assert.Equal(CorporateHumanAuditAction.EnrollDisabled, audit.Action);
        Assert.Equal(account.Id, audit.AccountId);
        Assert.False(audit.Enabled);
        Assert.DoesNotContain(account.Id, confirmed.Body);
        string verifier = ReadSyntheticVerifier(sandbox, account.Id);
        Assert.NotEmpty(logs.Messages); // Exercise actual ASP.NET route/result logging.
        Assert.Empty(routeAudit); // Private enrollment audit belongs in the scoped vault only.
        string projected = (await Read(app, owner)).Body;
        foreach (string secret in new[] { password, verifier, review, sandbox.InstallationId(), account.Id })
        {
            Assert.DoesNotContain(secret, projected, StringComparison.Ordinal);
            if (secret != review) Assert.DoesNotContain(secret, proposed.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, confirmed.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(logs.Messages, message => message.Contains(secret, StringComparison.Ordinal));
        }
        Assert.DoesNotContain(logs.Messages, message => message.Contains("Élodie Fixture", StringComparison.Ordinal));
        Assert.Empty((await Read(app, Principal("paired"))).Body);
        await using var ordinary = WebApplication.CreateBuilder().Build();
        ordinary.MapCorporateNamedAccountReview(() => false, () => throw new InvalidOperationException());
        Assert.Empty((await Read(ordinary, Principal("desktop"))).Body);
    }

    private static string ReadSyntheticVerifier(Sandbox sandbox, string accountId)
    {
        using var database = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = sandbox.Database, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false
            }.ConnectionString);
        database.Open();
        using var query = database.CreateCommand();
        query.CommandText = "SELECT payload FROM vault WHERE singleton=1";
        string sealedState = Assert.IsType<string>(query.ExecuteScalar());
        string? contents = sandbox.Protector.Unprotect("parux.corporate-human-accounts.v1:" + sandbox.InstallationId(), sealedState);
        Assert.NotNull(contents);
        using var json = JsonDocument.Parse(contents);
        return Assert.IsType<string>(json.RootElement.GetProperty("Verifiers").GetProperty(accountId).GetString());
    }

    private sealed class EnrollmentLogCapture : ILoggerProvider, ILogger
    {
        internal List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;
        public void Log<T>(LogLevel logLevel, EventId eventId, T state, Exception? exception,
            Func<T, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Competing_registry_edit_expiry_cancellation_owner_change_and_invalid_secret_cannot_enroll()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var clock = new SetupClock();
        string ownerId = "fixture-owner";
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, sandbox.Protector, () => true, () => ownerId), clock);
        async Task<string> Review() => Assert.IsType<string>(Parse(await Enrollment(app, EnrollName("First Fixture"))).Review);
        async Task<string> Confirm(string review, string password = "synthetic enrollment passphrase") =>
            Parse(await Enrollment(app, EnrollSecret(review, password))).State;
        var owner = Principal("desktop");
        string stale = await Review();
        string install = sandbox.InstallationId();
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Enroll(owner, new(install, 0), "Other Fixture",
            CorporateHumanRole.Viewer, "other fixture passphrase").Outcome);
        Assert.Equal("review-changed", await Confirm(stale));

        string expired = await Review();
        clock.Advance();
        Assert.Equal("review-changed", await Confirm(expired));
        string cancelled = await Review();
        using var abort = new CancellationTokenSource();
        abort.Cancel();
        var retired = Principal("desktop");
        retired.RequestAborted = abort.Token;
        Assert.Equal(403, (await Enrollment(app, EnrollSecret(cancelled), retired)).Status);
        string superseding = await Review();
        Assert.Equal("review-changed", await Confirm(cancelled));
        ownerId = "a-different-fixture-owner";
        Assert.Equal("review-changed", await Confirm(superseding));
        ownerId = "fixture-owner";
        string invalid = await Review();
        Assert.Equal("invalid-password", await Confirm(invalid, "short"));
        Assert.Equal("review-changed", await Confirm(invalid));
        Assert.Equal("Other Fixture", Assert.Single(vault.ReadReviewedAccounts(owner)!.Accounts).Value.DisplayName);
        Assert.Single(vault.ReadOwnerAudit(owner, 10)!.Entries);
    }

    [Fact]
    public async Task Actual_enrollment_rolls_back_if_request_retires_during_sealed_SQLite_commit()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        using var cancellation = new CancellationTokenSource();
        var protector = new PausedProtection(sandbox.Protector, cancellation.Cancel);
        var owner = Principal("desktop");
        var retiring = Principal("desktop");
        retiring.RequestAborted = cancellation.Token;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, protector, () => true, () => "fixture-owner"));
        string nonce = Assert.IsType<string>(Parse(await Enrollment(app, EnrollName("Fixture"))).Review);
        Assert.Equal(403, (await Enrollment(app, EnrollSecret(nonce), retiring)).Status);
        Assert.Empty(vault.ReadReviewedAccounts(owner)!.Accounts);
        Assert.Empty(vault.ReadOwnerAudit(owner, 10)!.Entries);
        Assert.Equal("review-changed", Parse(await Enrollment(app, EnrollSecret(nonce))).State);
    }

    [Fact]
    public async Task Concurrent_enrollment_confirmation_does_not_duplicate_a_vault_event()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pause = new PausedProtection(sandbox.Protector, () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, pause, () => true, () => "fixture-owner"));
        string nonce = Assert.IsType<string>(Parse(await Enrollment(app, EnrollName("Fixture"))).Review);
        var first = Task.Run(() => Enrollment(app, EnrollSecret(nonce)));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal("review-changed", Parse(await Enrollment(app, EnrollSecret(nonce))).State);
            Assert.Equal("review-changed", Parse(await Enrollment(app, EnrollName("Other Fixture"))).State);
        }
        finally { release.Set(); }
        Assert.Equal("created-disabled", Parse(await first).State);
        var owner = Principal("desktop");
        Assert.Single(vault.ReadReviewedAccounts(owner)!.Accounts);
        Assert.Single(vault.ReadOwnerAudit(owner, 10)!.Entries);
    }

    private static CorporateHumanAccountVault InitEnrollmentVault(Sandbox sandbox)
    {
        var owner = Principal("desktop");
        var issuer = sandbox.Open();
        Assert.Equal(CorporateHumanSetupOutcome.Published, issuer.PublishReviewedSetup(owner, issuer.ReviewSetup(owner)!));
        var vault = new CorporateHumanAccountVault(sandbox.Vault, sandbox.InstallationId(), sandbox.Protector, () => true);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Initialize(owner));
        return vault;
    }

    private static Task<(int Status, string Body)> Enrollment(WebApplication app, string payload, HttpContext? context = null) =>
        Post(app, CorporateNamedAccountEnrollment.Route, payload, context);

    private static string EnrollName(string displayName, string role = "viewer") => JsonSerializer.Serialize(new { displayName, role });
    private static string EnrollSecret(string review, string password = "synthetic enrollment passphrase") =>
        JsonSerializer.Serialize(new { review, password });

    [Theory]
    [InlineData("web:fixture", "127.0.0.1", true)]
    [InlineData("device:fixture", "127.0.0.1", true)]
    [InlineData("apikey:fixture", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Named_access_review_never_uses_paired_browser_provider_or_standard_authority(string? actor,
        string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => throw new InvalidOperationException());
        Assert.Equal(403, (await AccessSnapshot(app, Principal(actor, remote))).Status);
        Assert.Equal(403, (await Post(app, CorporateNamedAccountAccess.Route,
            AccessProposal(new string('F', 32)), Principal(actor, remote))).Status);
        Assert.Equal(403, (await Post(app, CorporateNamedAccountAccess.Route,
            AccessConfirm(new string('F', 32)), Principal(actor, remote))).Status);
        Assert.Equal(403, (await Post(app, CorporateNamedAccountAccess.Route,
            RecoveryConfirm(new string('F', 32)), Principal(actor, remote))).Status);
    }

    [Fact]
    public async Task Reviewed_named_account_lifecycle_portable_fixture()
    {
        using var sandbox = new Sandbox();
        await RunReviewedNamedAccountLifecycleAsync(sandbox);
    }

    private static async Task RunReviewedNamedAccountLifecycleAsync(Sandbox sandbox)
    {
        const string primary = "Exact Fixture", sibling = "Sibling Fixture";
        const string initialSecret = "synthetic initial fixture passphrase";
        const string changedSecret = "synthetic changed fixture passphrase";
        const string siblingSecret = "synthetic sibling fixture passphrase";
        const string statusAction = CorporateNamedHumanSignIn.Status;
        var owner = Principal("desktop");
        await using var core = WebApplication.CreateBuilder().Build();
        core.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);

        Assert.Equal("unavailable", Parse(await Setup(core, Command("empty-vault", null))).State);
        Assert.Equal(403, (await Setup(core, Command("installation", null), Principal("device:fixture"))).Status);
        foreach (string step in new[] { "installation", "empty-vault" })
        {
            var review = Parse(await Setup(core, Command(step, null)));
            string nonce = Assert.IsType<string>(review.Review);
            Assert.Equal("published", Parse(await Setup(core, Command(step, nonce))).State);
            Assert.Equal("review-changed", Parse(await Setup(core, Command(step, nonce))).State);
        }

        await EnrollDisabledAsync(primary, initialSecret);
        Assert.Equal("unavailable", HumanReply(await SignInFromList(core, primary, initialSecret)).State);
        await ApplyAccessAsync(core, AccessProposal(await AccessSelection(core)));
        await EnrollDisabledAsync(sibling, siblingSecret);
        await ApplyAccessAsync(core, AccessProposal(await AccessSelection(core), name: sibling, newRole: "viewer"));

        string first = await SignInAsync(core, primary, initialSecret, "operator");
        string unaffected = await SignInAsync(core, sibling, siblingSecret, "viewer");
        Assert.Equal("reviewed", HistoryReply(await OwnHistory(core, OwnCommand(first))).State);
        Assert.Equal("unavailable", HistoryReply(await OwnHistory(core, OwnCommand(unaffected))).State);
        Assert.Equal(403, (await OwnAccess(core, OwnCommand(first), Principal("device:fixture"))).Status);

        var reviewRecovery = await Act(core, RecoveryProposal(await AccessSelection(core), "operator", true));
        string recovery = Assert.IsType<string>(reviewRecovery.Review);
        Assert.Equal("ready", reviewRecovery.State);
        Assert.Equal(403, (await Post(core, CorporateNamedAccountAccess.Route,
            RecoveryConfirm(recovery, changedSecret), Principal("device:fixture"))).Status);
        Assert.Equal("applied", (await Act(core, RecoveryConfirm(recovery, changedSecret))).State);
        Assert.Equal("review-changed", (await Act(core, RecoveryConfirm(recovery, changedSecret))).State);
        Assert.Equal("unavailable", HumanReply(await Human(core, SessionCommand(statusAction, first))).State);
        Assert.Equal("active", HumanReply(await Human(core, SessionCommand(statusAction, unaffected))).State);

        // A fresh mapping uses the same durable protected fixture but none of the
        // earlier Core's process-local admission, review or capability objects.
        await using var reopened = WebApplication.CreateBuilder().Build();
        reopened.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        Assert.Equal("unavailable", HumanReply(await Human(reopened, SessionCommand(statusAction, unaffected))).State);
        Assert.Equal("unavailable", HumanReply(await SignInFromList(reopened, primary, initialSecret)).State);
        string recovered = await SignInAsync(reopened, primary, changedSecret, "operator");
        string siblingAfterRestart = await SignInAsync(reopened, sibling, siblingSecret, "viewer");
        var revoke = AccessProposal(await AccessSelection(reopened), currentRole: "operator", currentEnabled: true, revoke: true);
        await ApplyAccessAsync(reopened, revoke);
        Assert.Equal("unavailable", HumanReply(await Human(reopened, SessionCommand(statusAction, recovered))).State);
        Assert.Equal("active", HumanReply(await Human(reopened, SessionCommand(statusAction, siblingAfterRestart))).State);
        string activeOperator = await SignInAsync(reopened, primary, changedSecret, "operator");
        string stablePrimaryId = Assert.Single(sandbox.Open().ReviewAccounts(owner).Accounts!.Accounts.Values,
            row => row.DisplayName == primary).Id;

        // A live downgrade retires the prior Operator instead of inheriting its
        // access. A fresh Viewer login must not see the Operator-only history.
        await ApplyAccessAsync(reopened, AccessProposal(await AccessSelection(reopened),
            currentRole: "operator", currentEnabled: true, newRole: "viewer"));
        Assert.Equal("unavailable", HumanReply(await Human(reopened, SessionCommand(statusAction, activeOperator))).State);
        Assert.Equal("unavailable", HistoryReply(await OwnHistory(reopened, OwnCommand(activeOperator))).State);
        string downgraded = await SignInAsync(reopened, primary, changedSecret, "viewer");
        Assert.Equal("unavailable", HistoryReply(await OwnHistory(reopened, OwnCommand(downgraded))).State);
        Assert.Equal("active", HumanReply(await Human(reopened, SessionCommand(statusAction, siblingAfterRestart))).State);

        await ApplyAccessAsync(reopened, AccessProposal(await AccessSelection(reopened),
            currentRole: "viewer", currentEnabled: true, newRole: "viewer", newEnabled: false));
        Assert.Equal("unavailable", HumanReply(await Human(reopened, SessionCommand(statusAction, downgraded))).State);
        Assert.Equal("unavailable", HumanReply(await SignInFromList(reopened, primary, changedSecret)).State);
        Assert.Equal("active", HumanReply(await Human(reopened, SessionCommand(statusAction, siblingAfterRestart))).State);

        // Disable is durable, not merely a process-local revocation. Renaming
        // the disabled row cannot activate it, and re-enabling is a new review.
        const string renamed = "Renamed Fixture";
        await using var reopenedDisabled = WebApplication.CreateBuilder().Build();
        reopenedDisabled.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        Assert.Equal("unavailable", HumanReply(await Human(reopenedDisabled, SessionCommand(statusAction, downgraded))).State);
        Assert.Equal("unavailable", HumanReply(await SignInFromList(reopenedDisabled, primary, changedSecret)).State);
        string siblingStillEnabled = await SignInAsync(reopenedDisabled, sibling, siblingSecret, "viewer");
        await ApplyAccessAsync(reopenedDisabled, RenameProposal(await AccessSelection(reopenedDisabled), primary, renamed));
        Assert.Equal("unavailable", HumanReply(await SignInFromList(reopenedDisabled, renamed, changedSecret)).State);
        var renamedDisabled = Assert.Single(sandbox.Open().ReviewAccounts(owner).Accounts!.Accounts.Values,
            row => row.DisplayName == renamed);
        Assert.Equal((stablePrimaryId, false, CorporateHumanRole.Viewer, 7L),
            (renamedDisabled.Id, renamedDisabled.Enabled, renamedDisabled.Role, renamedDisabled.SessionGeneration));
        await ApplyAccessAsync(reopenedDisabled, AccessProposal(await AccessSelection(reopenedDisabled),
            name: renamed, newRole: "viewer"));
        Assert.Equal("unavailable", HumanReply(await SignInFromList(reopenedDisabled, primary, changedSecret)).State);
        Assert.Equal("unavailable", HumanReply(await Human(reopenedDisabled, SessionCommand(statusAction, activeOperator))).State);
        Assert.Equal("unavailable", HumanReply(await Human(reopenedDisabled, SessionCommand(statusAction, downgraded))).State);
        string restoredViewer = await SignInAsync(reopenedDisabled, renamed, changedSecret, "viewer");
        Assert.Equal("unavailable", HistoryReply(await OwnHistory(reopenedDisabled, OwnCommand(restoredViewer))).State);
        Assert.Equal("active", HumanReply(await Human(reopenedDisabled, SessionCommand(statusAction, siblingStillEnabled))).State);

        var persisted = sandbox.Open().ReviewAccounts(owner).Accounts!;
        Assert.Equal(10, persisted.Revision);
        var account = Assert.Single(persisted.Accounts.Values, row => row.DisplayName == renamed);
        var other = Assert.Single(persisted.Accounts.Values, row => row.DisplayName == sibling);
        Assert.Equal((stablePrimaryId, true, CorporateHumanRole.Viewer, 8L),
            (account.Id, account.Enabled, account.Role, account.SessionGeneration));
        Assert.Equal((true, CorporateHumanRole.Viewer, 2L), (other.Enabled, other.Role, other.SessionGeneration));
        var vault = new CorporateHumanAccountVault(sandbox.Vault, sandbox.InstallationId(), sandbox.Protector, () => true);
        var audit = vault.ReadOwnerAudit(owner, 10)!;
        Assert.Equal(0, audit.EarlierEventsNotRetained);
        Assert.Equal(new[]
        {
            (10L, CorporateHumanAuditAction.ChangeAccess, account.Id, CorporateHumanRole.Viewer, true, 8L),
            (9L, CorporateHumanAuditAction.RenameAccount, account.Id, CorporateHumanRole.Viewer, false, 7L),
            (8L, CorporateHumanAuditAction.ChangeAccess, account.Id, CorporateHumanRole.Viewer, false, 6L),
            (7L, CorporateHumanAuditAction.ChangeAccess, account.Id, CorporateHumanRole.Viewer, true, 5L),
            (6L, CorporateHumanAuditAction.RevokeSessions, account.Id, CorporateHumanRole.Operator, true, 4L),
            (5L, CorporateHumanAuditAction.ResetCredential, account.Id, CorporateHumanRole.Operator, true, 3L),
            (4L, CorporateHumanAuditAction.ChangeAccess, other.Id, CorporateHumanRole.Viewer, true, 2L),
            (3L, CorporateHumanAuditAction.EnrollDisabled, other.Id, CorporateHumanRole.Viewer, false, 1L),
            (2L, CorporateHumanAuditAction.ChangeAccess, account.Id, CorporateHumanRole.Operator, true, 2L),
            (1L, CorporateHumanAuditAction.EnrollDisabled, account.Id, CorporateHumanRole.Viewer, false, 1L)
        }, audit.Entries.Select(row => (row.Revision, row.Action, row.AccountId, row.Role, row.Enabled, row.SessionGeneration)));

        async Task EnrollDisabledAsync(string displayName, string secret)
        {
            var proposed = Parse(await Enrollment(core, EnrollName(displayName)));
            string nonce = Assert.IsType<string>(proposed.Review);
            Assert.Equal("created-disabled", Parse(await Enrollment(core, EnrollSecret(nonce, secret))).State);
            Assert.Equal("review-changed", Parse(await Enrollment(core, EnrollSecret(nonce, secret))).State);
        }

        static async Task ApplyAccessAsync(WebApplication host, string request)
        {
            var displayed = await Act(host, request);
            Assert.Equal("ready", displayed.State);
            string nonce = Assert.IsType<string>(displayed.Review);
            Assert.Equal("applied", (await Act(host, AccessConfirm(nonce))).State);
            Assert.Equal("review-changed", (await Act(host, AccessConfirm(nonce))).State);
        }

        static async Task<string> SignInAsync(WebApplication host, string name, string password, string role)
        {
            var result = HumanReply(await SignInFromList(host, name, password));
            Assert.Equal("signed-in", result.State);
            string capability = Assert.IsType<string>(result.Capability);
            Assert.Equal(new CorporateNamedHumanOwnAccess("confirmed", name, role),
                OwnReply(await OwnAccess(host, OwnCommand(capability))));
            return capability;
        }
    }

    [Fact]
    public async Task Exact_saved_access_and_separate_revocation_publish_one_generation_each_and_keep_other_accounts()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string installation = sandbox.InstallationId();
        var account = vault.Enroll(owner, new(installation, 0), "Exact Fixture", CorporateHumanRole.Viewer, "synthetic fixture secret").Account!;
        var other = vault.Enroll(owner, new(installation, 1), "Other Fixture", CorporateHumanRole.Viewer, "secondary fixture secret").Account!;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        var displayed = await AccessSnapshot(app, owner);
        Assert.Equal(200, displayed.Status);
        Assert.Equal("no-store", displayed.Cache);
        Assert.DoesNotContain(account.Id, displayed.Body);
        Assert.DoesNotContain(other.Id, displayed.Body);
        Assert.DoesNotContain(installation, displayed.Body);
        Assert.DoesNotContain("generation", displayed.Body, StringComparison.OrdinalIgnoreCase);
        var selections = JsonSerializer.Deserialize<CorporateNamedAccountAccessSnapshot>(displayed.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(selections.IsDisplayable());
        string selection = selections.Selection!;
        Assert.Equal("review-changed", (await Act(app, AccessProposal(new string('A', 32)))).State);
        Assert.Equal("review-changed", (await Act(app, AccessProposal(selection, name: "exact fixture"))).State);
        Assert.Equal("review-changed", (await Act(app, AccessProposal(selection, currentRole: "operator"))).State);
        var review = await Act(app, AccessProposal(selection));
        Assert.Equal("ready", review.State);
        Assert.False(vault.ReadReviewedAccounts(owner)!.Accounts[account.Id].Enabled);
        Assert.Equal("applied", (await Act(app, AccessConfirm(review.Review!))).State);
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(review.Review!))).State);
        Assert.Equal("review-changed", (await Act(app, AccessProposal(selection))).State);
        var changed = sandbox.Open().ReviewAccounts(owner).Accounts!;
        Assert.Equal(3, changed.Revision);
        Assert.Equal(CorporateHumanRole.Operator, changed.Accounts[account.Id].Role);
        Assert.True(changed.Accounts[account.Id].Enabled);
        Assert.Equal(2, changed.Accounts[account.Id].SessionGeneration);
        Assert.Equal(other, changed.Accounts[other.Id]);

        string fresh = await AccessSelection(app);
        var revoke = await Act(app, AccessProposal(fresh, currentRole: "operator", currentEnabled: true, revoke: true));
        Assert.Equal("ready", revoke.State);
        Assert.Equal("applied", (await Act(app, AccessConfirm(revoke.Review!))).State);
        var revoked = sandbox.Open().ReviewAccounts(owner).Accounts!;
        Assert.Equal(4, revoked.Revision);
        Assert.Equal(changed.Accounts[account.Id] with { SessionGeneration = 3 }, revoked.Accounts[account.Id]);
        Assert.Equal(other, revoked.Accounts[other.Id]);
        var events = vault.ReadOwnerAudit(owner, 10)!.Entries;
        Assert.Equal(new[] { CorporateHumanAuditAction.RevokeSessions, CorporateHumanAuditAction.ChangeAccess },
            events.Take(2).Select(entry => entry.Action));

        var disable = await Act(app, AccessProposal(await AccessSelection(app), currentRole: "operator",
            currentEnabled: true, newRole: "operator", newEnabled: false));
        Assert.Equal("ready", disable.State);
        Assert.Equal("applied", (await Act(app, AccessConfirm(disable.Review!))).State);
        var disabled = vault.ReadReviewedAccounts(owner)!;
        Assert.False(disabled.Accounts[account.Id].Enabled);
        Assert.Equal(4, disabled.Accounts[account.Id].SessionGeneration);
        Assert.Equal(other, disabled.Accounts[other.Id]);
    }

    [Fact]
    public async Task Stale_visible_snapshot_matching_after_ABA_and_competing_review_cannot_write()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string install = sandbox.InstallationId();
        var account = vault.Enroll(owner, new(install, 0), "Exact Fixture", CorporateHumanRole.Viewer, "synthetic fixture secret").Account!;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        string stale = await AccessSelection(app);
        Assert.Equal(CorporateHumanVaultOutcome.Applied,
            vault.ChangeAccess(owner, new(install, 1), account.Id, 1, CorporateHumanRole.Operator, true).Outcome);
        Assert.Equal(CorporateHumanVaultOutcome.Applied,
            vault.ChangeAccess(owner, new(install, 2), account.Id, 2, CorporateHumanRole.Viewer, false).Outcome);
        Assert.Equal("review-changed", (await Act(app, AccessProposal(stale))).State);
        string fresh = await AccessSelection(app);
        var proposal = await Act(app, AccessProposal(fresh));
        Assert.Equal("ready", proposal.State);
        var latest = await Act(app, AccessProposal(fresh, revoke: true));
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(proposal.Review!))).State);
        Assert.Equal("ready", latest.State);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(install, 3), account.Id, 3).Outcome);
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(latest.Review!))).State);
        Assert.Equal(4, vault.ReadReviewedAccounts(owner)!.Revision);
    }

    [Fact]
    public async Task Expired_selection_and_consent_and_a_changed_Windows_owner_do_not_commit()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Enroll(owner, new(sandbox.InstallationId(), 0),
            "Exact Fixture", CorporateHumanRole.Viewer, "synthetic fixture secret").Outcome);
        var clock = new SetupClock();
        string ownerId = "fixture-owner";
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, sandbox.Protector, () => true, () => ownerId), clock);
        string stale = await AccessSelection(app);
        clock.Advance();
        Assert.Equal("review-changed", (await Act(app, AccessProposal(stale))).State);
        string? expired = (await Act(app, AccessProposal(await AccessSelection(app)))).Review;
        Assert.True(CorporateNamedAccountSetup.IsReview(expired));
        clock.Advance();
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(expired!))).State);
        string? retired = (await Act(app, AccessProposal(await AccessSelection(app)))).Review;
        Assert.True(CorporateNamedAccountSetup.IsReview(retired));
        ownerId = "different-owner-fixture";
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(retired!))).State);
        Assert.Single(vault.ReadOwnerAudit(owner, 10)!.Entries);
        Assert.Equal(1, vault.ReadReviewedAccounts(owner)!.Revision);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task One_access_confirmation_stages_while_competitors_are_busy_and_retirement_rolls_back(
        bool cancel, bool leaveProfile)
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var account = vault.Enroll(owner, new(sandbox.InstallationId(), 0), "Exact Fixture", CorporateHumanRole.Viewer, "synthetic fixture secret").Account!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var abort = new CancellationTokenSource();
        bool corporate = true;
        var protection = new PausedProtection(sandbox.Protector, () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () =>
            new(sandbox.Package, sandbox.Server, protection, () => corporate, () => "fixture-owner"));
        string selection = await AccessSelection(app);
        var proposed = await Act(app, AccessProposal(selection));
        var committing = Principal("desktop");
        committing.RequestAborted = abort.Token;
        var first = Task.Run(() => Post(app, CorporateNamedAccountAccess.Route, AccessConfirm(proposed.Review!), committing));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal("busy", (await Act(app, AccessConfirm(proposed.Review!))).State);
            Assert.Equal("busy", (await Act(app, AccessProposal(selection))).State);
            if (cancel) abort.Cancel();
            if (leaveProfile)
            {
                corporate = false;
                Assert.Equal(403, (await AccessSnapshot(app, owner)).Status);
                corporate = true;
            }
        }
        finally { release.Set(); }
        var result = await first;
        if (cancel) Assert.Equal(403, result.Status);
        else Assert.Equal(leaveProfile ? "review-changed" : "applied", Parse(result).State);
        var saved = vault.ReadReviewedAccounts(owner)!;
        Assert.Equal(!(cancel || leaveProfile), saved.Accounts[account.Id].Enabled);
        Assert.Equal(cancel || leaveProfile ? 1 : 2, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);
    }

    [Fact]
    public async Task Strict_access_shapes_cannot_supply_IDs_generations_or_change_during_confirmation()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException());
        string nonce = new string('A', 32);
        foreach (string command in new[]
        {
            JsonSerializer.Serialize(new { review = nonce, name = "Exact Fixture" }),
            JsonSerializer.Serialize(new { review = nonce, id = nonce }),
            JsonSerializer.Serialize(new { review = nonce, generation = 1 }),
            """{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}""",
            "{}",
            AccessConfirm(nonce).PadRight(CorporateNamedAccountAccess.MaximumRequestBytes + 1)
        })
            Assert.Equal(400, (await Post(app, CorporateNamedAccountAccess.Route, command, null)).Status);
    }

    private static async Task<(int Status, string Body, string Cache)> AccessSnapshot(WebApplication app, HttpContext? context = null)
    {
        context ??= Principal("desktop");
        var route = Route(app, CorporateNamedAccountAccess.Route);
        Assert.NotNull(route.Metadata.GetMetadata<PaRuX.Server.Gateway.DesktopOwnerOnlyMarker>());
        await using var body = new MemoryStream();
        context.Request.Path = CorporateNamedAccountAccess.Route;
        context.Request.Method = HttpMethods.Get;
        context.SetEndpoint(route);
        context.RequestServices = app.Services;
        context.Response.Body = body;
        await route.RequestDelegate!(context);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()), context.Response.Headers.CacheControl.ToString());
    }

    private static async Task<string> AccessSelection(WebApplication app) =>
        JsonSerializer.Deserialize<CorporateNamedAccountAccessSnapshot>((await AccessSnapshot(app)).Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Selection!;

    private static string AccessProposal(string selection, string name = "Exact Fixture", string currentRole = "viewer",
        bool currentEnabled = false, bool revoke = false, string newRole = "operator", bool newEnabled = true) => JsonSerializer.Serialize(new
        {
            selection, name, currentRole, currentEnabled,
            action = revoke ? CorporateNamedAccountAccess.Revoke : CorporateNamedAccountAccess.Change,
            newRole = revoke ? null : newRole, newEnabled = revoke ? (bool?)null : newEnabled
        });

    [Theory]
    [InlineData(CorporateNamedAccountAccess.Change)]
    [InlineData(CorporateNamedAccountAccess.Revoke)]
    [InlineData(CorporateNamedAccountAccess.Recover)]
    public async Task Named_access_receipt_recovers_only_a_committed_exact_confirmation_after_lost_delivery(string action)
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string installation = sandbox.InstallationId();
        var account = vault.Enroll(owner, new(installation, 0), "Exact Fixture", CorporateHumanRole.Viewer, "synthetic fixture secret").Account!;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        string selection = await AccessSelection(app);
        var proposal = await Act(app, action == CorporateNamedAccountAccess.Recover
            ? RecoveryProposal(selection) : AccessProposal(selection, revoke: action == CorporateNamedAccountAccess.Revoke));
        Assert.Equal("ready", proposal.State);
        string nonce = proposal.Review!;
        string check = JsonSerializer.Serialize(new { checkReceipt = nonce });
        Assert.Equal("unavailable", (await Act(app, check)).State);
        Assert.Equal(1, vault.ReadReviewedAccounts(owner)!.Revision);
        string confirmation = action == CorporateNamedAccountAccess.Recover ? RecoveryConfirm(nonce) : AccessConfirm(nonce);

        // A transport failure after the SQLite commit must not cancel the stored result.
        await Assert.ThrowsAsync<IOException>(() => Post(app, CorporateNamedAccountAccess.Route,
            confirmation, Principal("desktop"), dropReply: true));

        Assert.Equal(2, sandbox.Open().ReviewAccounts(owner).Accounts!.Revision);
        Assert.Equal("review-changed", (await Act(app, confirmation)).State);
        var sibling = Principal("device:fixture");
        Assert.Equal(403, (await Post(app, CorporateNamedAccountAccess.Route, check, sibling)).Status);
        Assert.Equal("unavailable", (await Act(app, JsonSerializer.Serialize(new { checkReceipt = new string('B', 32) }))).State);
        Assert.Equal(400, (await Post(app, CorporateNamedAccountAccess.Route,
            JsonSerializer.Serialize(new { checkReceipt = nonce, review = nonce }), null)).Status);
        var exactContext = Principal("desktop");
        var result = await Post(app, CorporateNamedAccountAccess.Route, check, exactContext);
        Assert.Equal("no-store", exactContext.Response.Headers.CacheControl.ToString());
        Assert.Equal(new CorporateNamedAccountSetup("applied", null), Parse(result));
        Assert.DoesNotContain(account.Id, result.Body);
        Assert.DoesNotContain("Exact Fixture", result.Body);
        Assert.DoesNotContain(nonce, result.Body);
        Assert.Equal(2, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);
    }

    [Theory]
    [InlineData("invalid-credential", "invalid-password", true)]
    [InlineData("stale-revision", "review-changed", true)]
    [InlineData("indeterminate-write", "unavailable", false)]
    public async Task Named_access_receipt_keeps_exact_earlier_revocation_only_across_definite_same_vault_refusal(
        string outcome, string expected, bool preserved)
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string installation = sandbox.InstallationId();
        _ = vault.Enroll(owner, new(installation, 0), "Exact Fixture", CorporateHumanRole.Viewer, "synthetic fixture secret");
        var sibling = vault.Enroll(owner, new(installation, 1), "Sibling Fixture", CorporateHumanRole.Viewer,
            "synthetic sibling secret").Account!;
        var clock = new SetupClock();
        await using var core = WebApplication.CreateBuilder().Build();
        core.MapCorporateNamedAccountReview(() => true, sandbox.Open, clock);

        var earlier = await Act(core, AccessProposal(await AccessSelection(core), revoke: true));
        Assert.Equal("ready", earlier.State);
        await Assert.ThrowsAsync<IOException>(() => Post(core, CorporateNamedAccountAccess.Route,
            AccessConfirm(earlier.Review!), Principal("desktop"), dropReply: true));

        clock.Advance(TimeSpan.FromSeconds(90));
        var later = await Act(core, JsonSerializer.Serialize(new
        {
            selection = await AccessSelection(core), name = "Sibling Fixture", currentRole = "viewer",
            currentEnabled = false, action = CorporateNamedAccountAccess.Recover, newRole = (string?)null, newEnabled = (bool?)null
        }));
        Assert.Equal("ready", later.State);
        if (outcome == "stale-revision")
            Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(installation, 3),
                sibling.Id, sibling.SessionGeneration).Outcome);
        if (outcome == "indeterminate-write")
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = sandbox.Database, Pooling = false }.ConnectionString);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER synthetic_refuse_change BEFORE INSERT ON owner_audit
                BEGIN SELECT RAISE(ABORT, 'fixture refuses commit'); END;
                """;
            command.ExecuteNonQuery();
        }

        string submitted = RecoveryConfirm(later.Review!, outcome == "invalid-credential" ? "short" : "synthetic fixture replacement");
        Assert.Equal(expected, (await Act(core, submitted)).State);
        Assert.Equal("review-changed", (await Act(core, submitted)).State);
        Assert.Equal("unavailable", (await Act(core, Receipt(later.Review!))).State);
        var receiptContext = Principal("desktop");
        var recovered = await Post(core, CorporateNamedAccountAccess.Route, Receipt(earlier.Review!), receiptContext);
        Assert.Equal("no-store", receiptContext.Response.Headers.CacheControl.ToString());
        Assert.Equal(preserved ? "applied" : "unavailable", Parse(recovered).State);
        Assert.DoesNotContain("Exact Fixture", recovered.Body);
        Assert.DoesNotContain("Sibling Fixture", recovered.Body);
        Assert.DoesNotContain(earlier.Review!, recovered.Body);

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("unavailable", (await Act(core, Receipt(earlier.Review!))).State);
        Assert.Equal(outcome == "stale-revision" ? 4 : 3, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);

        static string Receipt(string nonce) => JsonSerializer.Serialize(new { checkReceipt = nonce });
    }

    [Fact]
    public async Task Named_access_receipt_never_crosses_retirement_restart_or_lifetime()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        _ = vault.Enroll(owner, new(sandbox.InstallationId(), 0), "Exact Fixture", CorporateHumanRole.Viewer,
            "synthetic fixture secret");
        using var replacement = new Sandbox();
        _ = InitEnrollmentVault(replacement);
        Sandbox configured = sandbox;
        bool corporate = true;
        var clock = new SetupClock();
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => configured.Open(), clock);
        async Task<string> Revoke()
        {
            var review = await Act(app, AccessProposal(await AccessSelection(app), revoke: true));
            Assert.Equal("applied", (await Act(app, AccessConfirm(review.Review!))).State);
            return JsonSerializer.Serialize(new { checkReceipt = review.Review });
        }
        var first = await Revoke();
        var second = await Revoke();
        Assert.Equal("unavailable", (await Act(app, first)).State);
        Assert.Equal("applied", (await Act(app, second)).State);
        await using var restarted = WebApplication.CreateBuilder().Build();
        restarted.MapCorporateNamedAccountReview(() => true, sandbox.Open, clock);
        Assert.Equal("unavailable", (await Act(restarted, second)).State);
        corporate = false;
        Assert.Equal(403, (await Post(app, CorporateNamedAccountAccess.Route, second, null)).Status);
        corporate = true;
        Assert.Equal("unavailable", (await Act(app, second)).State);
        string redirected = await Revoke();
        configured = replacement;
        Assert.Equal("unavailable", (await Act(app, redirected)).State);
        configured = sandbox;
        Assert.Equal("unavailable", (await Act(app, redirected)).State);
        string last = await Revoke();
        clock.Advance();
        Assert.Equal("unavailable", (await Act(app, last)).State);
        Assert.Equal(5, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);
    }

    [Fact]
    public async Task Named_owner_activity_requires_current_local_review_and_no_actor_or_private_identifiers_escape()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = InitEnrollmentVault(sandbox);
        var first = EnableNamed(vault, sandbox, "Fixture A");
        _ = EnableNamed(vault, sandbox, "Fixture B");
        var clock = new SetupClock();
        await using var core = WebApplication.CreateBuilder().Build();
        core.MapCorporateNamedAccountReview(() => true, sandbox.Open, clock);
        var view = Principal("desktop");
        Assert.Equal(200, (await AccessSnapshot(core, view)).Status);
        Assert.Equal("1", view.Response.Headers[CorporateNamedOwnerActivity.CapabilityHeader]);
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = new CorporateNamedOwnerActivityRequest(Guid.NewGuid(), await AccessSelection(core));
        string payload = JsonSerializer.Serialize(request, wire);
        var auditContext = Principal("desktop");
        var response = await Post(core, CorporateNamedOwnerActivity.Route, payload, auditContext);
        Assert.Equal("no-store", auditContext.Response.Headers.CacheControl.ToString());
        var received = JsonSerializer.Deserialize<CorporateNamedOwnerActivity>(response.Body, wire);
        Assert.Equal(200, response.Status);
        Assert.True(received?.IsDisplayable(request.RequestId));
        Assert.Equal("reviewed", received!.State);
        Assert.Equal(new[] { "Fixture B", "Fixture B", "Fixture A", "Fixture A" },
            received.Events.Select(row => row.CurrentName));
        Assert.DoesNotContain(first.Id, response.Body);
        Assert.DoesNotContain("desktop-owner", response.Body);
        Assert.DoesNotContain(request.Selection, response.Body);
        Assert.True(CorporateNamedHumanSignIn.IsPrivateRoute(CorporateNamedOwnerActivity.Route));

        foreach (var actor in new[] { "browser", "paired", "api-key", "device:fixture" })
            Assert.Equal(403, (await Post(core, CorporateNamedOwnerActivity.Route, payload, Principal(actor))).Status);
        Assert.Equal(403, (await Post(core, CorporateNamedOwnerActivity.Route, payload, Principal(null))).Status);
        Assert.Equal(403, (await Post(core, CorporateNamedOwnerActivity.Route, payload, Principal("desktop", "192.0.2.1"))).Status);
        Assert.Equal(400, (await Post(core, CorporateNamedOwnerActivity.Route, payload.Replace("}", ",\"extra\":true}"), null)).Status);
        Assert.Equal(400, (await Post(core, CorporateNamedOwnerActivity.Route,
            payload.PadRight(CorporateNamedOwnerActivity.MaximumRequestBytes + 1), null)).Status);

        async Task AssertUnavailable(WebApplication app, string sent)
        {
            var refused = await Post(app, CorporateNamedOwnerActivity.Route, sent, null);
            var unconfirmed = JsonSerializer.Deserialize<CorporateNamedOwnerActivity>(refused.Body, wire);
            Assert.Equal(200, refused.Status);
            Assert.Equal("unavailable", unconfirmed?.State);
            Assert.Empty(unconfirmed!.Events);
        }

        await using var replacement = WebApplication.CreateBuilder().Build();
        replacement.MapCorporateNamedAccountReview(() => true, sandbox.Open, clock);
        _ = await AccessSelection(replacement);
        await AssertUnavailable(replacement, payload);
        _ = await AccessSelection(core); // retiring the shown review does not change the durable state.
        await AssertUnavailable(core, payload);

        var current = request with { Selection = await AccessSelection(core) };
        string beforeChange = JsonSerializer.Serialize(current, wire);
        var registry = vault.ReadReviewedAccounts(owner)!;
        Assert.Equal(CorporateHumanVaultOutcome.Applied,
            vault.Revoke(owner, new(sandbox.InstallationId(), registry.Revision), first.Id, first.SessionGeneration).Outcome);
        await AssertUnavailable(core, beforeChange); // Revocation left the same display rows but retired the durable revision.

        using var substituted = new Sandbox();
        _ = InitEnrollmentVault(substituted);
        await using var reconfigured = WebApplication.CreateBuilder().Build();
        CorporateHumanInstallationBootstrap Configured() => sandbox.Open();
        Func<CorporateHumanInstallationBootstrap> pickStore = Configured;
        reconfigured.MapCorporateNamedAccountReview(() => true, () => pickStore(), clock);
        var originalStore = request with { Selection = await AccessSelection(reconfigured) };
        pickStore = substituted.Open;
        await AssertUnavailable(reconfigured, JsonSerializer.Serialize(originalStore, wire));

        await using var retiredDeployment = WebApplication.CreateBuilder().Build();
        bool corporate = true;
        retiredDeployment.MapCorporateNamedAccountReview(() => corporate, sandbox.Open, clock);
        var latest = request with { Selection = await AccessSelection(retiredDeployment) };
        corporate = false;
        Assert.Equal(403, (await Post(retiredDeployment, CorporateNamedOwnerActivity.Route,
            JsonSerializer.Serialize(latest, wire), null)).Status);
    }

    [Fact]
    public async Task Named_rename_keeps_identity_and_verifier_across_reload_and_revokes_only_that_human()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = InitEnrollmentVault(sandbox);
        const string currentName = "Fixture A";
        const string renamed = "Fixture B";
        const string siblingName = "Fixture C";
        var first = PromoteNamed(vault, sandbox, currentName);
        var sibling = EnableNamed(vault, sandbox, siblingName);
        string verifier = ReadSyntheticVerifier(sandbox, first.Id);
        await using var core = WebApplication.CreateBuilder().Build();
        core.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string firstSession = HumanReply(await SignInFromList(core, currentName)).Capability!;
        string siblingSession = HumanReply(await SignInFromList(core, siblingName)).Capability!;
        Assert.Equal("active", HumanReply(await Human(core, SessionCommand("status", firstSession))).State);
        var snapshotContext = Principal("desktop");
        var snapshot = await AccessSnapshot(core, snapshotContext);
        Assert.Equal("no-store", snapshot.Cache);
        Assert.Equal("1", snapshotContext.Response.Headers["X-PaRuX-Named-Rename"].ToString());
        using var body = JsonDocument.Parse(snapshot.Body);
        Assert.Equal(new[] { "review", "selection" }, body.RootElement.EnumerateObject().Select(p => p.Name));
        string selected = body.RootElement.GetProperty("selection").GetString()!;
        string proposed = RenameProposal(selected, currentName, renamed, "operator", enabled: true);
        var unauthorized = Principal("device:fixture");
        Assert.Equal(403, (await AccessSnapshot(core, unauthorized)).Status);
        Assert.False(unauthorized.Response.Headers.ContainsKey("X-PaRuX-Named-Rename"));
        Assert.Equal(403, (await Post(core, CorporateNamedAccountAccess.Route, proposed, Principal("device:fixture"))).Status);
        var review = await Act(core, proposed);
        Assert.Equal("ready", review.State);
        string confirm = AccessConfirm(review.Review!);
        Assert.Equal(403, (await Post(core, CorporateNamedAccountAccess.Route, confirm, Principal("web:fixture"))).Status);
        var responses = await Task.WhenAll(Act(core, confirm), Act(core, confirm));
        Assert.Single(responses, response => response.State == "applied");
        Assert.Single(responses, response => response.State is "review-changed" or "busy");
        Assert.Equal("unavailable", HumanReply(await Human(core, SessionCommand("status", firstSession))).State);
        Assert.Equal("active", HumanReply(await Human(core, SessionCommand("status", siblingSession))).State);

        var after = sandbox.Open().ReviewAccounts(owner).Accounts!;
        Assert.Equal(6, after.Revision);
        Assert.Equal(first with { DisplayName = renamed, SessionGeneration = first.SessionGeneration + 1 }, after.Accounts[first.Id]);
        Assert.Equal(sibling, after.Accounts[sibling.Id]);
        Assert.Equal(verifier, ReadSyntheticVerifier(sandbox, first.Id));
        var entry = vault.ReadOwnerAudit(owner, 10)!.Entries[0];
        Assert.Equal("RenameAccount", entry.Action.ToString());
        Assert.Equal(first.Id, entry.AccountId);

        await using var restarted = WebApplication.CreateBuilder().Build();
        restarted.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        Assert.Equal("unavailable", HumanReply(await SignInFromList(restarted, currentName)).State);
        var newSession = HumanReply(await SignInFromList(restarted, renamed));
        Assert.Equal("signed-in", newSession.State);
        var ownHistory = await OwnHistory(restarted, OwnCommand(newSession.Capability!));
        Assert.Equal("account-renamed", HistoryReply(ownHistory).Events[0].Action);
        var ownerHistory = new CorporateNamedOwnerHistoryRequest(Guid.NewGuid(), await AccessSelection(restarted), renamed, "operator", true);
        var ownerReply = await Post(restarted, CorporateNamedOwnerHistory.Route,
            JsonSerializer.Serialize(ownerHistory, new JsonSerializerOptions(JsonSerializerDefaults.Web)), owner);
        Assert.Equal(200, ownerReply.Status);
        Assert.Contains("account-renamed", ownerReply.Body);
        foreach (string value in new[] { first.Id, currentName, renamed, siblingName, verifier, newSession.Capability! })
        {
            Assert.DoesNotContain(value, ownHistory.Body);
            Assert.DoesNotContain(value, ownerReply.Body);
        }
    }

    [Fact]
    public async Task Named_rename_rejects_duplicate_and_stale_reviews_but_keeps_disabled_account_disabled()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = InitEnrollmentVault(sandbox);
        string install = sandbox.InstallationId();
        var first = vault.Enroll(owner, new(install, 0), "Fixture A", CorporateHumanRole.Viewer, "synthetic fixture credential").Account!;
        _ = vault.Enroll(owner, new(install, 1), "Fixture B", CorporateHumanRole.Operator, "synthetic sibling credential");
        var clock = new SetupClock();
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, clock);
        var duplicate = await Act(app, RenameProposal(await AccessSelection(app), "Fixture A", "fixture b"));
        Assert.Equal("review-changed", duplicate.State);
        Assert.Null(duplicate.Review);

        string stale = await AccessSelection(app);
        var proposed = await Act(app, RenameProposal(stale, "Fixture A", "Fixture C"));
        Assert.Equal("ready", proposed.State);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(install, 2), first.Id, first.SessionGeneration).Outcome);
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(proposed.Review!))).State);
        var elapsed = await Act(app, RenameProposal(await AccessSelection(app), "Fixture A", "Fixture D"));
        Assert.Equal("ready", elapsed.State);
        clock.Advance();
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(elapsed.Review!))).State);

        var fresh = await Act(app, RenameProposal(await AccessSelection(app), "Fixture A", "fixture a"));
        Assert.Equal("ready", fresh.State);
        await Assert.ThrowsAsync<IOException>(() => Post(app, CorporateNamedAccountAccess.Route,
            AccessConfirm(fresh.Review!), owner, dropReply: true));
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(fresh.Review!))).State);
        Assert.Equal("applied", (await Act(app, JsonSerializer.Serialize(new { checkReceipt = fresh.Review }))).State);
        var saved = vault.ReadReviewedAccounts(owner)!;
        Assert.Equal(4, saved.Revision);
        Assert.Equal(first with { DisplayName = "fixture a", SessionGeneration = first.SessionGeneration + 2 }, saved.Accounts[first.Id]);
        Assert.False(saved.Accounts[first.Id].Enabled);
    }

    [Fact]
    public async Task Named_rename_only_extends_the_bounded_proposal_for_two_safe_escaped_names()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = InitEnrollmentVault(sandbox);
        string old = new('漢', 80), renamed = new('字', 80);
        _ = vault.Enroll(owner, new(sandbox.InstallationId(), 0), old, CorporateHumanRole.Viewer, "synthetic fixture credential");
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        string selection = await AccessSelection(app);
        string exact = RenameProposal(selection, old, renamed);
        Assert.True(exact.Length > CorporateNamedAccountAccess.MaximumRequestBytes);
        Assert.Equal(400, (await Post(app, CorporateNamedAccountAccess.Route, exact.PadRight(2049), null)).Status);
        Assert.Equal(400, (await Post(app, CorporateNamedAccountAccess.Route,
            AccessProposal(selection, name: old).PadRight(CorporateNamedAccountAccess.MaximumRequestBytes + 1), null)).Status);
        Assert.Equal(400, (await Post(app, CorporateNamedAccountAccess.Route,
            exact.Insert(exact.Length - 1, ",\"newName\":\"duplicate\""), null)).Status);
        Assert.Equal("ready", (await Act(app, exact)).State);
        var ordinary = new CorporateNamedAccessProposal(selection, old, "viewer", false, CorporateNamedAccountAccess.Revoke, null, null);
        Assert.DoesNotContain("newName", JsonSerializer.Serialize(ordinary, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static string RenameProposal(string selection, string name, string newName, string role = "viewer", bool enabled = false) =>
        JsonSerializer.Serialize(new { selection, name, currentRole = role, currentEnabled = enabled,
            action = "rename-account", newRole = (string?)null, newEnabled = (bool?)null, newName });

    private static string AccessConfirm(string review) => JsonSerializer.Serialize(new { review });
    private static async Task<CorporateNamedAccountSetup> Act(WebApplication app, string payload) =>
        Parse(await Post(app, CorporateNamedAccountAccess.Route, payload, null));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_recovery_alone_replaces_the_verifier_and_revokes_prior_generation_without_changing_access(bool enabled)
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string installation = sandbox.InstallationId();
        const string previous = "synthetic initial fixture password";
        const string replacement = "synthetic replacement fixture password";
        var first = vault.Enroll(owner, new(installation, 0), "Exact Fixture", CorporateHumanRole.Viewer, previous).Account!;
        if (enabled)
            Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ChangeAccess(owner, new(installation, 1),
                first.Id, first.SessionGeneration, CorporateHumanRole.Operator, true).Outcome);
        var before = vault.ReadReviewedAccounts(owner)!;
        var target = before.Accounts[first.Id];
        string oldVerifier = ReadSyntheticVerifier(sandbox, first.Id);
        var builder = WebApplication.CreateBuilder();
        using var logs = new EnrollmentLogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        await using var app = builder.Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        var routeAudit = new List<string>();
        void Record(string action, string subject, string detail) => routeAudit.Add($"{action} {subject} {detail}");
        string selection = await AccessSelection(app);
        string command = RecoveryProposal(selection, enabled ? "operator" : "viewer", enabled);
        var proposal = await Post(app, CorporateNamedAccountAccess.Route, command, null, Record);
        Assert.Equal("ready", Parse(proposal).State);
        string? nonce = Parse(proposal).Review;
        Assert.True(CorporateNamedAccountSetup.IsReview(nonce));
        Assert.Equal("review-changed", (await Act(app, AccessConfirm(nonce!))).State);
        Assert.Equal(oldVerifier, ReadSyntheticVerifier(sandbox, first.Id));
        var confirmation = await Post(app, CorporateNamedAccountAccess.Route, RecoveryConfirm(nonce!, replacement), null, Record);
        Assert.Equal("applied", Parse(confirmation).State);
        Assert.Equal("review-changed", (await Act(app, RecoveryConfirm(nonce!, replacement))).State);
        var snapshot = sandbox.Open().ReviewAccounts(owner).Accounts!;
        Assert.Equal(before.Revision + 1, snapshot.Revision);
        var after = snapshot.Accounts[first.Id];
        Assert.Equal(target with { SessionGeneration = target.SessionGeneration + 1 }, after);
        string newVerifier = ReadSyntheticVerifier(sandbox, first.Id);
        Assert.NotEqual(oldVerifier, newVerifier);
        var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<CorporateHumanAccount>();
        Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success,
            hasher.VerifyHashedPassword(after, newVerifier, replacement));
        Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Failed,
            hasher.VerifyHashedPassword(after, newVerifier, previous));
        var audit = vault.ReadOwnerAudit(owner, 10)!.Entries[0];
        Assert.Equal(CorporateHumanAuditAction.ResetCredential, audit.Action);
        Assert.Equal(after.SessionGeneration, audit.SessionGeneration);
        Assert.Equal(enabled, audit.Enabled);
        string projected = (await AccessSnapshot(app)).Body;
        string privateAudit = JsonSerializer.Serialize(audit);
        Assert.NotEmpty(logs.Messages);
        Assert.Empty(routeAudit);
        foreach (string secret in new[] { previous, replacement, oldVerifier, newVerifier })
        {
            Assert.DoesNotContain(secret, proposal.Body);
            Assert.DoesNotContain(secret, confirmation.Body);
            Assert.DoesNotContain(secret, projected);
            Assert.DoesNotContain(secret, privateAudit);
            Assert.DoesNotContain(logs.Messages, message => message.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_recovery_password_cannot_authorize_change_or_revoke_and_no_invalid_password_is_replayed()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var first = vault.Enroll(owner, new(sandbox.InstallationId(), 0), "Exact Fixture",
            CorporateHumanRole.Viewer, "synthetic fixture secret").Account!;
        string before = ReadSyntheticVerifier(sandbox, first.Id);
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        foreach (bool revoke in new[] { false, true })
        {
            var unrelated = await Act(app, AccessProposal(await AccessSelection(app), revoke: revoke));
            Assert.Equal("ready", unrelated.State);
            Assert.Equal("review-changed", (await Act(app, RecoveryConfirm(unrelated.Review!))).State);
        }
        var recovery = await Act(app, RecoveryProposal(await AccessSelection(app)));
        Assert.Equal("ready", recovery.State);
        Assert.Equal("invalid-password", (await Act(app, RecoveryConfirm(recovery.Review!, "short"))).State);
        Assert.Equal("review-changed", (await Act(app, RecoveryConfirm(recovery.Review!))).State);
        Assert.Equal(before, ReadSyntheticVerifier(sandbox, first.Id));
        Assert.Single(vault.ReadOwnerAudit(owner, 10)!.Entries);
    }

    [Fact]
    public async Task Retired_recovery_and_intervening_role_change_leave_the_verifier_and_prior_audit_intact()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string install = sandbox.InstallationId();
        var account = vault.Enroll(owner, new(install, 0), "Exact Fixture",
            CorporateHumanRole.Viewer, "synthetic fixture secret").Account!;
        string before = ReadSyntheticVerifier(sandbox, account.Id);
        using var aborted = new CancellationTokenSource();
        var protector = new PausedProtection(sandbox.Protector, aborted.Cancel);
        var retired = Principal("desktop");
        retired.RequestAborted = aborted.Token;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, protector, () => true, () => "fixture-owner"));
        var stale = await Act(app, RecoveryProposal(await AccessSelection(app)));
        Assert.Equal(CorporateHumanVaultOutcome.Applied,
            vault.ChangeAccess(owner, new(install, 1), account.Id, account.SessionGeneration, CorporateHumanRole.Operator, true).Outcome);
        Assert.Equal("review-changed", (await Act(app, RecoveryConfirm(stale.Review!))).State);
        var reviewed = await Act(app, RecoveryProposal(await AccessSelection(app), "operator", true));
        Assert.Equal("ready", reviewed.State);
        Assert.Equal(403, (await Post(app, CorporateNamedAccountAccess.Route, RecoveryConfirm(reviewed.Review!), retired)).Status);
        Assert.Equal("review-changed", (await Act(app, RecoveryConfirm(reviewed.Review!))).State);
        Assert.Equal(before, ReadSyntheticVerifier(sandbox, account.Id));
        Assert.Equal(2, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);
        Assert.True(vault.ReadReviewedAccounts(owner)!.Accounts[account.Id].Enabled);
    }

    [Theory]
    [InlineData("""{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","password":null}""")]
    [InlineData("""{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","password":"fixture","password":"other"}""")]
    [InlineData("""{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","password":"fixture","id":"fixture"}""")]
    [InlineData("""{"review":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","password":"fixture","enabled":true}""")]
    public async Task Recovery_confirmation_parser_never_accepts_extra_credential_fields(string payload)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException());
        Assert.Equal(400, (await Post(app, CorporateNamedAccountAccess.Route, payload, null)).Status);
        Assert.Equal(400, (await Post(app, CorporateNamedAccountAccess.Route,
            RecoveryConfirm(new string('A', 32), new string('B', 1024)), null)).Status);
    }

    private static string RecoveryProposal(string selection, string currentRole = "viewer", bool currentEnabled = false) =>
        JsonSerializer.Serialize(new { selection, name = "Exact Fixture", currentRole, currentEnabled,
            action = CorporateNamedAccountAccess.Recover, newRole = (string?)null, newEnabled = (bool?)null });
    private static string RecoveryConfirm(string review, string password = "synthetic fixture replacement") =>
        JsonSerializer.Serialize(new { review, password });

    [Theory]
    [InlineData("web:fixture", "127.0.0.1", true)]
    [InlineData("device:fixture", "127.0.0.1", true)]
    [InlineData("apikey:fixture", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Named_sign_in_status_and_logout_require_actual_desktop_owner_marker_and_never_cache(
        string? principal, string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        foreach (string request in new[] { SignIn("Fixture"), SessionCommand("status", new string('A', 64)),
                     SessionCommand("sign-out", new string('A', 64)) })
        {
            var denied = await Human(app, request, Principal(principal, remote));
            Assert.Equal(403, denied.Status);
            Assert.Equal("no-store", denied.Cache);
            Assert.Empty(denied.Body);
        }
    }

    [Fact]
    public async Task Pre_authentication_named_route_denial_is_private_without_affecting_other_routes()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.ProtectCorporateNamedHumanSignInResponses();
        IApplicationBuilder pipeline = app;
        pipeline.Run(context => { context.Response.StatusCode = 401; return Task.CompletedTask; });
        var dispatch = pipeline.Build();
        var named = Principal(null);
        named.Request.Path = "/api/v2/corporate/named-human/sign-in/";
        await dispatch(named);
        Assert.Equal(401, named.Response.StatusCode);
        Assert.Equal("no-store", named.Response.Headers.CacheControl.ToString());
        var own = Principal(null);
        own.Request.Path = CorporateNamedHumanOwnAccess.Route;
        await dispatch(own);
        Assert.Equal(401, own.Response.StatusCode);
        Assert.Equal("no-store", own.Response.Headers.CacheControl.ToString());
        var history = Principal(null);
        history.Request.Path = CorporateNamedHumanSecurityHistory.Route;
        await dispatch(history);
        Assert.Equal(401, history.Response.StatusCode);
        Assert.Equal("no-store", history.Response.Headers.CacheControl.ToString());
        var ordinary = Principal(null);
        ordinary.Request.Path = "/api/v2/roles";
        await dispatch(ordinary);
        Assert.Equal(401, ordinary.Response.StatusCode);
        Assert.Empty(ordinary.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Named_factor_issues_one_capability_without_affecting_paired_roles_and_never_reports_identity_on_status()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var first = EnableNamed(vault, sandbox, "Exact Fixture");
        _ = EnableNamed(vault, sandbox, "Sibling Fixture");
        var deniedAccount = vault.Enroll(owner, new(sandbox.InstallationId(), 4), "Disabled Fixture",
            CorporateHumanRole.Viewer, "synthetic named account password");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, deniedAccount.Outcome);
        int before = vault.ReadOwnerAudit(owner, 10)!.Entries.Count;
        var builder = WebApplication.CreateBuilder();
        using var logs = new EnrollmentLogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        await using var app = builder.Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        var routerAudit = new List<string>();
        void Record(string action, string subject, string detail) => routerAudit.Add($"{action} {subject} {detail}");
        var absent = await SignInFromList(app, "Absent Fixture", audit: Record);
        Assert.Equal("unavailable", HumanReply(absent).State);
        Assert.Equal(absent.Body, (await SignInFromList(app, "Disabled Fixture", audit: Record)).Body);
        Assert.Equal(absent.Body, (await SignInFromList(app, "Exact Fixture", "different valid fixture password", Record)).Body);
        var accepted = await SignInFromList(app, "Exact Fixture", audit: Record);
        var active = HumanReply(accepted);
        Assert.Equal("signed-in", active.State);
        string capability = Assert.IsType<string>(active.Capability);
        Assert.True(CorporateNamedHumanSignIn.IsCapability(capability));
        var sibling = HumanReply(await SignInFromList(app, "Sibling Fixture", audit: Record));
        Assert.NotEqual(capability, sibling.Capability);
        Assert.Equal("signed-out", HumanReply(await Human(app, SessionCommand("sign-out", sibling.Capability!), audit: Record)).State);
        Assert.Equal("unavailable", HumanReply(await Human(app, SessionCommand("status", sibling.Capability!), audit: Record)).State);
        var status = await Human(app, SessionCommand("status", capability), audit: Record);
        Assert.Equal("active", HumanReply(status).State);
        Assert.Null(HumanReply(status).Capability);
        Assert.Equal("unavailable", HumanReply(await Human(app, SessionCommand("status", new string('A', 64)), audit: Record)).State);
        Assert.Equal(403, (await Human(app, SessionCommand("sign-out", capability), Principal("device:fixture"), Record)).Status);
        Assert.Equal("active", HumanReply(await Human(app, SessionCommand("status", capability), audit: Record)).State);
        var admin = await Read(app, owner);
        Assert.Equal(200, admin.Status);
        Assert.Equal(403, (await Read(app, Principal("device:fixture"))).Status);
        Assert.Equal(before, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);
        Assert.Empty(routerAudit);
        Assert.NotEmpty(logs.Messages);
        string verifier = ReadSyntheticVerifier(sandbox, first.Id);
        foreach (string privateText in new[] { capability, sibling.Capability!, "synthetic named account password",
                     "Exact Fixture", first.Id, verifier })
        {
            Assert.DoesNotContain(privateText, status.Body);
            Assert.DoesNotContain(logs.Messages, message => message.Contains(privateText, StringComparison.Ordinal));
        }
        foreach (string privateText in new[] { "synthetic named account password", "Exact Fixture", first.Id, verifier })
            Assert.DoesNotContain(privateText, accepted.Body);
        Assert.DoesNotContain(capability, admin.Body);
        Assert.DoesNotContain(verifier, admin.Body);
    }

    [Fact]
    public async Task Same_account_supersession_stale_logout_reset_restart_and_observed_profile_retirement_are_exact()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var account = EnableNamed(vault, sandbox, "Exact Fixture");
        bool corporate = true;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, sandbox.Open, mapHumanSignIn: true);
        string first = HumanReply(await SignInFromList(app, "Exact Fixture")).Capability!;
        string next = HumanReply(await SignInFromList(app, "Exact Fixture")).Capability!;
        Assert.NotEqual(first, next);
        Assert.Equal("signed-out", HumanReply(await Human(app, SessionCommand("sign-out", first))).State);
        Assert.Equal("active", HumanReply(await Human(app, SessionCommand("status", next))).State);
        await using var siblingCore = WebApplication.CreateBuilder().Build();
        siblingCore.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        Assert.Equal("unavailable", HumanReply(await Human(siblingCore, SessionCommand("status", next))).State);
        corporate = false;
        Assert.Equal(403, (await Human(app, SessionCommand("status", next))).Status);
        corporate = true;
        Assert.Equal("unavailable", HumanReply(await Human(app, SessionCommand("status", next))).State);
        var checkedIn = HumanReply(await SignInFromList(app, "Exact Fixture"));
        Assert.Equal("signed-in", checkedIn.State);
        const string replacement = "replacement named account fixture password";
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ResetCredential(owner,
            new(sandbox.InstallationId(), 2), account.Id, account.SessionGeneration, replacement).Outcome);
        Assert.Equal("unavailable", HumanReply(await Human(app, SessionCommand("status", checkedIn.Capability!))).State);
        Assert.Equal("unavailable", HumanReply(await SignInFromList(app, "Exact Fixture")).State);
        var current = HumanReply(await SignInFromList(app, "Exact Fixture", replacement));
        Assert.Equal("signed-in", current.State);
        Assert.Equal("signed-out", HumanReply(await Human(app, SessionCommand("sign-out", current.Capability!))).State);
        Assert.Equal("unavailable", HumanReply(await Human(app, SessionCommand("status", current.Capability!))).State);
    }

    [Fact]
    public async Task Capability_probe_is_no_store_typed_and_does_not_touch_the_vault_or_request_a_password()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        var probe = await HumanProbe(app, Principal("desktop"));
        Assert.Equal("named-sign-in-v1", HumanReply(probe).State);
        Assert.Null(HumanReply(probe).Capability);
        var denied = await HumanProbe(app, Principal("web:fixture"));
        Assert.Equal(403, denied.Status);
        Assert.Equal("no-store", denied.Cache);
        Assert.Empty(denied.Body);
    }

    [Fact]
    public async Task Stale_row_and_superseded_selection_cannot_sign_in_but_unrelated_mutations_do_not_revoke_an_active_human()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string installation = sandbox.InstallationId();
        var account = EnableNamed(vault, sandbox, "Exact Fixture");
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string stale = await AccessSelection(app);
        var disabled = vault.ChangeAccess(owner, new(installation, 2), account.Id, account.SessionGeneration,
            CorporateHumanRole.Viewer, false);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, disabled.Outcome);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ChangeAccess(owner, new(installation, 3), account.Id,
            disabled.Account!.SessionGeneration, CorporateHumanRole.Viewer, true).Outcome);
        Assert.Equal("unavailable", HumanReply(await Human(app, SignIn("Exact Fixture", review: stale))).State);
        string obsolete = await AccessSelection(app);
        string exact = await AccessSelection(app);
        Assert.NotEqual(obsolete, exact);
        Assert.Equal("unavailable", HumanReply(await Human(app, SignIn("Exact Fixture", review: obsolete))).State);
        var session = HumanReply(await Human(app, SignIn("Exact Fixture", review: exact)));
        Assert.Equal("signed-in", session.State);
        _ = EnableNamed(vault, sandbox, "Unrelated Fixture");
        Assert.Equal("active", HumanReply(await Human(app, SessionCommand("status", session.Capability!))).State);
    }

    private static async Task<(int Status, string Body, string Cache)> HumanProbe(WebApplication app, HttpContext context)
    {
        var route = Route(app, CorporateNamedHumanSignIn.Route);
        await using var body = new MemoryStream();
        context.Request.Path = CorporateNamedHumanSignIn.Route;
        context.Request.Method = HttpMethods.Get;
        context.SetEndpoint(route);
        context.RequestServices = app.Services;
        context.Response.Body = body;
        await route.RequestDelegate!(context);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()), context.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("""{"displayName":"Fixture","password":"synthetic fixture credential","action":"status"}""")]
    [InlineData("""{"displayName":"Fixture","password":"synthetic fixture credential","password":"duplicate"}""")]
    [InlineData("""{"displayName":"Fixture","password":"synthetic fixture credential","role":"operator"}""")]
    [InlineData("""{"action":"status","capability":"wrong","displayName":"Fixture"}""")]
    [InlineData("""{"action":"other","capability":"wrong"}""")]
    public async Task Named_transport_rejects_mixed_duplicate_or_oversized_requests_without_opening_storage(string payload)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        var malformed = await Human(app, payload);
        Assert.Equal(400, malformed.Status);
        Assert.Equal("no-store", malformed.Cache);
        Assert.Empty(malformed.Body);
        Assert.Equal(400, (await Human(app, payload.PadRight(1025))).Status);
    }

    private static CorporateHumanAccount EnableNamed(CorporateHumanAccountVault vault, Sandbox sandbox, string name)
    {
        var owner = Principal("desktop");
        long revision = vault.ReadReviewedAccounts(owner)!.Revision;
        var created = vault.Enroll(owner, new(sandbox.InstallationId(), revision), name, CorporateHumanRole.Viewer,
            "synthetic named account password");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, created.Outcome);
        var changed = vault.ChangeAccess(owner, new(sandbox.InstallationId(), revision + 1), created.Account!.Id,
            created.Account.SessionGeneration, CorporateHumanRole.Viewer, true);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, changed.Outcome);
        return changed.Account!;
    }

    private static string SignIn(string displayName, string password = "synthetic named account password",
        string? review = null) =>
        JsonSerializer.Serialize(new { selection = review ?? new string('A', 32), displayName, password });

    private static async Task<(int Status, string Body, string Cache)> SignInFromList(WebApplication app, string name,
        string password = "synthetic named account password", Action<string, string, string>? audit = null) =>
        await Human(app, SignIn(name, password, await AccessSelection(app)), audit: audit);
    private static string SessionCommand(string action, string capability) => JsonSerializer.Serialize(new { action, capability });

    private static async Task<(int Status, string Body, string Cache)> Human(WebApplication app, string payload,
        HttpContext? context = null, Action<string, string, string>? audit = null)
    {
        context ??= Principal("desktop");
        var result = await Post(app, CorporateNamedHumanSignIn.Route, payload, context, audit);
        return (result.Status, result.Body, context.Response.Headers.CacheControl.ToString());
    }

    private static CorporateNamedHumanSignIn HumanReply((int Status, string Body, string Cache) reply)
    {
        Assert.Equal(200, reply.Status);
        Assert.Equal("no-store", reply.Cache);
        using var json = JsonDocument.Parse(reply.Body);
        Assert.Equal(new[] { "state", "capability" }, json.RootElement.EnumerateObject().Select(field => field.Name));
        return JsonSerializer.Deserialize<CorporateNamedHumanSignIn>(reply.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [Fact]
    public async Task Named_viewer_and_operator_can_read_only_their_own_current_safe_access()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string installation = sandbox.InstallationId();
        var viewer = EnableNamed(vault, sandbox, "Viewer Fixture");
        var pending = EnableNamed(vault, sandbox, "Operator Fixture");
        var promoted = vault.ChangeAccess(owner, new(installation, 4), pending.Id, pending.SessionGeneration, CorporateHumanRole.Operator, true);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, promoted.Outcome);
        int auditsBefore = vault.ReadOwnerAudit(owner, 10)!.Entries.Count;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string viewerGrant = HumanReply(await SignInFromList(app, "Viewer Fixture")).Capability!;
        string operatorGrant = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;

        var viewerResult = await OwnAccess(app, OwnCommand(viewerGrant));
        var operatorResult = await OwnAccess(app, OwnCommand(operatorGrant));
        Assert.Equal(new CorporateNamedHumanOwnAccess("confirmed", "Viewer Fixture", "viewer"), OwnReply(viewerResult));
        Assert.Equal(new CorporateNamedHumanOwnAccess("confirmed", "Operator Fixture", "operator"), OwnReply(operatorResult));
        Assert.DoesNotContain("Operator Fixture", viewerResult.Body);
        Assert.DoesNotContain("Viewer Fixture", operatorResult.Body);
        Assert.Equal("unavailable", OwnReply(await OwnAccess(app, OwnCommand(new string('F', 64)))).State);
        foreach (string value in new[] { installation, viewer.Id, pending.Id, viewerGrant, operatorGrant, "generation",
                     "synthetic named account password", ReadSyntheticVerifier(sandbox, viewer.Id) })
        {
            Assert.DoesNotContain(value, viewerResult.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, operatorResult.Body, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(auditsBefore, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);
        Assert.Equal(200, (await Read(app, owner)).Status);
        Assert.Equal(403, (await Read(app, Principal("device:fixture"))).Status);

        // A later admin action invalidates only the affected named witness.
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(installation, 5), viewer.Id, viewer.SessionGeneration).Outcome);
        var revoked = OwnReply(await OwnAccess(app, OwnCommand(viewerGrant)));
        Assert.Equal("unavailable", revoked.State);
        Assert.Null(revoked.DisplayName);
        Assert.Null(revoked.Role);
        Assert.Equal("Operator Fixture", OwnReply(await OwnAccess(app, OwnCommand(operatorGrant))).DisplayName);
    }

    [Theory]
    [InlineData("web:fixture", "127.0.0.1", true)]
    [InlineData("device:fixture", "127.0.0.1", true)]
    [InlineData("apikey:fixture", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Own_access_has_no_legacy_owner_only_or_non_desktop_grant(string? actor, string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        var denied = await OwnAccess(app, OwnCommand(new string('A', 64)), Principal(actor, remote));
        Assert.Equal(403, denied.Status);
        Assert.Equal("no-store", denied.Cache);
        Assert.Empty(denied.Body);
    }

    [Fact]
    public async Task Desktop_owner_without_a_matching_named_capability_does_not_consult_the_vault()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        var response = OwnReply(await OwnAccess(app, OwnCommand(new string('F', 64)), Principal("desktop")));
        Assert.Equal(new CorporateNamedHumanOwnAccess("unavailable", null, null), response);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"capability":null}""")]
    [InlineData("""{"capability":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","name":"Other"}""")]
    [InlineData("""{"capability":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","role":"operator"}""")]
    [InlineData("""{"capability":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","capability":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}""")]
    public async Task Own_access_rejects_all_target_or_role_selectors_and_unbounded_bodies(string payload)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        var malformed = await OwnAccess(app, payload);
        Assert.Equal(400, malformed.Status);
        Assert.Equal("no-store", malformed.Cache);
        Assert.Empty(malformed.Body);
        Assert.Equal(400, (await OwnAccess(app, payload.PadRight(257))).Status);
    }

    [Fact]
    public async Task Retiring_the_exact_host_while_vault_read_is_in_flight_cannot_return_own_metadata()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        _ = EnableNamed(vault, sandbox, "Exact Fixture");
        using var cancellation = new CancellationTokenSource();
        var retired = Principal("desktop");
        retired.RequestAborted = cancellation.Token;
        bool arm = false;
        var protection = new ObserveNamedRead(sandbox.Protector, () => { if (arm) cancellation.Cancel(); });
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, protection, () => true, () => "fixture-owner"), mapHumanSignIn: true);
        string grant = HumanReply(await SignInFromList(app, "Exact Fixture")).Capability!;
        arm = true;
        var reply = await OwnAccess(app, OwnCommand(grant), retired);
        Assert.Equal(403, reply.Status);
        Assert.Empty(reply.Body);
        Assert.Equal("no-store", reply.Cache);
    }

    private sealed class ObserveNamedRead(ISecretProtector inner, Action onRead) : ISecretProtector
    {
        public string Description => inner.Description;
        public string Protect(string purpose, string plaintext) => inner.Protect(purpose, plaintext);
        public string? Unprotect(string purpose, string blob)
        {
            if (purpose.StartsWith("parux.corporate-human-accounts.v1:", StringComparison.Ordinal)) onRead();
            return inner.Unprotect(purpose, blob);
        }
    }

    private static string OwnCommand(string capability) => JsonSerializer.Serialize(new { capability });
    private static async Task<(int Status, string Body, string Cache)> OwnAccess(WebApplication app, string payload,
        HttpContext? context = null)
    {
        context ??= Principal("desktop");
        var result = await Post(app, CorporateNamedHumanOwnAccess.Route, payload, context);
        return (result.Status, result.Body, context.Response.Headers.CacheControl.ToString());
    }

    private static CorporateNamedHumanOwnAccess OwnReply((int Status, string Body, string Cache) response)
    {
        Assert.Equal(200, response.Status);
        Assert.Equal("no-store", response.Cache);
        using var json = JsonDocument.Parse(response.Body);
        Assert.Equal(new[] { "state", "displayName", "role" }, json.RootElement.EnumerateObject().Select(field => field.Name));
        var current = JsonSerializer.Deserialize<CorporateNamedHumanOwnAccess>(response.Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(current.IsDisplayable());
        return current;
    }

    [Fact]
    public async Task Operator_receives_only_own_sealed_security_events_while_viewer_and_bare_owner_do_not_read_audit()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var namedOperator = PromoteNamed(vault, sandbox, "Operator Fixture");
        var viewer = EnableNamed(vault, sandbox, "Viewer Fixture");
        string installation = sandbox.InstallationId();
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ResetCredential(owner,
            new(installation, 5), namedOperator.Id, namedOperator.SessionGeneration, "synthetic history replacement").Outcome);
        int reads = 0, auditOpens = 0;
        var protection = new ObserveNamedAuditRead(sandbox.Protector, () => auditOpens++);
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
        {
            reads++;
            return new(sandbox.Package, sandbox.Server, protection, () => true, () => "fixture-owner");
        }, mapHumanSignIn: true);
        string viewerGrant = HumanReply(await SignInFromList(app, "Viewer Fixture")).Capability!;
        string operatorGrant = HumanReply(await SignInFromList(app, "Operator Fixture", "synthetic history replacement")).Capability!;
        int before = reads;
        foreach (string cap in new[] { viewerGrant, new string('A', 64) })
        {
            var refusal = HistoryReply(await OwnHistory(app, OwnCommand(cap)));
            Assert.Equal("unavailable", refusal.State);
            Assert.Empty(refusal.Events);
        }
        Assert.Equal(before, reads); // No vault consultation/metadata for Viewer or bare owner.
        Assert.Equal(0, auditOpens);
        var reply = await OwnHistory(app, OwnCommand(operatorGrant));
        var history = HistoryReply(reply);
        Assert.Equal("reviewed", history.State);
        Assert.Equal(new[] { "credential-reset", "access-changed", "access-changed", "enrolled" }, history.Events.Select(row => row.Action));
        Assert.All(history.Events, row => Assert.Equal(TimeSpan.Zero, row.EventUtc.Offset));
        Assert.Equal(6, auditOpens); // Existing complete bounded protected window verified, not returned.
        foreach (string hidden in new[] { "Viewer Fixture", "Operator Fixture", installation, namedOperator.Id, viewer.Id,
                     viewerGrant, operatorGrant, "revision", "generation", "actor", "synthetic history replacement",
                     ReadSyntheticVerifier(sandbox, namedOperator.Id) })
            Assert.DoesNotContain(hidden, reply.Body, StringComparison.OrdinalIgnoreCase);
        var persisted = vault.ReadOwnerAudit(owner, 10)!;
        Assert.Equal(6, persisted.Entries.Count);
        Assert.Contains(persisted.Entries, entry => entry.AccountId == viewer.Id);
        Assert.DoesNotContain(persisted.Entries, entry => entry.Action == CorporateHumanAuditAction.RevokeSessions);
    }

    [Fact]
    public async Task Own_history_is_bounded_and_reports_empty_when_all_own_events_are_older_than_the_reviewed_window()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var named = PromoteNamed(vault, sandbox, "Operator Fixture");
        var other = EnableNamed(vault, sandbox, "Other Fixture");
        string installation = sandbox.InstallationId();
        long revision = 5, generation = named.SessionGeneration;
        for (int i = 0; i < 30; i++)
            Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(installation, revision++),
                named.Id, generation++).Outcome);
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string token = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        var bounded = HistoryReply(await OwnHistory(app, OwnCommand(token)));
        Assert.Equal(CorporateNamedHumanSecurityHistory.MaximumEvents, bounded.Events.Count);
        Assert.All(bounded.Events, row => Assert.Equal("sessions-revoked", row.Action));
        generation = other.SessionGeneration;
        for (int i = 0; i < 101; i++)
            Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(installation, revision++),
                other.Id, generation++).Outcome);
        var noOwnRows = HistoryReply(await OwnHistory(app, OwnCommand(token)));
        Assert.Equal("reviewed", noOwnRows.State);
        Assert.Empty(noOwnRows.Events);
        Assert.Equal(100, vault.ReadOwnerAudit(owner, 100)!.Entries.Count);
    }

    [Fact]
    public async Task Demoted_or_revoked_operators_never_open_the_audit_window_via_old_capability()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var named = PromoteNamed(vault, sandbox, "Operator Fixture");
        int auditOpens = 0;
        var protection = new ObserveNamedAuditRead(sandbox.Protector, () => auditOpens++);
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () =>
            new(sandbox.Package, sandbox.Server, protection, () => true, () => "fixture-owner"), mapHumanSignIn: true);
        string old = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ChangeAccess(owner, new(sandbox.InstallationId(), 3),
            named.Id, named.SessionGeneration, CorporateHumanRole.Viewer, true).Outcome);
        Assert.Equal("unavailable", HistoryReply(await OwnHistory(app, OwnCommand(old))).State);
        Assert.Equal(0, auditOpens);
        var current = vault.ReadReviewedAccounts(owner)!.Accounts[named.Id];
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ChangeAccess(owner, new(sandbox.InstallationId(), 4),
            named.Id, current.SessionGeneration, CorporateHumanRole.Operator, true).Outcome);
        Assert.Equal("unavailable", HistoryReply(await OwnHistory(app, OwnCommand(old))).State);
        string renewed = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        current = vault.ReadReviewedAccounts(owner)!.Accounts[named.Id];
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(sandbox.InstallationId(), 5),
            named.Id, current.SessionGeneration).Outcome);
        Assert.Equal("unavailable", HistoryReply(await OwnHistory(app, OwnCommand(renewed))).State);
        Assert.Equal(0, auditOpens);
    }

    [Fact]
    public async Task Corrupt_protected_audit_does_not_return_partial_events_or_alter_owner_error()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        _ = PromoteNamed(vault, sandbox, "Operator Fixture");
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string token = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = sandbox.Database, Pooling = false }.ConnectionString))
        {
            db.Open();
            using var update = db.CreateCommand();
            update.CommandText = "UPDATE owner_audit SET payload = $payload WHERE revision=2";
            update.Parameters.AddWithValue("$payload", "synthetic invalid sealed audit payload");
            Assert.Equal(1, update.ExecuteNonQuery());
        }
        var unavailable = HistoryReply(await OwnHistory(app, OwnCommand(token)));
        Assert.Equal("unavailable", unavailable.State);
        Assert.Empty(unavailable.Events);
        Assert.Null(vault.ReadOwnerAudit(owner, 10));
        Assert.Equal("active", HumanReply(await Human(app, SessionCommand("status", token))).State);
    }

    [Theory]
    [InlineData("web:fixture", "127.0.0.1", true)]
    [InlineData("device:fixture", "127.0.0.1", true)]
    [InlineData("apikey:fixture", "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Own_history_requires_owner_transport_and_never_uses_ordinary_lanes(string principal, string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        var denied = await OwnHistory(app, OwnCommand(new string('F', 64)), Principal(principal, remote));
        Assert.Equal(403, denied.Status);
        Assert.Empty(denied.Body);
        Assert.Equal("no-store", denied.Cache);
    }

    [Fact]
    public async Task Own_history_rejects_account_actor_role_or_range_selectors()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        string capability = new string('A', 64);
        foreach (var untrusted in new[] { JsonSerializer.Serialize(new { capability, actor = "owner" }),
                     JsonSerializer.Serialize(new { capability, role = "operator" }),
                     JsonSerializer.Serialize(new { capability, account = "Other Fixture" }),
                     JsonSerializer.Serialize(new { capability, limit = 100 }), OwnCommand(capability).PadRight(257) })
        {
            var response = await OwnHistory(app, untrusted);
            Assert.Equal(400, response.Status);
            Assert.Empty(response.Body);
            Assert.Equal("no-store", response.Cache);
        }
    }

    private sealed class ObserveNamedAuditRead(ISecretProtector inner, Action onRead) : ISecretProtector
    {
        public string Description => inner.Description;
        public string Protect(string purpose, string plaintext) => inner.Protect(purpose, plaintext);
        public string? Unprotect(string purpose, string blob)
        {
            if (purpose.Contains(":audit:", StringComparison.Ordinal)) onRead();
            return inner.Unprotect(purpose, blob);
        }
    }

    private static CorporateHumanAccount PromoteNamed(CorporateHumanAccountVault vault, Sandbox sandbox, string name)
    {
        var named = EnableNamed(vault, sandbox, name);
        var owner = Principal("desktop");
        long revision = vault.ReadReviewedAccounts(owner)!.Revision;
        var promoted = vault.ChangeAccess(owner, new(sandbox.InstallationId(), revision), named.Id,
            named.SessionGeneration, CorporateHumanRole.Operator, true);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, promoted.Outcome);
        return promoted.Account!;
    }

    private static async Task<(int Status, string Body, string Cache)> OwnHistory(WebApplication app, string payload,
        HttpContext? context = null)
    {
        context ??= Principal("desktop");
        var result = await Post(app, CorporateNamedHumanSecurityHistory.Route, payload, context);
        return (result.Status, result.Body, context.Response.Headers.CacheControl.ToString());
    }

    private static CorporateNamedHumanSecurityHistory HistoryReply((int Status, string Body, string Cache) reply)
    {
        Assert.Equal(200, reply.Status);
        Assert.Equal("no-store", reply.Cache);
        using var json = JsonDocument.Parse(reply.Body);
        Assert.Equal(new[] { "state", "events" }, json.RootElement.EnumerateObject().Select(field => field.Name));
        foreach (var item in json.RootElement.GetProperty("events").EnumerateArray())
            Assert.Equal(new[] { "action", "eventUtc" }, item.EnumerateObject().Select(field => field.Name));
        var history = JsonSerializer.Deserialize<CorporateNamedHumanSecurityHistory>(reply.Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(history.IsDisplayable());
        return history;
    }

    [Theory]
    [InlineData("ordinary", "present", 2)]
    [InlineData("no-marker", "missing", 1)]
    [InlineData("no-model", "missing", 2)]
    [InlineData("empty-marker", "incomplete", 1)]
    [InlineData("long-marker", "incomplete", 1)]
    [InlineData("invalid-encoding", "incomplete", 1)]
    [InlineData("marker-name", "incomplete", 1)]
    [InlineData("too-small", "incomplete", 2)]
    [InlineData("other-magic", "incomplete", 2)]
    [InlineData("marker-links", "unconfirmed", 1)]
    [InlineData("model-links", "unconfirmed", 2)]
    [InlineData("marker-changed", "unconfirmed", 2)]
    [InlineData("model-changed", "unconfirmed", 2)]
    public void Offline_chat_observation_uses_only_the_held_marker_and_one_bounded_exact_leaf(
        string variant, string expected, int expectedOpens)
    {
        const string leaf = "fixture-starter_Q4.gguf";
        byte[] markerBytes = variant switch
        {
            "empty-marker" => [],
            "long-marker" => new byte[4097],
            "invalid-encoding" => [0xC0, 0x80],
            "marker-name" => System.Text.Encoding.UTF8.GetBytes("folder/fixture-starter.gguf"),
            _ => [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(leaf + "\r\n")]
        };
        byte[] modelBytes = new byte[variant == "too-small" ? 16 : 65536];
        (variant == "other-magic" ? "NONE"u8 : "GGUF"u8).CopyTo(modelBytes);
        using var marker = new MemoryStream(markerBytes);
        using var model = new MemoryStream(modelBytes);
        int markerChecks = 0, modelChecks = 0, opens = 0;
        var result = LocalDepthPackStorage.ObserveHeldCorporateOfflineChatStarter(path =>
        {
            ++opens;
            if (opens == 1)
            {
                Assert.Equal(".corporate-default-model", path);
                return variant == "no-marker" ? null : new(marker,
                    () => ++markerChecks > 0 && variant != "marker-links"
                        && (variant != "marker-changed" || markerChecks < 3));
            }
            Assert.Equal(leaf, path);
            return variant == "no-model" ? null : new(model,
                () => ++modelChecks > 0 && variant != "model-links"
                    && (variant != "model-changed" || modelChecks < 2));
        }, default);
        Assert.Equal(expected, result);
        Assert.Equal(expectedOpens, opens);
        Assert.InRange(model.Position, 0, 4);
        if (variant is "marker-links" or "model-links")
            Assert.Equal(0, model.Position);
    }

    [Fact]
    public async Task Offline_chat_check_is_separate_from_MiniLM_and_exact_only_after_named_confirmation()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var named = PromoteNamed(vault, sandbox, "Operator Fixture");
        _ = EnableNamed(vault, sandbox, "Viewer Fixture");
        int observed = 0;
        bool revoke = false;
        string root = Path.GetDirectoryName(sandbox.Server)!;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true,
            observeEmbedding: (_, _) => throw new InvalidOperationException("The legacy operation was not reviewed."),
            observeChatStarter: (approvedRoot, token) =>
            {
                Assert.Equal(root, approvedRoot);
                Assert.False(token.IsCancellationRequested);
                observed++;
                if (revoke)
                    Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner,
                        new(sandbox.InstallationId(), vault.ReadReviewedAccounts(owner)!.Revision),
                        named.Id, named.SessionGeneration).Outcome);
                return CorporateNamedEmbeddingAssetCheck.Present;
            });
        string viewerGrant = HumanReply(await SignInFromList(app, "Viewer Fixture")).Capability!;
        string operatorGrant = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        Assert.Equal(403, (await Starter(EmbeddingRequest(operatorGrant), Principal("device:test"))).Status);
        Assert.Equal(403, (await Starter(EmbeddingRequest(operatorGrant), Principal("web:test"))).Status);
        Assert.Equal("unavailable", EmbeddingReply(await Starter(EmbeddingRequest(viewerGrant))).State);
        Assert.Equal("unavailable", EmbeddingReply(await Starter(EmbeddingRequest(new string('F', 64)))).State);
        Assert.Equal(400, (await Starter(EmbeddingRequest(operatorGrant).Insert(1, "\"file\":\"ignored\","))).Status);
        Assert.True(CorporateNamedHumanSignIn.IsPrivateRoute(CorporateNamedEmbeddingAssetCheck.ChatStarterRoute));
        var mini = EmbeddingReply(await Embedding(app, EmbeddingRequest(operatorGrant)));
        var reviewed = EmbeddingReply(await Starter(EmbeddingRequest(operatorGrant)));
        Assert.Equal("ready", reviewed.State);
        Assert.Equal("review-changed", EmbeddingReply(await Starter(EmbeddingRequest(operatorGrant, mini.Review))).State);
        Assert.Equal("review-changed", EmbeddingReply(await Embedding(app, EmbeddingRequest(operatorGrant, reviewed.Review))).State);
        Assert.Equal(0, observed);
        var receipt = await Starter(EmbeddingRequest(operatorGrant, reviewed.Review));
        Assert.Equal("present", EmbeddingReply(receipt).State);
        Assert.DoesNotContain("Fixture", receipt.Body);
        Assert.DoesNotContain(operatorGrant, receipt.Body);
        Assert.DoesNotContain(root, receipt.Body);
        Assert.Equal("review-changed", EmbeddingReply(await Starter(EmbeddingRequest(operatorGrant, reviewed.Review))).State);
        Assert.Equal(1, observed);
        var again = EmbeddingReply(await Starter(EmbeddingRequest(operatorGrant)));
        revoke = true;
        Assert.Equal("unavailable", EmbeddingReply(await Starter(EmbeddingRequest(operatorGrant, again.Review))).State);
        Assert.Equal(2, observed);
        Assert.Equal("unavailable", HumanReply(await Human(app, SessionCommand("status", operatorGrant))).State);

        async Task<(int Status, string Body, string Cache)> Starter(string payload, HttpContext? ctx = null)
        {
            ctx ??= Principal("desktop");
            var result = await Post(app, CorporateNamedEmbeddingAssetCheck.ChatStarterRoute, payload, ctx);
            return (result.Status, result.Body, ctx.Response.Headers.CacheControl.ToString());
        }
    }

    [Fact]
    public async Task Named_operator_checks_are_durable_and_visible_only_in_the_exact_own_security_history()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var first = PromoteNamed(vault, sandbox, "Operator Fixture");
        _ = PromoteNamed(vault, sandbox, "Other Operator");
        _ = EnableNamed(vault, sandbox, "Viewer Fixture");
        var initial = vault.ReadOwnerAudit(owner, 10)!;
        long revision = vault.ReadReviewedAccounts(owner)!.Revision;
        WebApplication Open() {
            var app = WebApplication.CreateBuilder().Build();
            app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true,
                observeEmbedding: (_, _) => "present", observeChatStarter: (_, _) => "missing");
            return app;
        }

        string firstGrant;
        await using (var app = Open())
        {
            firstGrant = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
            var otherGrant = HumanReply(await SignInFromList(app, "Other Operator")).Capability!;
            var viewerGrant = HumanReply(await SignInFromList(app, "Viewer Fixture")).Capability!;
            var shown = EmbeddingReply(await Embedding(app, EmbeddingRequest(firstGrant)));
            Assert.Equal("ready", shown.State);
            Assert.Equal("unavailable", EmbeddingReply(await Embedding(app, EmbeddingRequest(viewerGrant, shown.Review))).State);
            Assert.Equal("review-changed", EmbeddingReply(await Embedding(app, EmbeddingRequest(otherGrant, shown.Review))).State);
            Assert.Equal("present", EmbeddingReply(await Embedding(app, EmbeddingRequest(firstGrant, shown.Review))).State);
            Assert.Equal("review-changed", EmbeddingReply(await Embedding(app, EmbeddingRequest(firstGrant, shown.Review))).State);
            var starterShown = EmbeddingReply(await Starter(app, EmbeddingRequest(firstGrant)));
            Assert.Equal("ready", starterShown.State);
            Assert.Equal("missing", EmbeddingReply(await Starter(app, EmbeddingRequest(firstGrant, starterShown.Review))).State);
        }

        Assert.Equal(initial.Entries, vault.ReadOwnerAudit(owner, 10)!.Entries);
        Assert.Equal(revision, vault.ReadReviewedAccounts(owner)!.Revision);

        await using var reopened = Open();
        var signedIn = HumanReply(await SignInFromList(reopened, "Operator Fixture")).Capability!;
        var other = HumanReply(await SignInFromList(reopened, "Other Operator")).Capability!;
        const string header = "X-PaRuX-Named-History-Offline-Checks";
        var exact = Principal("desktop");
        exact.Request.Headers[header] = "1";
        var history = HistoryReply(await OwnHistory(reopened, OwnCommand(signedIn), exact));
        var legacy = HistoryReply(await OwnHistory(reopened, OwnCommand(signedIn)));
        Assert.DoesNotContain(legacy.Events, row => row.Action.StartsWith("offline-", StringComparison.Ordinal));
        Assert.Equal(new[] { "offline-chat-starter-checked", "offline-minilm-checked" },
            history.Events.Where(row => row.Action.StartsWith("offline-", StringComparison.Ordinal))
                .Select(row => row.Action));
        var malformed = Principal("desktop");
        malformed.Request.Headers[header] = new Microsoft.Extensions.Primitives.StringValues(["1", "1"]);
        Assert.Equal(400, (await OwnHistory(reopened, OwnCommand(signedIn), malformed)).Status);
        var otherRequest = Principal("desktop");
        otherRequest.Request.Headers[header] = "1";
        Assert.DoesNotContain(HistoryReply(await OwnHistory(reopened, OwnCommand(other), otherRequest)).Events,
            row => row.Action.StartsWith("offline-", StringComparison.Ordinal));
        var wire = JsonSerializer.Serialize(history);
        Assert.DoesNotContain(first.Id, wire);
        Assert.DoesNotContain("Operator Fixture", wire);
        Assert.DoesNotContain("missing", wire);
        Assert.DoesNotContain(firstGrant, wire);

        async Task<(int Status, string Body, string Cache)> Starter(WebApplication app, string data)
        {
            var ctx = Principal("desktop");
            var result = await Post(app, CorporateNamedEmbeddingAssetCheck.ChatStarterRoute, data, ctx);
            return (result.Status, result.Body, ctx.Response.Headers.CacheControl.ToString());
        }
    }

    [Theory]
    [InlineData("sign-out")]
    [InlineData("superseded")]
    [InlineData("revoked")]
    [InlineData("other-vault")]
    [InlineData("append-failed")]
    public async Task Named_operation_cannot_report_or_attribute_uncommitted_observation(string interruption)
    {
        using var sandbox = new Sandbox();
        using var alternate = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var named = PromoteNamed(vault, sandbox, "Operator Fixture");
        bool replacement = false;
        int reads = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => replacement ? alternate.Open() : sandbox.Open(),
            mapHumanSignIn: true, observeEmbedding: (_, _) =>
            {
                if (Interlocked.Increment(ref reads) == 1) return "present"; // Provision the ledger through its real entry point.
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                return "present";
            });

        string exact = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        var seed = EmbeddingReply(await Embedding(app, EmbeddingRequest(exact)));
        Assert.Equal("present", EmbeddingReply(await Embedding(app, EmbeddingRequest(exact, seed.Review))).State);
        var reviewed = EmbeddingReply(await Embedding(app, EmbeddingRequest(exact)));
        var pending = Task.Run(() => Embedding(app, EmbeddingRequest(exact, reviewed.Review)));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            switch (interruption)
            {
                case "sign-out":
                    Assert.Equal("signed-out", HumanReply(await Human(app, SessionCommand("sign-out", exact))).State);
                    break;
                case "superseded":
                    Assert.NotEqual(exact, HumanReply(await SignInFromList(app, "Operator Fixture")).Capability);
                    break;
                case "revoked":
                    Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner,
                        new(sandbox.InstallationId(), vault.ReadReviewedAccounts(owner)!.Revision),
                        named.Id, named.SessionGeneration).Outcome);
                    break;
                case "other-vault":
                    replacement = true;
                    break;
                case "append-failed":
                    using (var db = new Microsoft.Data.Sqlite.SqliteConnection(
                        new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = sandbox.Database, Pooling = false }.ConnectionString))
                    {
                        db.Open();
                        using var command = db.CreateCommand();
                        command.CommandText = """
                            CREATE TRIGGER synthetic_refuse_operation BEFORE INSERT ON named_operator_audit
                            BEGIN SELECT RAISE(ABORT, 'fixture refuses append'); END;
                            """;
                        command.ExecuteNonQuery();
                    }
                    break;
            }
        }
        finally { release.Set(); }
        Assert.Equal("unavailable", EmbeddingReply(await pending).State);
        replacement = false;
        if (interruption == "append-failed")
            Assert.Equal("active", HumanReply(await Human(app, SessionCommand("status", exact))).State);
        await using var reopened = WebApplication.CreateBuilder().Build();
        reopened.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true);
        string current = HumanReply(await SignInFromList(reopened, "Operator Fixture")).Capability!;
        var request = Principal("desktop");
        request.Request.Headers["X-PaRuX-Named-History-Offline-Checks"] = "1";
        var history = HistoryReply(await OwnHistory(reopened, OwnCommand(current), request));
        Assert.Single(history.Events, row => row.Action == "offline-minilm-checked");
    }

    [Theory]
    [InlineData(-1, "missing")]
    [InlineData(12, "incomplete")]
    [InlineData(100000, "present")]
    public async Task Named_operator_confirmation_checks_the_one_bound_file_length_without_mutation(long length, string expectedState)
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        _ = PromoteNamed(vault, sandbox, "Operator Fixture");
        _ = EnableNamed(vault, sandbox, "Viewer Fixture");
        string root = Path.GetDirectoryName(sandbox.Server)!;
        string folder = Path.Combine(root, "ai-runtimes", "embeddings");
        string namedFile = Path.Combine(folder, "model.onnx");
        Directory.CreateDirectory(folder);
        if (length >= 0)
        {
            using var fixture = File.Open(namedFile, FileMode.CreateNew);
            fixture.SetLength(length);
        }
        int observed = 0;
        var observer = (string approvedRoot, CancellationToken ct) =>
        {
            Assert.Equal(root, approvedRoot);
            Assert.False(ct.IsCancellationRequested);
            observed++;
            try
            {
                using var fixture = new FileStream(namedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                return CorporateNamedEmbeddingAssetCheck.ClassifyLength(fixture.Length);
            }
            catch (FileNotFoundException) { return CorporateNamedEmbeddingAssetCheck.Missing; }
        };
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true, observeEmbedding: observer);
        string viewerGrant = HumanReply(await SignInFromList(app, "Viewer Fixture")).Capability!;
        string operatorGrant = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        Assert.Equal("unavailable", EmbeddingReply(await Embedding(app, EmbeddingRequest(viewerGrant))).State);
        Assert.Equal("unavailable", EmbeddingReply(await Embedding(app, EmbeddingRequest(new string('F', 64)))).State);
        var reviewed = EmbeddingReply(await Embedding(app, EmbeddingRequest(operatorGrant)));
        Assert.Equal("ready", reviewed.State);
        Assert.True(CorporateNamedAccountSetup.IsReview(reviewed.Review));
        Assert.Equal(0, observed);
        var result = await Embedding(app, EmbeddingRequest(operatorGrant, reviewed.Review));
        Assert.Equal(expectedState, EmbeddingReply(result).State);
        Assert.DoesNotContain(root, result.Body);
        Assert.DoesNotContain("model.onnx", result.Body);
        Assert.DoesNotContain("Fixture", result.Body);
        Assert.DoesNotContain(operatorGrant, result.Body);
        Assert.Equal("review-changed", EmbeddingReply(await Embedding(app,
            EmbeddingRequest(operatorGrant, reviewed.Review))).State);
        Assert.Equal(1, observed);
        if (length < 0) Assert.False(File.Exists(namedFile));
        else Assert.Equal(length, new FileInfo(namedFile).Length);
        Assert.Equal(5, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fixed_file_observation_cannot_revalidate_an_exact_session_revoked_after_the_probe(bool signOut)
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var named = PromoteNamed(vault, sandbox, "Operator Fixture");
        _ = PromoteNamed(vault, sandbox, "Other Operator");
        int probes = 0;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true,
            observeEmbedding: (_, _) => { probes++; return "present"; });

        string exact = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        string sibling = HumanReply(await SignInFromList(app, "Other Operator")).Capability!;
        var reviewed = EmbeddingReply(await Embedding(app, EmbeddingRequest(exact)));
        Assert.Equal("present", EmbeddingReply(await Embedding(app, EmbeddingRequest(exact, reviewed.Review))).State);
        Assert.Equal(1, probes);
        Assert.Equal("active", HumanReply(await Human(app, SessionCommand("status", exact))).State);

        if (signOut)
            Assert.Equal("signed-out", HumanReply(await Human(app, SessionCommand("sign-out", exact))).State);
        else
            Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(sandbox.InstallationId(), 6),
                named.Id, named.SessionGeneration).Outcome);

        var retired = HumanReply(await Human(app, SessionCommand("status", exact)));
        Assert.Equal("unavailable", retired.State);
        Assert.Null(retired.Capability);
        Assert.Equal("active", HumanReply(await Human(app, SessionCommand("status", sibling))).State);
        Assert.Equal(1, probes); // Status never re-reads or claims anything about the fixed file.
    }

    [Fact]
    public async Task A_review_cannot_transfer_to_a_sibling_or_supersede_a_revoked_named_operator()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        var first = PromoteNamed(vault, sandbox, "First Operator");
        _ = PromoteNamed(vault, sandbox, "Other Operator");
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true,
            observeEmbedding: (_, _) => throw new InvalidOperationException("No fixed asset probe was authorized."));
        string original = HumanReply(await SignInFromList(app, "First Operator")).Capability!;
        string sibling = HumanReply(await SignInFromList(app, "Other Operator")).Capability!;
        var reviewed = EmbeddingReply(await Embedding(app, EmbeddingRequest(original)));
        Assert.Equal("review-changed", EmbeddingReply(await Embedding(app, EmbeddingRequest(sibling, reviewed.Review))).State);
        string superseding = HumanReply(await SignInFromList(app, "First Operator")).Capability!;
        Assert.Equal("review-changed", EmbeddingReply(await Embedding(app, EmbeddingRequest(superseding, reviewed.Review))).State);
        var seeNext = EmbeddingReply(await Embedding(app, EmbeddingRequest(superseding)));
        Assert.Equal("ready", seeNext.State);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(sandbox.InstallationId(), 6),
            first.Id, first.SessionGeneration).Outcome);
        Assert.Equal("unavailable", EmbeddingReply(await Embedding(app, EmbeddingRequest(superseding, seeNext.Review))).State);
    }

    [Fact]
    public async Task A_cancelled_fixed_file_check_holds_no_overlap_until_its_underlying_operation_returns()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        _ = PromoteNamed(vault, sandbox, "Operator Fixture");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        int reads = 0;
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, mapHumanSignIn: true, observeEmbedding: (_, token) =>
        {
            Interlocked.Increment(ref reads);
            Assert.True(token.CanBeCanceled);
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            token.ThrowIfCancellationRequested();
            return "present";
        });
        string capability = HumanReply(await SignInFromList(app, "Operator Fixture")).Capability!;
        var review = EmbeddingReply(await Embedding(app, EmbeddingRequest(capability)));
        var aborting = Principal("desktop");
        aborting.RequestAborted = cancellation.Token;
        var pending = Task.Run(() => Embedding(app, EmbeddingRequest(capability, review.Review), aborting));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            cancellation.Cancel();
            Assert.Equal("busy", EmbeddingReply(await Embedding(app, EmbeddingRequest(capability))).State);
            Assert.Equal("busy", EmbeddingReply(await Embedding(app, EmbeddingRequest(capability, review.Review))).State);
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally { release.Set(); }
        var cancelled = await pending;
        Assert.Equal(403, cancelled.Status);
        Assert.Empty(cancelled.Body);
        Assert.Equal("review-changed", EmbeddingReply(await Embedding(app, EmbeddingRequest(capability, review.Review))).State);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Fixed_embedding_check_refuses_path_like_or_runtime_operands_and_does_not_certify_an_unsupported_platform()
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, () => throw new InvalidOperationException(), mapHumanSignIn: true);
        string capability = new string('A', 64);
        foreach (var untrusted in new[] { JsonSerializer.Serialize(new { capability, review = (string?)null, path = "fixture" }),
                     JsonSerializer.Serialize(new { capability, review = (string?)null, model = "fixture" }),
                     JsonSerializer.Serialize(new { capability, review = (string?)null, start = true }),
                     EmbeddingRequest(capability).PadRight(257) })
        {
            var refusal = await Embedding(app, untrusted);
            Assert.Equal(400, refusal.Status);
            Assert.Empty(refusal.Body);
            Assert.Equal("no-store", refusal.Cache);
        }
        if (!OperatingSystem.IsWindows())
            Assert.Equal("unconfirmed", LocalDepthPackStorage.ObserveCorporateMiniLmFile(
                Path.Combine(Path.GetTempPath(), "fixture-donotopen"), default));
    }

    private static string EmbeddingRequest(string capability, string? review = null) =>
        JsonSerializer.Serialize(new { capability, review });

    private static async Task<(int Status, string Body, string Cache)> Embedding(WebApplication app, string payload,
        HttpContext? context = null)
    {
        context ??= Principal("desktop");
        var result = await Post(app, CorporateNamedEmbeddingAssetCheck.Route, payload, context);
        return (result.Status, result.Body, context.Response.Headers.CacheControl.ToString());
    }

    private static CorporateNamedEmbeddingAssetCheck EmbeddingReply((int Status, string Body, string Cache) reply)
    {
        Assert.Equal(200, reply.Status);
        Assert.Equal("no-store", reply.Cache);
        using var json = JsonDocument.Parse(reply.Body);
        Assert.Equal(new[] { "state", "review" }, json.RootElement.EnumerateObject().Select(field => field.Name));
        return JsonSerializer.Deserialize<CorporateNamedEmbeddingAssetCheck>(reply.Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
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

    [Theory]
    [InlineData("browser", "127.0.0.1", true)]
    [InlineData("paired", "127.0.0.1", true)]
    [InlineData("api-key", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public async Task Named_owner_history_denial_does_not_consult_the_local_store(string? principal, string remote, bool corporate)
    {
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => corporate,
            () => throw new InvalidOperationException("The private vault was consulted without owner authority."));
        var response = await Post(app, CorporateNamedOwnerHistory.Route, "{}", Principal(principal, remote));
        Assert.Equal(403, response.Status);
        Assert.Empty(response.Body);
    }

    [Fact]
    public async Task Exact_row_owner_history_observes_only_verified_durable_changes_in_its_window()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string installation = sandbox.InstallationId();
        var alpha = Assert.IsType<CorporateHumanAccount>(vault.Enroll(owner, new(installation, 0), "Alpha Fixture",
            CorporateHumanRole.Viewer, "inert alpha passphrase").Account);
        var beta = Assert.IsType<CorporateHumanAccount>(vault.Enroll(owner, new(installation, 1), "Beta Fixture",
            CorporateHumanRole.Operator, "inert beta passphrase").Account);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.ChangeAccess(owner, new(installation, 2), alpha.Id,
            alpha.SessionGeneration, CorporateHumanRole.Operator, true).Outcome);

        await using var app = WebApplication.CreateBuilder().Build();
        var clock = new SetupClock();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open, clock);
        var request = new CorporateNamedOwnerHistoryRequest(Guid.NewGuid(), await AccessSelection(app),
            "Alpha Fixture", "operator", true);
        var revisionsBefore = vault.ReadOwnerAudit(owner, 25)!.ThroughRevision;
        var (reply, wire) = await Call(request);
        Assert.True(reply.IsDisplayable(request.RequestId));
        Assert.Equal("reviewed", reply.State);
        Assert.Collection(reply.Events,
            row => { Assert.Equal("access-changed", row.Event.Action); Assert.Equal("operator", row.SavedRole); Assert.True(row.SavedEnabled); },
            row => { Assert.Equal("enrolled", row.Event.Action); Assert.Equal("viewer", row.SavedRole); Assert.False(row.SavedEnabled); });
        Assert.Equal(revisionsBefore, vault.ReadOwnerAudit(owner, 25)!.ThroughRevision);
        foreach (var privateValue in new[] { alpha.Id, beta.Id, installation, request.Selection, sandbox.Server,
            "Alpha Fixture", "Beta Fixture", "sessionGeneration", "revision", "verifier", "inert alpha passphrase" })
            Assert.DoesNotContain(privateValue, wire, StringComparison.OrdinalIgnoreCase);
        var wrong = await Call(request with { DisplayName = "alpha fixture" });
        Assert.Equal("unavailable", wrong.Result.State);
        Assert.Empty(wrong.Result.Events);
        Assert.Equal("unavailable", (await Call(request with { SavedRole = "viewer" })).Result.State);
        Assert.Equal("unavailable", (await Call(request with { SavedEnabled = false })).Result.State);

        var routeAudit = new List<string>();
        var context = Principal("desktop");
        var malformed = await Post(app, CorporateNamedOwnerHistory.Route, "{\"selection\":\"alias\"}".PadRight(CorporateNamedOwnerHistory.MaximumRequestBytes + 1), context,
            (action, subject, detail) => routeAudit.Add($"{action} {subject} {detail}"));
        Assert.Equal(400, malformed.Status);
        Assert.Empty(routeAudit);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());

        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Revoke(owner, new(installation, 3), alpha.Id,
            alpha.SessionGeneration + 1).Outcome);
        Assert.Equal("unavailable", (await Call(request)).Result.State);
        var refreshed = request with { Selection = await AccessSelection(app), RequestId = Guid.NewGuid() };
        Assert.Equal("sessions-revoked", (await Call(refreshed)).Result.Events[0].Event.Action);
        Assert.Equal("unavailable", (await Call(request)).Result.State);
        clock.Advance();
        Assert.Equal("unavailable", (await Call(refreshed)).Result.State);

        async Task<(CorporateNamedOwnerHistory Result, string Wire)> Call(CorporateNamedOwnerHistoryRequest command)
        {
            var ownerContext = Principal("desktop");
            var payload = JsonSerializer.Serialize(command, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var response = await Post(app, CorporateNamedOwnerHistory.Route, payload, ownerContext);
            Assert.Equal(200, response.Status);
            Assert.Equal("no-store", ownerContext.Response.Headers.CacheControl.ToString());
            return (JsonSerializer.Deserialize<CorporateNamedOwnerHistory>(response.Body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!, response.Body);
        }
    }

    [Fact]
    public async Task Maximum_safe_escaped_display_name_fits_bounded_owner_history_request()
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        string name = new('字', 80);
        Assert.True(CorporateNamedAccountReview.IsDisplayNameSafe(name));
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Enroll(owner, new(sandbox.InstallationId(), 0),
            name, CorporateHumanRole.Viewer, "inert synthetic passphrase").Outcome);
        await using var app = WebApplication.CreateBuilder().Build();
        app.MapCorporateNamedAccountReview(() => true, sandbox.Open);
        var request = new CorporateNamedOwnerHistoryRequest(Guid.NewGuid(), await AccessSelection(app), name, "viewer", false);
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string payload = JsonSerializer.Serialize(request, wire);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(payload), 513, CorporateNamedOwnerHistory.MaximumRequestBytes);
        var reply = await Post(app, CorporateNamedOwnerHistory.Route, payload, owner);
        Assert.Equal(200, reply.Status);
        Assert.Equal("reviewed", JsonSerializer.Deserialize<CorporateNamedOwnerHistory>(reply.Body, wire)!.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Named_owner_history_never_returns_a_receipt_after_expiry_or_owner_retirement_mid_read(bool expire)
    {
        using var sandbox = new Sandbox();
        var vault = InitEnrollmentVault(sandbox);
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Enroll(owner, new(sandbox.InstallationId(), 0),
            "Audit Fixture", CorporateHumanRole.Viewer, "inert synthetic passphrase").Outcome);
        await using var app = WebApplication.CreateBuilder().Build();
        bool corporate = true;
        var clock = new SetupClock();
        int opened = 0;
        var protection = new ObserveNamedAuditRead(sandbox.Protector, () =>
        {
            opened++;
            if (expire) clock.Advance();
            else corporate = false;
        });
        app.MapCorporateNamedAccountReview(() => corporate, () =>
            new(sandbox.Package, sandbox.Server, protection, () => corporate, () => "fixture-owner"), clock);
        var request = new CorporateNamedOwnerHistoryRequest(Guid.NewGuid(), await AccessSelection(app),
            "Audit Fixture", "viewer", false);
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var reply = await Post(app, CorporateNamedOwnerHistory.Route, JsonSerializer.Serialize(request, wire), owner);
        Assert.Equal(1, opened);
        if (!expire)
        {
            Assert.Equal(403, reply.Status);
            Assert.Empty(reply.Body);
        }
        else
        {
            Assert.Equal(200, reply.Status);
            var outcome = JsonSerializer.Deserialize<CorporateNamedOwnerHistory>(reply.Body, wire)!;
            Assert.True(outcome.IsDisplayable(request.RequestId));
            Assert.Equal("unavailable", outcome.State);
            Assert.Empty(outcome.Events);
        }
        Assert.Equal(1, vault.ReadOwnerAudit(Principal("desktop"), 1)!.ThroughRevision);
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

        private readonly string _ownerLabel;

        public Sandbox(string ownerLabel = "fixture-owner")
        {
            _ownerLabel = ownerLabel;
            Directory.CreateDirectory(Server);
            Assert.True(LocalFileProtection.RestrictToCurrentUser(Server));
        }

        public CorporateHumanInstallationBootstrap Open() =>
            new(Package, Server, Protector, () => true, () => _ownerLabel);

        public string InstallationId()
        {
            static string Bound(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            string purpose = "parux.corporate-human-installation.v1\0" + _ownerLabel + "\0" + Bound(Package) + "\0" + Bound(Server);
            return Assert.IsType<string>(Protector.Unprotect(purpose,
                File.ReadAllText(Path.Combine(Root, CorporateHumanInstallationBootstrap.AnchorFile))));
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
    [Theory]
    [InlineData(DriveType.Fixed, true)]
    [InlineData(DriveType.Removable, true)]
    [InlineData(DriveType.Network, false)]
    [InlineData(DriveType.CDRom, false)]
    [InlineData(DriveType.Ram, false)]
    [InlineData(DriveType.Unknown, false)]
    public void Named_mini_lm_presence_only_accepts_vault_supported_drive_types(DriveType drive, bool allowed)
    {
        int calls = 0;
        string result = LocalDepthPackStorage.ObserveCorporateMiniLmOnVolume(() => drive, expected =>
        {
            Assert.Equal(drive, expected);
            calls++;
            return LocalDepthPackStorage.ObserveHeldCorporateMiniLmFile(() => true,
                () => CorporateOfflineReadiness.MinimumMiniLmModelBytes, default);
        }, default);
        Assert.Equal(allowed ? CorporateNamedEmbeddingAssetCheck.Present : CorporateNamedEmbeddingAssetCheck.Unconfirmed, result);
        Assert.Equal(allowed ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Named_mini_lm_length_receipt_requires_same_held_ordinary_single_leaf_on_both_sides(
        bool prior, bool after)
    {
        int reads = 0, checks = 0;
        string result = LocalDepthPackStorage.ObserveHeldCorporateMiniLmFile(() => ++checks == 1 ? prior : after,
            () => { reads++; return CorporateOfflineReadiness.MinimumMiniLmModelBytes - 1; }, default);
        Assert.Equal(prior && after ? CorporateNamedEmbeddingAssetCheck.Incomplete : CorporateNamedEmbeddingAssetCheck.Unconfirmed, result);
        Assert.Equal(prior ? 1 : 0, reads);
        Assert.Equal(prior ? 2 : 1, checks);
    }

    [Fact]
    public void Named_mini_lm_missing_receipt_is_not_published_after_the_volume_changes()
    {
        int observed = 0;
        string result = LocalDepthPackStorage.ObserveCorporateMiniLmOnVolume(
            () => ++observed == 1 ? DriveType.Removable : DriveType.Network,
            _ => CorporateNamedEmbeddingAssetCheck.Missing, default);
        Assert.Equal(CorporateNamedEmbeddingAssetCheck.Unconfirmed, result);
        Assert.Equal(2, observed);
    }

    [Fact]
    public void Named_mini_lm_cancelled_after_length_does_not_read_again_or_publish()
    {
        using var cts = new CancellationTokenSource();
        int checks = 0;
        Assert.Throws<OperationCanceledException>(() => LocalDepthPackStorage.ObserveHeldCorporateMiniLmFile(
            () => { checks++; return true; },
            () => { cts.Cancel(); return CorporateOfflineReadiness.MinimumMiniLmModelBytes; }, cts.Token));
        Assert.Equal(1, checks);
    }
}
