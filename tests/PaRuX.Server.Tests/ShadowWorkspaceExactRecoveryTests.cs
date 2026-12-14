using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ShadowWorkspaceExactRecoveryTests
{
    [Fact]
    public void Only_the_typed_start_refusal_can_name_the_exact_prior_journal()
    {
        const string locator = "exact prior journal fixture";
        var exact = ShadowWorkspaceService.DescribeApplyFailure(null,
            new ShadowApplyTransaction.PendingJournalException(locator));
        Assert.False(exact.Success);
        Assert.Equal(locator, exact.UnresolvedRecoveryDirectory);
        Assert.DoesNotContain(locator, exact.Message);
    }

    [Fact]
    public void An_unrelated_start_failure_never_offers_prior_journal_recovery()
    {
        var unrelated = ShadowWorkspaceService.DescribeApplyFailure(null,
            new InvalidOperationException("Unrelated preflight refusal."));
        Assert.False(unrelated.Success);
        Assert.Null(unrelated.UnresolvedRecoveryDirectory);
        Assert.Contains("could not start", unrelated.Message);

        var locked = ShadowWorkspaceService.DescribeApplyFailure(null, new IOException("Fixture lease is busy."));
        Assert.False(locked.Success);
        Assert.Null(locked.UnresolvedRecoveryDirectory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failure_after_begin_restores_only_genuine_applied_bytes_and_retains_ambiguous_evidence(bool outsideEdit)
    {
        var fixture = Directory.CreateTempSubdirectory("parux-shadow-failure-fixture-");
        string target = fixture.CreateSubdirectory("destination").FullName;
        string source = fixture.CreateSubdirectory("staging").FullName;
        string file = Path.Combine(target, "example.txt");
        string? pending = null;
        try
        {
            File.WriteAllText(file, "before");
            File.WriteAllText(Path.Combine(source, "example.txt"), "reviewed");
            using var transaction = ShadowApplyTransaction.Begin(target, source,
                [new ShadowApplyTransaction.Mutation("Modified", "example.txt")]);
            pending = transaction.RecoveryPath;
            transaction.Apply();
            if (outsideEdit) File.WriteAllText(file, "outside fixture edit");
            var result = ShadowWorkspaceService.DescribeApplyFailure(transaction,
                new InvalidOperationException("Fixture failure after Begin."));
            Assert.False(result.Success);
            Assert.Null(result.UnresolvedRecoveryDirectory);
            if (outsideEdit)
            {
                Assert.Contains("Do NOT retry automatically", result.Message);
                Assert.Equal("outside fixture edit", File.ReadAllText(file));
                Assert.True(File.Exists(Path.Combine(pending, "PENDING.json")));
            }
            else
            {
                Assert.Contains("restored", result.Message);
                Assert.Equal("before", File.ReadAllText(file));
                Assert.False(Directory.Exists(pending));
            }
        }
        finally
        {
            if (pending != null && Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
            fixture.Delete(recursive: true);
        }
    }
}
