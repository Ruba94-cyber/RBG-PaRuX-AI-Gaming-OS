using System.Net;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrincipalExplicitOwnerBlockTests
{
    [Fact]
    public void Owner_can_pin_a_default_corporate_block_across_standard_reopen_without_an_effective_role_transition()
    {
        const string target = "device:fixture";
        string dir = Path.Combine(Path.GetTempPath(), "parux-pin-block-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "principal-roles.json");
        try
        {
            var audit = new List<string>();
            var store = new PrincipalRoleStore(path, corporate: true,
                recordAudit: (action, _, _) => audit.Add(action));
            Assert.Equal(PrincipalRoles.Blocked, store.RoleOf(target));
            Assert.Null(store.Set(target, PrincipalRoles.Blocked)); // not an owner API submission
            Assert.Empty(store.List());
            Assert.Equal(PrincipalRoleStore.StaleRole,
                store.SetAsDesktopOwner(target, PrincipalRoles.Blocked, PrincipalRoles.Viewer));
            Assert.False(File.Exists(path));

            Assert.Null(store.SetAsDesktopOwner(target, PrincipalRoles.Blocked, PrincipalRoles.Blocked));
            Assert.Equal(PrincipalRoles.Blocked, Assert.Single(store.List()).Role);
            byte[] written = File.ReadAllBytes(path);
            Assert.Null(store.SetAsDesktopOwner(target, PrincipalRoles.Blocked, PrincipalRoles.Blocked));
            Assert.Equal(written, File.ReadAllBytes(path));
            Assert.Equal("role.block.pin", Assert.Single(audit));

            var standard = new PrincipalRoleStore(path, corporate: false);
            Assert.Equal(PrincipalRoles.Blocked, standard.RoleOf(target));
            Assert.Equal(PrincipalRoles.Operator, standard.RoleOf("device:other-fixture"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Owner_cannot_claim_a_pinned_block_after_durable_replacement_fails()
    {
        const string target = "device:fixture";
        string dir = Path.Combine(Path.GetTempPath(), "parux-pin-block-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "principal-roles.json");
        try
        {
            var audit = new List<string>();
            var store = new PrincipalRoleStore(path, corporate: true,
                recordAudit: (action, _, _) => audit.Add(action));
            // Occupy only this synthetic destination after initialization.
            Directory.CreateDirectory(path);
            Assert.Equal("The role could not be saved.",
                store.SetAsDesktopOwner(target, PrincipalRoles.Blocked, PrincipalRoles.Blocked));
            Assert.Empty(store.List());
            Assert.Empty(audit);
            Assert.Empty(Directory.GetFiles(dir));
            Assert.True(Directory.Exists(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}

public sealed class PrincipalRoleStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-roles-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "principal-roles.json");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Everyone_is_an_operator_until_the_owner_says_otherwise()
    {
        var store = new PrincipalRoleStore(FilePath);
        Assert.Equal(PrincipalRoles.Operator, store.RoleOf("device:abc"));
        Assert.Equal(PrincipalRoles.Operator, store.RoleOf("web:xyz"));
        Assert.Empty(store.List());
    }

    [Fact]
    public void A_viewer_role_survives_a_reopen_and_returning_to_operator_forgets_the_entry()
    {
        Assert.Null(new PrincipalRoleStore(FilePath).Set("device:abc", PrincipalRoles.Viewer));
        var reopened = new PrincipalRoleStore(FilePath);
        Assert.Equal(PrincipalRoles.Viewer, reopened.RoleOf("device:abc"));
        Assert.Equal(PrincipalRoles.Operator, reopened.RoleOf("device:other"));

        Assert.Null(reopened.Set("device:abc", PrincipalRoles.Operator));
        Assert.Empty(reopened.List());
        Assert.Equal(PrincipalRoles.Operator, new PrincipalRoleStore(FilePath).RoleOf("device:abc"));
    }

    [Fact]
    public void Existing_browser_policy_keeps_its_role_without_returning_the_private_identifier()
    {
        const string privateIdentity = "web:synthetic-private-browser-identity";
        Directory.CreateDirectory(_dir);
        const string legacy = """[{"PrincipalId":"web:synthetic-private-browser-identity","Role":"viewer"}]""";
        File.WriteAllText(FilePath, legacy);
        var entries = new List<string>();
        var store = new PrincipalRoleStore(FilePath, corporate: true,
            recordAudit: (_, _, detail) => entries.Add(detail));

        string handle = Assert.Single(store.List()).PrincipalId;
        Assert.Matches("^web:sha256:[a-f0-9]{64}$", handle);
        Assert.Equal(legacy, File.ReadAllText(FilePath)); // reads do not rewrite older files
        Assert.Equal(PrincipalRoles.Viewer, store.RoleOf(privateIdentity));
        Assert.Equal(PrincipalRoles.Viewer, store.RoleOf(handle));

        Assert.Equal(200, RoleResult(new()
        {
            PrincipalId = handle, Role = PrincipalRoles.Operator, ExpectedCurrentRole = PrincipalRoles.Viewer
        }, store, "desktop", IPAddress.Loopback));
        Assert.Equal("target=" + CorporateAuditMiddleware.Actor(privateIdentity) + " from=viewer to=operator",
            Assert.Single(entries));
        string written = File.ReadAllText(FilePath);
        Assert.DoesNotContain(privateIdentity, written, StringComparison.Ordinal);
        Assert.Contains(handle, written, StringComparison.Ordinal);
        Assert.Equal(PrincipalRoles.Operator, new PrincipalRoleStore(FilePath, corporate: true).RoleOf(privateIdentity));
    }

    [Fact]
    public void Duplicate_legacy_and_pseudonymous_rows_are_not_treated_as_two_grants()
    {
        const string privateIdentity = "web:synthetic-private-browser-identity";
        var first = new PrincipalRoleStore(FilePath);
        Assert.Null(first.Set(privateIdentity, PrincipalRoles.Viewer));
        string handle = Assert.Single(first.List()).PrincipalId;
        var conflicting = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new PrincipalRoleEntry { PrincipalId = privateIdentity, Role = PrincipalRoles.Viewer },
            new PrincipalRoleEntry { PrincipalId = handle, Role = PrincipalRoles.Blocked }
        });
        File.WriteAllText(FilePath, conflicting);
        var reopened = new PrincipalRoleStore(FilePath);

        Assert.False(reopened.PolicyStatus().StoreHealthy);
        Assert.Equal(PrincipalRoles.Blocked, reopened.RoleOf(privateIdentity));
        Assert.Equal(PrincipalRoles.Blocked, reopened.RoleOf(handle));
        Assert.Equal(conflicting, File.ReadAllText(FilePath));
    }

    [Fact]
    public async Task Changing_a_browser_role_by_handle_withdraws_previously_admitted_work()
    {
        const string privateIdentity = "web:synthetic-private-browser-identity";
        var store = new PrincipalRoleStore(FilePath, corporate: true, inFlight: new InFlightRequestRegistry());
        Assert.Null(store.SetAsDesktopOwner(privateIdentity, PrincipalRoles.Operator));
        string handle = Assert.Single(store.List()).PrincipalId;
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/v1/health";
        context.Items["PaRuXOwner"] = privateIdentity;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running = PrincipalRoleStore.EnforceAsync(context, store, async admitted =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, admitted.RequestAborted);
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(store.SetAsDesktopOwner(handle, PrincipalRoles.Blocked, PrincipalRoles.Operator));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf(privateIdentity));
    }

    [Fact]
    public void Owner_route_records_only_a_persisted_role_transition_with_a_pseudonymous_target()
    {
        const string target = "device:fixture-private-pair-id";
        var entries = new List<(string Action, string Actor, string Detail)>();
        var store = new PrincipalRoleStore(FilePath, corporate: true, recordAudit: (action, actor, detail) =>
        {
            Assert.Equal(PrincipalRoles.Viewer, new PrincipalRoleStore(FilePath, corporate: true).RoleOf(target));
            entries.Add((action, actor, detail));
        });
        var request = new SetPrincipalRoleRequest { PrincipalId = target, Role = PrincipalRoles.Viewer };

        Assert.Equal(200, RoleResult(request, store, "desktop", IPAddress.Loopback));
        var entry = Assert.Single(entries);
        Assert.Equal("role.set", entry.Action);
        Assert.Equal("desktop", entry.Actor);
        Assert.Matches("^target=device:[a-f0-9]{24} from=blocked to=viewer$", entry.Detail);
        Assert.DoesNotContain(target, entry.Detail);

        Assert.Equal(200, RoleResult(request, store, "desktop", IPAddress.Loopback));
        request.Role = "invalid";
        Assert.Equal(400, RoleResult(request, store, "desktop", IPAddress.Loopback));
        Assert.Single(entries);
    }

    [Theory]
    [InlineData("device:fixture", "127.0.0.1")]
    [InlineData("web:fixture", "127.0.0.1")]
    [InlineData("apikey:fixture", "127.0.0.1")]
    [InlineData(null, "127.0.0.1")]
    [InlineData("desktop", "192.0.2.1")]
    public void Unauthorized_call_does_not_change_role_or_emit_a_semantic_event(string? actor, string remoteAddress)
    {
        var entries = new List<string>();
        var store = new PrincipalRoleStore(FilePath, corporate: true, recordAudit: (action, _, _) => entries.Add(action));
        var request = new SetPrincipalRoleRequest { PrincipalId = "device:fixture-target", Role = PrincipalRoles.Operator };

        Assert.Equal(403, RoleResult(request, store, actor, IPAddress.Parse(remoteAddress)));
        Assert.Empty(store.List());
        Assert.False(File.Exists(FilePath));
        Assert.Empty(entries);
    }

    [Fact]
    public void Stale_desktop_role_edit_is_a_conflict_and_does_not_replace_the_new_policy()
    {
        var entries = new List<string>();
        var store = new PrincipalRoleStore(FilePath, corporate: true,
            recordAudit: (action, _, _) => entries.Add(action));
        const string principal = "device:fixture-target";

        Assert.Equal(200, RoleResult(new()
        {
            PrincipalId = principal, Role = PrincipalRoles.Viewer, ExpectedCurrentRole = PrincipalRoles.Blocked
        }, store, "desktop", IPAddress.Loopback));
        byte[] current = File.ReadAllBytes(FilePath);

        var stale = new SetPrincipalRoleRequest
        {
            PrincipalId = principal, Role = PrincipalRoles.Operator, ExpectedCurrentRole = PrincipalRoles.Blocked
        };
        Assert.Equal(409, RoleResult(stale, store, "desktop", IPAddress.Loopback));
        Assert.Equal(PrincipalRoles.Viewer, store.RoleOf(principal));
        Assert.Equal(current, File.ReadAllBytes(FilePath));
        Assert.Single(entries);

        stale.ExpectedCurrentRole = PrincipalRoles.Viewer;
        Assert.Equal(200, RoleResult(stale, store, "desktop", IPAddress.Loopback));
        Assert.Equal(PrincipalRoles.Operator, store.RoleOf(principal));
        Assert.Equal(2, entries.Count);
    }

    [Fact]
    public void Invalid_precondition_does_not_grant_an_operator_role()
    {
        var store = new PrincipalRoleStore(FilePath, corporate: true);
        var request = new SetPrincipalRoleRequest
        {
            PrincipalId = "device:new", Role = PrincipalRoles.Operator, ExpectedCurrentRole = "unknown"
        };
        Assert.Equal(400, RoleResult(request, store, "desktop", IPAddress.Loopback));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf(request.PrincipalId));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Regrant_while_a_withdrawn_request_is_cleaning_up_admits_only_the_new_request()
    {
        const string principal = "device:fixture-regrant";
        var registry = new InFlightRequestRegistry();
        var audit = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var store = new PrincipalRoleStore(FilePath, corporate: true, inFlight: registry,
            recordAudit: (_, _, detail) => audit.Enqueue(detail));
        Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Operator));
        DefaultHttpContext Request()
        {
            var ctx = new DefaultHttpContext();
            ctx.Items["PaRuXOwner"] = principal;
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Path = "/api/v1/health";
            return ctx;
        }

        using var releaseCallback = new ManualResetEventSlim();
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRequests = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));

        Task old = PrincipalRoleStore.EnforceAsync(Request(), store, async ctx =>
        {
            using var subscription = ctx.RequestAborted.Register(() =>
            {
                callbackStarted.TrySetResult();
                releaseCallback.Wait(TimeSpan.FromSeconds(15));
            });
            oldEntered.TrySetResult(ctx.RequestAborted);
            await finishRequests.Task;
        });
        Task<string?>? downgrade = null;
        Task? fresh = null;
        try
        {
            CancellationToken oldToken = await oldEntered.Task.WaitAsync(timeout.Token);
            downgrade = Task.Run(() => store.SetAsDesktopOwner(principal, PrincipalRoles.Blocked));
            await callbackStarted.Task.WaitAsync(timeout.Token);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.Equal(PrincipalRoles.Blocked, store.RoleOf(principal));
            Assert.Null(await Task.Run(() => store.SetAsDesktopOwner(principal, PrincipalRoles.Operator))
                .WaitAsync(timeout.Token));
            fresh = Task.Run(() => PrincipalRoleStore.EnforceAsync(Request(), store, async ctx =>
            {
                newEntered.TrySetResult(ctx.RequestAborted);
                await finishRequests.Task;
            }));
            CancellationToken newToken = await newEntered.Task.WaitAsync(timeout.Token);
            Assert.Collection(audit,
                row => Assert.EndsWith("from=blocked to=operator", row),
                row => Assert.EndsWith("from=operator to=blocked", row),
                row => Assert.EndsWith("from=blocked to=operator", row));
            Assert.False(newToken.IsCancellationRequested);
            Assert.NotEqual(oldToken, newToken);
            releaseCallback.Set();
            Assert.Null(await downgrade.WaitAsync(timeout.Token));
            Assert.False(newToken.IsCancellationRequested);
        }
        finally
        {
            releaseCallback.Set();
            finishRequests.TrySetResult();
            if (downgrade is not null) await downgrade;
            if (fresh is not null) await fresh;
            await old;
        }
    }

    [Fact]
    public void Persistence_failure_does_not_emit_a_semantic_event()
    {
        var entries = new List<string>();
        var store = new PrincipalRoleStore(FilePath, corporate: true, recordAudit: (action, _, _) => entries.Add(action));
        Directory.CreateDirectory(FilePath); // An ordinary directory cannot be replaced by the policy file.
        var request = new SetPrincipalRoleRequest { PrincipalId = "web:fixture-target", Role = PrincipalRoles.Operator };

        Assert.Equal(400, RoleResult(request, store, "desktop", IPAddress.Loopback));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf(request.PrincipalId));
        Assert.Empty(entries);
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("role-store-unreadable")]
    [InlineData("registry-unreadable")]
    [InlineData("registry-oversized")]
    [InlineData("duplicate-device")]
    [InlineData("standard")]
    public void Owner_policy_read_returns_only_complete_bounded_effective_pairing_counts(string scenario)
    {
        Directory.CreateDirectory(_dir);
        string registry = Path.Combine(_dir, "remote-access.json");
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        object Fixture(string id, DateTime createdUtc) => new
        {
            id, name = "private fixture display name", tokenHash = "private fixture digest", createdUtc
        };
        object[] devices = scenario switch
        {
            "registry-oversized" => Enumerable.Range(0, PrincipalRoleStore.MaximumEntries + 1)
                .Select(i => Fixture("fixture-" + i, now)).ToArray(),
            "duplicate-device" => [Fixture("duplicate", now), Fixture("duplicate", now)],
            _ => [Fixture("fixture-operator", now), Fixture("fixture-viewer", now), Fixture("fixture-unassigned", now),
                Fixture("fixture-expired", now.AddDays(-3650)), Fixture("fixture-expired-unassigned", now.AddDays(-3650)),
                Fixture("fixture-pinned", now)]
        };
        string registryData = scenario == "registry-unreadable" ? "invalid"
            : System.Text.Json.JsonSerializer.Serialize(new { devices });
        File.WriteAllText(registry, registryData);
        const string rolesJson = """
            [
                {"principalId":"device:fixture-operator","role":"operator"},
                {"principalId":"device:fixture-viewer","role":"viewer"},
                {"principalId":"device:fixture-expired","role":"operator"},
                {"principalId":"device:fixture-unpaired","role":"viewer"},
                {"principalId":"device:fixture-pinned","role":"blocked"},
                {"principalId":"web:fixture-unpaired","role":"viewer"}
            ]
            """;
        string roleData = scenario == "role-store-unreadable" ? "invalid" : rolesJson;
        File.WriteAllText(FilePath, roleData);
        var remote = new RemoteAccessService(registry, () => now,
            _ => throw new InvalidOperationException("Cannot probe a network address."),
            () => throw new InvalidOperationException("Cannot load a certificate."));
        var roles = new PrincipalRoleStore(FilePath, corporate: scenario != "standard");
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items["PaRuXOwner"] = "desktop";

        IResult result = ProductV2Endpoints.ReadPrincipalRolePolicy(roles, remote, context);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        var status = Assert.IsType<PrincipalRolePolicyStatus>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(scenario != "standard", status.Corporate);
        Assert.Equal(scenario != "role-store-unreadable", status.StoreHealthy);
        Assert.Equal(scenario switch
        {
            "healthy" => new PairedDeviceRoleSummary(1, 1, 2, 2),
            "role-store-unreadable" => new PairedDeviceRoleSummary(0, 0, 4, 2),
            _ => null
        }, status.PairedDeviceRoles);
        Assert.Equal(scenario == "healthy" ? new PairedDevicePolicySummary(1, 1, 1, 1) : null,
            status.PairedDevicePolicy);
        Assert.Equal(registryData, File.ReadAllText(registry));
        Assert.Equal(roleData, File.ReadAllText(FilePath));
        string wire = System.Text.Json.JsonSerializer.Serialize(status);
        Assert.DoesNotContain("fixture", wire, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("device:fixture", true)]
    [InlineData("web:fixture", true)]
    [InlineData("apikey:fixture", true)]
    [InlineData("desktop", false)]
    [InlineData(null, true)]
    public void Policy_inventory_refuses_clients_without_desktop_owner_authority(string? principal, bool loopback)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = loopback ? IPAddress.Loopback : IPAddress.Parse("192.168.1.101");
        if (principal is not null) context.Items["PaRuXOwner"] = principal;
        var remote = new RemoteAccessService(Path.Combine(_dir, "remote-access.json"));
        var roles = new PrincipalRoleStore(FilePath, corporate: true);
        IResult result = ProductV2Endpoints.ReadPrincipalRolePolicy(roles, remote, context);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.False(Directory.Exists(_dir));
    }

    private static int? RoleResult(SetPrincipalRoleRequest request, PrincipalRoleStore store, string? actor, IPAddress address)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = address;
        if (actor is not null) context.Items["PaRuXOwner"] = actor;
        IResult result = ProductV2Endpoints.SetPrincipalRole(request, store, context);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        return Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
    }

    [Theory]
    [InlineData("desktop", "viewer")]
    [InlineData("apikey:k1", "viewer")]
    [InlineData("device:", "viewer")]
    [InlineData("device:abc", "owner")]
    [InlineData("device:abc", "")]
    [InlineData("", "viewer")]
    public void Only_devices_and_browser_sessions_get_roles_and_only_known_ones(string principal, string role)
    {
        var store = new PrincipalRoleStore(FilePath);
        Assert.NotNull(store.Set(principal, role));
        Assert.Empty(store.List());
    }

    [Theory]
    [InlineData("operator", "POST", true)]
    [InlineData("operator", "GET", true)]
    [InlineData("viewer", "GET", true)]
    [InlineData("viewer", "HEAD", true)]
    [InlineData("viewer", "OPTIONS", true)]
    [InlineData("viewer", "POST", false)]
    [InlineData("viewer", "PUT", false)]
    [InlineData("viewer", "DELETE", false)]
    [InlineData("viewer", "PATCH", false)]
    [InlineData("mystery", "GET", false)]
    [InlineData("blocked", "GET", false)]
    [InlineData("blocked", "POST", false)]
    public void The_gate_lets_a_viewer_read_and_nothing_else(string role, string method, bool allowed) =>
        Assert.Equal(allowed, PrincipalRoleStore.Allows(role, method, "/api/v1/anything"));

    private static async Task<(int Status, bool Reached)> Run(PrincipalRoleStore store, string? owner, string method, string path)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (owner is not null) context.Items["PaRuXOwner"] = owner;
        bool reached = false;
        await PrincipalRoleStore.EnforceAsync(context, store, _ => { reached = true; return Task.CompletedTask; });
        return (context.Response.StatusCode, reached);
    }

    [Fact]
    public async Task The_request_gate_refuses_a_read_only_device_a_write_and_lets_everyone_else_through()
    {
        var store = new PrincipalRoleStore(FilePath);
        store.Set("device:phone", PrincipalRoles.Viewer);
        store.Set("web:laptop", PrincipalRoles.Viewer);

        Assert.Equal((403, false), await Run(store, "device:phone", "POST", "/api/v1/chat/completions"));
        Assert.Equal((403, false), await Run(store, "web:laptop", "DELETE", "/api/v1/conversations/x"));
        Assert.Equal((200, true), await Run(store, "device:phone", "GET", "/api/v1/health"));

        // A device that was never narrowed, the desktop owner and an API key are untouched by roles.
        Assert.Equal((200, true), await Run(store, "device:other", "POST", "/api/v1/chat/completions"));
        Assert.Equal((200, true), await Run(store, "desktop", "POST", "/api/v1/settings"));
        Assert.Equal((200, true), await Run(store, "apikey:k1", "POST", "/v1/chat/completions"));
        Assert.Equal((200, true), await Run(store, null, "POST", "/api/v1/remote/pair/complete"));
    }

    [Fact]
    public async Task Returning_a_device_to_full_access_takes_effect_on_its_next_request()
    {
        var store = new PrincipalRoleStore(FilePath);
        store.Set("device:phone", PrincipalRoles.Viewer);
        Assert.False((await Run(store, "device:phone", "POST", "/api/v1/x")).Reached);
        store.Set("device:phone", PrincipalRoles.Operator);
        Assert.True((await Run(store, "device:phone", "POST", "/api/v1/x")).Reached);
    }

    [Fact]
    public void A_damaged_file_blocks_remote_principals_instead_of_granting_default_access()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");
        var store = new PrincipalRoleStore(FilePath);
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:abc"));
        Assert.False(store.PolicyStatus().StoreHealthy);
        Assert.NotNull(store.Set("device:abc", PrincipalRoles.Operator));
        Assert.Equal("{ not json", File.ReadAllText(FilePath));
    }

    [Fact]
    public void Entries_with_an_unknown_role_fail_closed_for_the_entire_policy()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "[{\"principalId\":\"device:a\",\"role\":\"superuser\"},{\"principalId\":\"device:b\",\"role\":\"viewer\"}]");
        var store = new PrincipalRoleStore(FilePath);
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:a"));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:b"));
        Assert.False(store.PolicyStatus().StoreHealthy);
    }

    [Theory]
    [InlineData("""[{"principalId":"device:fixture"}]""")]
    [InlineData("""[{"principalId":"device:fixture","role":"viewer","Role":"blocked"}]""")]
    [InlineData("""[{"principalId":"device:fixture","PrincipalId":"device:other","role":"viewer"}]""")]
    public void Missing_or_ambiguous_role_fields_are_not_default_grants(string corrupt)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, corrupt);
        var store = new PrincipalRoleStore(FilePath, corporate: true);
        Assert.False(store.PolicyStatus().StoreHealthy);
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:fixture"));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:other"));
        Assert.NotNull(store.SetAsDesktopOwner("device:fixture", PrincipalRoles.Operator));
        Assert.Equal(corrupt, File.ReadAllText(FilePath));
    }

    [Fact]
    public void Malformed_policy_bytes_are_not_replaced_or_granted()
    {
        Directory.CreateDirectory(_dir);
        byte[] before = """[{"principalId":"device:damaged-"""u8.ToArray();
        byte[] after = "\",\"role\":\"viewer\"},{\"principalId\":\"device:valid\",\"role\":\"operator\"}]"u8.ToArray();
        byte[] bytes = [.. before, 0xff, .. after];
        File.WriteAllBytes(FilePath, bytes);

        var store = new PrincipalRoleStore(FilePath);
        Assert.False(store.PolicyStatus().StoreHealthy);
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:valid"));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:unset"));
        Assert.NotNull(store.SetAsDesktopOwner("device:valid", PrincipalRoles.Operator));
        Assert.Equal(bytes, File.ReadAllBytes(FilePath));
    }

    [Theory]
    [InlineData("""[{"principalId":"device:fixture","role":"viewer","\uD800":false}]""")]
    [InlineData("""[{"principalId":"device:\uD800","role":"viewer"}]""")]
    public void Undecodable_policy_strings_deny_without_a_policy_constructor_failure(string json)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, json);

        var store = new PrincipalRoleStore(FilePath);
        Assert.False(store.PolicyStatus().StoreHealthy);
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:fixture"));
        Assert.Equal(json, File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Valid_utf32_bom_remains_compatible(bool bigEndian)
    {
        Directory.CreateDirectory(_dir);
        var encoding = new System.Text.UTF32Encoding(bigEndian, true, true);
        File.WriteAllText(FilePath, """[{"principalId":"device:fixture","role":"viewer"}]""", encoding);

        var store = new PrincipalRoleStore(FilePath, corporate: true);
        Assert.True(store.PolicyStatus().StoreHealthy);
        Assert.Equal(PrincipalRoles.Viewer, store.RoleOf("device:fixture"));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:unset"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_unambiguous_case_insensitive_record_remains_compatible(bool unicodeBom)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """[{"PRINCIPALID":"device:fixture","RoLe":"viewer"}]""",
            unicodeBom ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8);
        var store = new PrincipalRoleStore(FilePath, corporate: true);
        Assert.True(store.PolicyStatus().StoreHealthy);
        Assert.Equal(PrincipalRoles.Viewer, store.RoleOf("device:fixture"));
        Assert.Equal(PrincipalRoles.Blocked, store.RoleOf("device:other"));
    }

    [Fact]
    public async Task Corporate_requires_explicit_grants_and_persists_operator_across_restart()
    {
        var store = new PrincipalRoleStore(FilePath, corporate: true);
        Assert.Equal(PrincipalRoles.Blocked, store.PolicyStatus().DefaultRole);
        Assert.Equal((403, false), await Run(store, "device:unknown", "GET", "/api/v1/health"));
        Assert.Null(store.Set("device:phone", PrincipalRoles.Operator));
        store = new PrincipalRoleStore(FilePath, corporate: true);
        Assert.Equal(PrincipalRoles.Operator, store.RoleOf("device:phone"));
        Assert.Equal((200, true), await Run(store, "device:phone", "POST", "/api/v1/chat/completions"));
        Assert.Equal((403, false), await Run(store, "device:other", "POST", "/api/v1/chat/completions"));
        Assert.Null(store.Set("device:phone", PrincipalRoles.Blocked));
        Assert.Equal(PrincipalRoles.Blocked, new PrincipalRoleStore(FilePath).RoleOf("device:phone"));
    }

    [Theory]
    [InlineData("GET", "/api/v1/health", true)]
    [InlineData("GET", "/api/v2/mobile/runtime", true)]
    [InlineData("GET", "/api/v1/conversations", false)]
    [InlineData("GET", "/api/v1/memory", false)]
    [InlineData("GET", "/api/v1/rag/sources", false)]
    [InlineData("POST", "/api/v1/health", false)]
    [InlineData("GET", "/api/v1/health/extra", false)]
    public async Task Corporate_viewer_is_limited_to_explicit_basic_status(string method, string path, bool allowed)
    {
        var store = new PrincipalRoleStore(FilePath, corporate: true);
        Assert.Null(store.Set("device:phone", PrincipalRoles.Viewer));
        Assert.Equal(allowed, (await Run(store, "device:phone", method, path)).Reached);
    }

    [Fact]
    public async Task Downgrade_cancels_admitted_http_request_and_refuses_new_writes()
    {
        var registry = new InFlightRequestRegistry();
        var store = new PrincipalRoleStore(FilePath, false, registry);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Items["PaRuXOwner"] = "device:phone";
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/chat/completions";
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = PrincipalRoleStore.EnforceAsync(context, store, async ctx =>
        {
            started.SetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(store.Set("device:phone", PrincipalRoles.Viewer));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False((await Run(store, "device:phone", "POST", "/api/v1/chat/completions")).Reached);
    }

    [Fact]
    public async Task Blocked_browser_can_sign_out_but_cannot_read_conversations()
    {
        var store = new PrincipalRoleStore(FilePath, corporate: true);
        Assert.Equal((200, true), await Run(store, "web:session", "DELETE", "/api/v1/web/session"));
        Assert.Equal((403, false), await Run(store, "web:session", "GET", "/api/v1/conversations"));
    }
}
