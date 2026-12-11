using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupRestoreRecoveryReceiptTests
{
    private const string Archive = "pre-restore-20261210T135959123Z.zip";
    private const string PrivatePrefix = "/synthetic/local/private-root/";

    [Theory]
    [InlineData(PrivatePrefix)]
    [InlineData(@"D:\fixture\private-root\")]
    public void Successful_restore_can_name_the_reported_safety_archive_without_disclosing_its_path(string prefix)
    {
        var evidence = Read(JsonSerializer.Serialize(prefix + Archive), "[]");
        var decision = BackupRestoreDecisionPresenter.PresentConfirmedRestore(evidence);
        Assert.Equal("Restore completed", decision.Title);
        Assert.Contains(Archive, decision.Body);
        Assert.Contains("Core reported no missing stores", decision.Body);
        Assert.Contains("backups folder", decision.Body);
        Assert.Contains("still available", decision.Body);
        Assert.DoesNotContain("private-root", decision.Body);
        Assert.False(decision.IsPrimaryDestructive);
    }

    [Fact]
    public void Successful_restore_reports_partial_safety_coverage_without_claiming_recovery()
    {
        var evidence = Read(JsonSerializer.Serialize(PrivatePrefix + Archive), """["memory.db","Context Graph"]""");
        var decision = BackupRestoreDecisionPresenter.PresentConfirmedRestore(evidence);
        Assert.Equal("Restore completed", decision.Title);
        Assert.Contains("snapshot is partial", decision.Body);
        Assert.Contains("memory.db, Context Graph", decision.Body);
        Assert.DoesNotContain("no missing stores", decision.Body);
        Assert.DoesNotContain("private-root", decision.Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("\"wrong shape\"")]
    [InlineData("[22]")]
    [InlineData("""["memory.db","Memory.db"]""")]
    [InlineData("""["memory.db","private-root/store.db"]""")]
    [InlineData("""["\uD800"]""")]
    public void Missing_or_ambiguous_snapshot_coverage_does_not_change_success_or_claim_completeness(string? stores)
    {
        var decision = BackupRestoreDecisionPresenter.PresentConfirmedRestore(
            Read(JsonSerializer.Serialize(PrivatePrefix + Archive), stores));
        Assert.Equal("Restore completed", decision.Title);
        Assert.Contains(Archive, decision.Body);
        Assert.Contains("did not confirm the snapshot's coverage", decision.Body);
        Assert.DoesNotContain("no missing stores", decision.Body);
        Assert.DoesNotContain("private-root", decision.Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("22")]
    [InlineData("\"/synthetic/private-root/user-supplied.zip\"")]
    [InlineData("\"/synthetic/private-root/pre-restore-20260230T135959123Z.zip\"")]
    [InlineData("\"/synthetic/private-root/pre-restore-20261210T135959123Z.zip extra\"")]
    public void A_missing_or_noncanonical_archive_reference_never_becomes_a_recovery_receipt(string? path)
    {
        var decision = BackupRestoreDecisionPresenter.PresentConfirmedRestore(Read(path, "[]"));
        Assert.Equal("Restore completed", decision.Title);
        Assert.Contains("archive was not identified", decision.Body);
        Assert.DoesNotContain("private-root", decision.Body);
        Assert.DoesNotContain("no missing stores", decision.Body);
    }

    [Fact]
    public void Optional_success_labels_never_add_a_raw_path_to_the_recovery_dialog()
    {
        var evidence = Read(JsonSerializer.Serialize(PrivatePrefix + Archive), "[]",
            """["private-root/store.db","the Internet switch","LAN / Remote Access settings"]""");
        var decision = BackupRestoreDecisionPresenter.PresentConfirmedRestore(evidence);
        Assert.Contains("the Internet switch", decision.Body);
        Assert.Contains("LAN / Remote Access settings", decision.Body);
        Assert.DoesNotContain("private-root", decision.Body);
    }

    [Theory]
    [InlineData("pass", false, 3)]
    [InlineData("exception", false, 3)]
    [InlineData("exception", true, 3)]
    [InlineData("cancel", false, 1)]
    [InlineData("detach", true, 1)]
    [InlineData("detached", false, 0)]
    public async Task Confirmed_restore_keeps_receipt_when_local_view_refresh_is_unavailable(
        string mode, bool italian, int expectedRefreshes)
    {
        var evidence = Read(JsonSerializer.Serialize(PrivatePrefix + Archive), """["memory.db"]""");
        var confirmed = BackupRestoreDecisionPresenter.PresentConfirmedRestore(evidence);
        bool attached = mode != "detached";
        int attempts = 0;
        Task First()
        {
            attempts++;
            if (mode == "exception") throw new InvalidOperationException(PrivatePrefix);
            if (mode == "cancel") return Task.FromCanceled(new CancellationToken(true));
            if (mode == "detach") attached = false;
            return Task.CompletedTask;
        }
        Task Next() { attempts++; return Task.CompletedTask; }
        var decision = await BackupRestoreDecisionPresenter.RefreshAfterConfirmedRestoreAsync(
            confirmed, () => attached, First, Next, Next, italian);

        Assert.Equal(expectedRefreshes, attempts);
        Assert.StartsWith(confirmed.Body, decision.Body);
        Assert.Contains(Archive, decision.Body);
        Assert.Contains("snapshot is partial", decision.Body);
        Assert.DoesNotContain(PrivatePrefix, decision.Body);
        Assert.False(decision.IsPrimaryDestructive);
        if (mode == "pass") Assert.Same(confirmed, decision);
        else Assert.Contains(italian ? "senza reimportare" : "without re-importing", decision.Body);
    }

    private static BackupImportResponsePolicy.RestoreSuccessEvidence Read(string? path, string? stores, string? ignored = null)
    {
        string json = JsonSerializer.Serialize(new { Success = true, Restored = new BackupContents() },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (path is not null) json = json.Insert(1, "\"rollbackSnapshotPath\":" + path + ",");
        if (stores is not null) json = json.Insert(1, "\"unsnapshottableStores\":" + stores + ",");
        if (ignored is not null) json = json.Insert(1, "\"ignoredSecuritySensitive\":" + ignored + ",");
        return Assert.IsType<BackupImportResponsePolicy.RestoreSuccessEvidence>(
            BackupImportResponsePolicy.ReadSuccessEvidence(json));
    }
}
