using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateUnpairedDeviceRulesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-unpaired-rule-").FullName;
    private string Registry => Path.Combine(_root, "registry.json");
    private string Rules => Path.Combine(_root, "rules.json");
    private static readonly DateTime Recorded = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Read_only_review_distinguishes_grants_from_blocks_and_excludes_even_expired_recorded_pairings()
    {
        var remote = Remote();
        var active = Pair(1);
        var expired = Pair(100);
        remote.ImportDevicesForBackup([active, expired]);
        var oldest = Rule(PrincipalRoles.Operator, Recorded);
        var viewer = Rule(PrincipalRoles.Viewer, Recorded.AddDays(1));
        WriteRules(oldest, Rule(PrincipalRoles.Operator, default), viewer,
            Rule(PrincipalRoles.Blocked, Recorded.AddMonths(1)),
            WithPrincipal(Rule(PrincipalRoles.Operator, Recorded), "device:" + active.Id),
            WithPrincipal(Rule(PrincipalRoles.Operator, Recorded), "device:" + expired.Id),
            WithPrincipal(Rule(PrincipalRoles.Viewer, Recorded), "web:synthetic"));
        byte[] priorPolicy = File.ReadAllBytes(Rules), priorRegistry = File.ReadAllBytes(Registry);
        var report = Store().ReviewUnpairedDeviceRules(remote)!;
        Assert.True(report.IsValid());
        Assert.Equal(new CorporateUnpairedRuleGroup(2, 1, Recorded), report.Operator);
        Assert.Equal(new CorporateUnpairedRuleGroup(1, 1, Recorded.AddDays(1)), report.Viewer);
        Assert.Equal(new CorporateUnpairedRuleGroup(1, 1, Recorded.AddMonths(1)), report.Blocked);
        string wire = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(oldest.PrincipalId, wire, StringComparison.Ordinal);
        Assert.DoesNotContain(viewer.PrincipalId, wire, StringComparison.Ordinal);
        Assert.DoesNotContain(active.Id, wire, StringComparison.Ordinal);
        Assert.Equal(priorPolicy, File.ReadAllBytes(Rules));
        Assert.Equal(priorRegistry, File.ReadAllBytes(Registry));

        static PrincipalRoleEntry WithPrincipal(PrincipalRoleEntry rule, string principal)
        {
            rule.PrincipalId = principal;
            return rule;
        }
    }

    [Fact]
    public void Changed_pairing_generation_during_review_never_returns_stale_absence()
    {
        var remote = Remote();
        var restored = Pair(1);
        WriteRules(new PrincipalRoleEntry { PrincipalId = "device:" + restored.Id, Role = PrincipalRoles.Operator, GrantedUtc = Recorded });
        var policy = Store();
        Assert.Null(policy.ReviewUnpairedDeviceRules(remote.CaptureRoleReviewPairings, revision =>
        {
            remote.ImportDevicesForBackup([restored]);
            return remote.IsRoleReviewPairingRevisionCurrent(revision);
        }));
        Assert.Equal(0, policy.ReviewUnpairedDeviceRules(remote)!.Operator.Count);
    }

    [Fact]
    public void Missing_or_unreadable_is_not_confused_with_healthy_empty_or_noncorporate_scope()
    {
        var remote = Remote();
        Assert.Equal(new CorporateUnpairedRuleGroup(0, 0, null), Store().ReviewUnpairedDeviceRules(remote)!.Operator);
        Assert.Null(Store(corporate: false).ReviewUnpairedDeviceRules(
            () => throw new InvalidOperationException("Standard must not read the registry"), _ => false));

        File.WriteAllText(Registry, "invalid synthetic registry");
        Assert.Null(Store().ReviewUnpairedDeviceRules(Remote()));
        File.Delete(Registry);
        File.WriteAllText(Rules, "invalid synthetic role file");
        Assert.Null(Store().ReviewUnpairedDeviceRules(Remote()));
    }

    [Fact]
    public void Ambiguous_registry_and_inconsistent_wire_group_do_not_confirm_a_review()
    {
        var remote = Remote();
        var pairing = Pair(1);
        remote.ImportDevicesForBackup([pairing, pairing]);
        Assert.Null(Store().ReviewUnpairedDeviceRules(remote));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CorporateUnpairedRuleGroup>("""{"ConfirmedDates":0}"""));
        var invalid = new CorporateUnpairedRuleGroup(7, 8, Recorded);
        var empty = new CorporateUnpairedRuleGroup(0, 0, null);
        Assert.False(new CorporateUnpairedDeviceRules(invalid, empty, empty).IsValid());
    }

    private RemoteAccessService Remote() => new(Registry, () => new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        _ => throw new InvalidOperationException("No network lookup"), () => throw new InvalidOperationException("No certificate read"));
    private PrincipalRoleStore Store(bool corporate = true) => new(Rules, corporate, recordAudit:
        (_, _, _) => throw new InvalidOperationException("No audit write"));
    private void WriteRules(params PrincipalRoleEntry[] entries) => File.WriteAllText(Rules, JsonSerializer.Serialize(entries));
    private static PrincipalRoleEntry Rule(string role, DateTime date) => new() { PrincipalId = "device:" + Guid.NewGuid().ToString("N"), Role = role, GrantedUtc = date };
    private static RemoteAccessService.PairedDevice Pair(int age) => new()
    {
        Id = Guid.NewGuid().ToString("N"), Name = "synthetic fixture", TokenHash = new string('1', 64),
        CreatedUtc = new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(-age)
    };

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
