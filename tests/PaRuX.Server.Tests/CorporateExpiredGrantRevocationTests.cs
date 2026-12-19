using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExpiredGrantRevocationTests
{
    private const string Pairing = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Principal = "device:" + Pairing;
    private static readonly DateTime Created = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    private static PairedDeviceInfo Device(string id = Pairing, bool expired = true, DateTime? creation = null) =>
        new() { Id = id, CreatedUtc = creation ?? Created, Expired = expired };

    private static PrincipalRolePolicyStatus Policy(bool corporate = true, bool healthy = true) =>
        new(corporate, healthy, PrincipalRoles.Blocked)
        {
            PairedDeviceRoles = new(0, 0, 0, 1),
            PairedDevicePolicy = new(0, 0, 1, 0)
        };

    private static PrincipalRoleEntry Rule(string role = PrincipalRoles.Viewer, string principal = Principal) =>
        new() { PrincipalId = principal, Role = role };

    private static CorporateExpiredGrantRevocation Worker(string expected = PrincipalRoles.Viewer) =>
        Assert.IsType<CorporateExpiredGrantRevocation>(
            CorporateExpiredGrantRevocation.TryCreate(Device(), Policy(), Rule(expected)));

    [Theory]
    [InlineData(true, true, true, PrincipalRoles.Operator, true)]
    [InlineData(true, true, true, PrincipalRoles.Viewer, true)]
    [InlineData(true, true, true, PrincipalRoles.Blocked, false)]
    [InlineData(true, true, true, null, false)]
    [InlineData(true, false, true, PrincipalRoles.Viewer, false)]
    [InlineData(true, true, false, PrincipalRoles.Viewer, false)]
    [InlineData(false, true, true, PrincipalRoles.Viewer, false)]
    public void Only_existing_grants_on_identified_expired_corporate_rows_can_be_blocked(
        bool corporate, bool healthy, bool expired, string? saved, bool expected)
    {
        Assert.Equal(expected, CorporateExpiredGrantRevocation.TryCreate(Device(expired: expired),
            Policy(corporate, healthy), saved is null ? null : Rule(saved)) is not null);
        Assert.Null(CorporateExpiredGrantRevocation.TryCreate(Device(creation: DateTime.SpecifyKind(Created, DateTimeKind.Unspecified)), Policy(), Rule()));
        Assert.Null(CorporateExpiredGrantRevocation.TryCreate(Device("not-a-pairing"), Policy(), Rule()));
        Assert.Null(CorporateExpiredGrantRevocation.TryCreate(Device(), Policy(), Rule(principal: "device:" + Other)));
        Assert.Null(CorporateExpiredGrantRevocation.TryCreate(Device(), Policy() with { DefaultRole = PrincipalRoles.Operator }, Rule()));
    }

    [Theory]
    [InlineData(PrincipalRoles.Viewer, CorporateDevicePolicyDecision.ExplicitViewer)]
    [InlineData(PrincipalRoles.Operator, CorporateDevicePolicyDecision.ExplicitOperator)]
    public async Task One_exact_conditional_block_needs_fresh_expired_pairing_preflight_and_readback(
        string expected, CorporateDevicePolicyDecision decision)
    {
        var device = Device();
        var saved = Rule(expected);
        var worker = Assert.IsType<CorporateExpiredGrantRevocation>(
            CorporateExpiredGrantRevocation.TryCreate(device, Policy(), saved));
        // A later row rebind cannot change the confirmed target or expected role.
        device.Id = Other;
        device.CreatedUtc = DateTime.UtcNow;
        saved.PrincipalId = "device:" + Other;
        saved.Role = PrincipalRoles.Blocked;

        var reviews = new List<CorporateDeviceAccessReview>();
        int writes = 0;
        bool confirmed = await worker.BlockAsync(
            (request, _) =>
            {
                Assert.Equal(Pairing, request.PairingId);
                Assert.Equal(Created, request.CreatedUtc);
                Assert.True(request.IsValid());
                reviews.Add(request);
                return Task.FromResult(new CorporateDeviceAccessExplanation(request.ReviewId, true,
                    reviews.Count == 1 ? decision : CorporateDevicePolicyDecision.ExplicitBlock));
            },
            (principal, role, compare, _) =>
            {
                Assert.Single(reviews);
                Assert.Equal(Principal, principal);
                Assert.Equal(PrincipalRoles.Blocked, role);
                Assert.Equal(expected, compare);
                writes++;
                return Task.FromResult<List<PrincipalRoleEntry>>([Rule(PrincipalRoles.Blocked)]);
            }, () => true, default);

        Assert.True(confirmed);
        Assert.Equal(1, writes);
        Assert.Equal(2, reviews.Count);
        Assert.NotEqual(reviews[0].ReviewId, reviews[1].ReviewId);
    }

    [Theory]
    [InlineData("wrong-nonce")]
    [InlineData("unexpired")]
    [InlineData("wrong-grant")]
    [InlineData("already-blocked")]
    [InlineData("unreadable")]
    public async Task A_stale_or_altered_review_is_not_permission_to_write(string defect)
    {
        var worker = Worker();
        var result = await worker.BlockAsync((request, _) => Task.FromResult(
            new CorporateDeviceAccessExplanation(defect == "wrong-nonce" ? Other : request.ReviewId,
                defect != "unexpired", defect switch
                {
                    "wrong-grant" => CorporateDevicePolicyDecision.ExplicitOperator,
                    "already-blocked" => CorporateDevicePolicyDecision.ExplicitBlock,
                    "unreadable" => CorporateDevicePolicyDecision.UnreadablePolicy,
                    _ => CorporateDevicePolicyDecision.ExplicitViewer
                })),
            (_, _, _, _) => throw new InvalidOperationException("Stale reviews must not write."), () => true, default);
        Assert.False(result);
    }

    [Theory]
    [InlineData("missing-row")]
    [InlineData("wrong-principal")]
    [InlineData("duplicate-row")]
    [InlineData("wrong-role")]
    [InlineData("stale-readback")]
    [InlineData("default-block")]
    [InlineData("unexpired-readback")]
    public async Task An_incomplete_put_or_readback_cannot_claim_the_exact_block(string defect)
    {
        var worker = Worker();
        var reviews = new List<string>();
        int writes = 0;
        bool result = await worker.BlockAsync(
            (request, _) =>
            {
                reviews.Add(request.ReviewId);
                return Task.FromResult(new CorporateDeviceAccessExplanation(
                    reviews.Count > 1 && defect == "stale-readback" ? reviews[0] : request.ReviewId,
                    reviews.Count == 1 || defect != "unexpired-readback", reviews.Count == 1
                        ? CorporateDevicePolicyDecision.ExplicitViewer
                        : defect == "default-block" ? CorporateDevicePolicyDecision.DefaultBlock : CorporateDevicePolicyDecision.ExplicitBlock));
            },
            (_, _, _, _) =>
            {
                writes++;
                return Task.FromResult<List<PrincipalRoleEntry>>(defect switch
                {
                    "missing-row" => [],
                    "wrong-principal" => [Rule(PrincipalRoles.Blocked, "device:" + Other)],
                    "duplicate-row" => [Rule(PrincipalRoles.Blocked), Rule(PrincipalRoles.Operator)],
                    "wrong-role" => [Rule(PrincipalRoles.Viewer)],
                    _ => [Rule(PrincipalRoles.Blocked)]
                });
            }, () => true, default);
        Assert.False(result);
        Assert.Equal(1, writes);
        Assert.Equal(defect is "missing-row" or "wrong-principal" or "duplicate-row" or "wrong-role" ? 1 : 2, reviews.Count);
    }

    [Theory]
    [InlineData("entry", 0, 0)]
    [InlineData("preflight", 1, 0)]
    [InlineData("put", 1, 1)]
    [InlineData("readback", 2, 1)]
    public async Task A_retired_view_never_sends_or_confirms_a_later_step(string retireAt, int expectedReads, int expectedWrites)
    {
        var worker = Worker();
        bool current = retireAt != "entry";
        int reads = 0, writes = 0;
        bool result = await worker.BlockAsync(
            async (request, _) =>
            {
                await Task.Yield();
                reads++;
                if (retireAt == (reads == 1 ? "preflight" : "readback")) current = false;
                return new(request.ReviewId, true, reads == 1
                    ? CorporateDevicePolicyDecision.ExplicitViewer : CorporateDevicePolicyDecision.ExplicitBlock);
            },
            async (_, _, _, _) =>
            {
                await Task.Yield();
                writes++;
                if (retireAt == "put") current = false;
                return [Rule(PrincipalRoles.Blocked)];
            }, () => current, default);
        Assert.False(result);
        Assert.Equal(expectedReads, reads);
        Assert.Equal(expectedWrites, writes);
    }

    [Fact]
    public async Task A_cancelled_view_cannot_use_an_uncancellable_late_preflight()
    {
        var worker = Worker();
        using var cts = new CancellationTokenSource();
        var pending = new TaskCompletionSource<CorporateDeviceAccessExplanation>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? review = null;
        var operation = worker.BlockAsync(
            (request, _) => { review = request.ReviewId; return pending.Task; },
            (_, _, _, _) => throw new InvalidOperationException("A cancelled view cannot write."), () => true, cts.Token);
        Assert.NotNull(review);
        cts.Cancel();
        pending.SetResult(new(review!, true, CorporateDevicePolicyDecision.ExplicitViewer));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing-pairing", false)]
    [InlineData("replaced-pairing", false)]
    [InlineData("unexpired", false)]
    [InlineData("missing-rule", false)]
    [InlineData("wrong-principal", false)]
    [InlineData("wrong-role", false)]
    [InlineData("duplicate-rule", false)]
    [InlineData("missing-policy-count", false)]
    [InlineData("mismatched-policy-count", false)]
    [InlineData("torn-explicit-block-count", false)]
    [InlineData("torn-default-block-count", false)]
    [InlineData("torn-unpaired-count", false)]
    [InlineData("exact-unpaired-count", true)]
    [InlineData("unhealthy", false)]
    public void Visible_confirmation_requires_the_same_expired_pairing_and_consistent_fresh_policy(string scenario, bool expected)
    {
        var worker = Worker();
        var policy = Policy(healthy: scenario != "unhealthy");
        if (scenario == "missing-policy-count") policy = policy with { PairedDevicePolicy = null };
        if (scenario == "mismatched-policy-count") policy = policy with { PairedDevicePolicy = new(0, 0, 0, 0) };
        if (scenario == "torn-explicit-block-count") policy = policy with { PairedDevicePolicy = new(1, 0, 1, 0) };
        if (scenario == "torn-default-block-count") policy = policy with { PairedDevicePolicy = new(0, 1, 1, 0) };
        if (scenario == "torn-unpaired-count") policy = policy with { PairedDevicePolicy = new(0, 0, 1, 1) };
        if (scenario == "exact-unpaired-count") policy = policy with { PairedDevicePolicy = new(0, 0, 1, 1) };
        PairedDeviceInfo[] devices = scenario switch
        {
            "missing-pairing" => [Device(Other)],
            "replaced-pairing" => [Device(creation: Created.AddSeconds(1))],
            "unexpired" => [Device(expired: false)],
            _ => [Device()]
        };
        PrincipalRoleEntry[] roles = scenario switch
        {
            "missing-rule" => [],
            "wrong-principal" => [Rule(PrincipalRoles.Blocked, "device:" + Other)],
            "wrong-role" => [Rule(PrincipalRoles.Operator)],
            "duplicate-rule" => [Rule(PrincipalRoles.Blocked), Rule(PrincipalRoles.Blocked)],
            "exact-unpaired-count" => [Rule(PrincipalRoles.Blocked), Rule(PrincipalRoles.Viewer, "device:" + Other)],
            _ => [Rule(PrincipalRoles.Blocked)]
        };
        Assert.Equal(expected, worker.ConfirmsRefreshedInventory(devices, policy, roles));
    }
}
