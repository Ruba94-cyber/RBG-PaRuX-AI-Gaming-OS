using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateDeviceAccessExplanationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-role-explain-").FullName;
    private string Registry => Path.Combine(_root, "devices.json");
    private string Policy => Path.Combine(_root, "roles.json");
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private RemoteAccessService Open(Func<DateTime>? now = null) => new(Registry, now ?? (() => Now),
        _ => throw new InvalidOperationException("No network adapter read"),
        () => throw new InvalidOperationException("No certificate read"));
    private PrincipalRoleStore Roles(bool corporate = true) => new(Policy, corporate,
        recordAudit: (_, _, _) => throw new InvalidOperationException("Read-only; no audit write"));

    [Theory]
    [InlineData(null, CorporateDevicePolicyDecision.DefaultBlock)]
    [InlineData(PrincipalRoles.Blocked, CorporateDevicePolicyDecision.ExplicitBlock)]
    [InlineData(PrincipalRoles.Viewer, CorporateDevicePolicyDecision.ExplicitViewer)]
    [InlineData(PrincipalRoles.Operator, CorporateDevicePolicyDecision.ExplicitOperator)]
    public void Explain_distinguishes_recorded_rule_from_corporate_default_and_returns_no_identifiers(
        string? saved, CorporateDevicePolicyDecision expected)
    {
        var (remote, review) = Pair();
        if (saved != null) SaveRole(review.PairingId, saved);
        byte[] registry = File.ReadAllBytes(Registry);
        var result = Roles().ReviewCorporateDeviceAccess(remote, review);
        Assert.NotNull(result);
        Assert.False(result.Expired);
        Assert.Equal(expected, result.Decision);
        Assert.True(result.Matches(review));
        string json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(review.PairingId, json, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture label", json, StringComparison.Ordinal);
        Assert.Equal(registry, File.ReadAllBytes(Registry));
        Assert.Equal(saved != null, File.Exists(Policy));
    }

    [Fact]
    public void Expired_pairing_and_unreadable_policy_remain_separate_from_authentication()
    {
        var (remote, review) = Pair(days: 100);
        File.WriteAllText(Policy, "unreadable synthetic file");
        var result = Roles().ReviewCorporateDeviceAccess(remote, review)!;
        Assert.True(result.Expired);
        Assert.Equal(CorporateDevicePolicyDecision.UnreadablePolicy, result.Decision);
        Assert.Equal("unreadable synthetic file", File.ReadAllText(Policy));
        Assert.False(remote.IsDevicePaired(review.PairingId));
    }

    [Fact]
    public void Unknown_identity_and_noncorporate_profile_do_not_return_explanations()
    {
        var (remote, review) = Pair();
        Assert.Null(Roles().ReviewCorporateDeviceAccess(remote, review with { CreatedUtc = review.CreatedUtc.AddSeconds(1) }));
        Assert.Null(Roles().ReviewCorporateDeviceAccess(remote, review with { PairingId = Guid.NewGuid().ToString("N") }));
        Assert.Null(Roles(corporate: false).ReviewCorporateDeviceAccess(remote, review));
        var result = Roles().ReviewCorporateDeviceAccess(remote, review)!;
        Assert.False(result.Matches(review with { ReviewId = Guid.NewGuid().ToString("N") }));
        Assert.False((result with { Decision = CorporateDevicePolicyDecision.Unknown }).Matches(review));
    }

    [Fact]
    public void Change_in_expiry_between_registry_samples_returns_unconfirmed()
    {
        var (_, review) = Pair(days: 90);
        int readCount = 0;
        var remote = Open(() => ++readCount <= 2 ? Now : Now.AddMinutes(-1));
        Assert.Null(Roles().ReviewCorporateDeviceAccess(remote, review));
    }

    [Fact]
    public void Duplicate_pairing_inventory_never_produces_a_specific_explanation()
    {
        var (remote, review) = Pair();
        var fixture = Device(review.PairingId, review.CreatedUtc);
        remote.ImportDevicesForBackup([fixture, fixture]);
        Assert.Null(Roles().ReviewCorporateDeviceAccess(remote, review));
    }

    [Fact]
    public void Missing_expiry_cannot_deserialize_as_an_unexpired_review()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CorporateDeviceAccessExplanation>(
            """{"ReviewId":"synthetic","Decision":2}"""));
    }

    private (RemoteAccessService, CorporateDeviceAccessReview) Pair(int days = 1)
    {
        var remote = Open();
        string id = Guid.NewGuid().ToString("N");
        DateTime created = Now.AddDays(-days);
        remote.ImportDevicesForBackup([Device(id, created)]);
        return (remote, new(Guid.NewGuid().ToString("N"), id, created));
    }

    private static RemoteAccessService.PairedDevice Device(string id, DateTime created) => new()
    {
        Id = id, Name = "fixture label", CreatedUtc = created, TokenHash = new string('1', 64)
    };

    private void SaveRole(string id, string role) =>
        File.WriteAllText(Policy, JsonSerializer.Serialize(new[] { new PrincipalRoleEntry { PrincipalId = "device:" + id, Role = role } }));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
