using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateNamedRevocationPresentationTests
{
    [Fact]
    public void The_card_and_admin_operation_bind_the_same_exact_reviewed_row_not_its_name_or_value()
    {
        string view = ReadView();
        string session = Between(view, "private sealed class NamedDesktopSession(", "private StackPanel BuildCorporateNamedAccountsSection()");
        Ordered(session, "CorporateNamedAccountRow reviewedAccount)", "internal bool IsReviewedAccount(",
            "ReferenceEquals(Visit, expectedVisit)", "!Visit.Token.IsCancellationRequested",
            "Peer == expectedPeer", "ReferenceEquals(reviewedAccount, expectedAccount)");
        string card = Between(view, "foreach (CorporateNamedAccountRow account in review.Accounts)",
            "private async Task ReadInitialNamedRoleAsync(");
        Ordered(card, "ChangeNamedAccountAccessAsync(button, buttonForRow", "peer, visit, account, selection, action, RefreshNamedSessionControls",
            "BeginNamedDesktopSessionAsync(button, status", "peer, visit, selection, account, RefreshNamedSessionControls",
            "new(visit, peer, capability, account)");
    }

    [Fact]
    public void Only_the_confirmed_operation_or_its_exact_read_only_receipt_retires_the_original_session()
    {
        string view = ReadView();
        string action = Between(view, "private async Task ChangeNamedAccountAccessAsync(", "private PasswordBox PrivateCorporatePasswordField(");
        Ordered(action, "var reviewedSession = _namedDesktopSession;", "void RetireConfirmedTarget()",
            "!Current()", "ReferenceEquals(_namedDesktopSession, reviewedSession)", "reviewedSession.IsReviewedAccount(visit, peer, account)",
            "RetireNamedDesktopSession();", "renderSession();", "void OfferResultCheck()", "submittedReview is not { } exact",
            "ReadNamedCorporateAccessReceiptAtPeerAsync(peer, exact, visit.Token)", "if (!Current()) return;",
            "if (applied) RetireConfirmedTarget();",
            "confirmed.State == CorporateNamedAccountSetup.Unavailable", "OfferResultCheck();", "return;",
            "if (confirmed.State == CorporateNamedAccountAccess.Applied) RetireConfirmedTarget();");
        Assert.DoesNotContain("EndRetiredNamedDesktopSessionAsync", action);
        Assert.DoesNotContain("endOnPeer", action);
        Assert.Equal(2, action.Split("RetireConfirmedTarget();", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void An_external_revocation_can_retire_after_a_positive_asset_check_only_via_its_existing_exact_status()
    {
        string view = ReadView();
        string asset = Between(view, "private async Task CheckNamedEmbeddingAssetAsync(", "private static string DescribeNamedOfflineChatStarter(");
        Ordered(asset, "ReferenceEquals(_namedDesktopSession, session)", "TryReadReviewedCoreIdentity() == session.Peer",
            "if (result.State is CorporateNamedEmbeddingAssetCheck.Present or CorporateNamedEmbeddingAssetCheck.Missing",
            "CheckOrEndNamedHumanAtPeerAsync(session.Peer,", "CorporateNamedHumanSignIn.Status, session.Capability, operation.Token",
            "if (!Current()) return;", "if (active == CorporateNamedHumanSignIn.Unavailable)", "RetireNamedDesktopSession();",
            "No file result is shown.", "renderSession();", "if (owns() && !session.Visit.Token.IsCancellationRequested) refresh.IsEnabled = true;",
            "if (active != CorporateNamedHumanSignIn.Active) return;", "status.Text = chatStarter");
        Assert.Equal(1, asset.Split("RetireNamedDesktopSession();", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, asset.Split("CheckOrEndNamedHumanAtPeerAsync(", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("CorporateNamedHumanSignIn.End,", asset);
        Assert.DoesNotContain("endOnPeer", asset);
    }

    private static void Ordered(string text, params string[] pieces)
    {
        int start = 0;
        foreach (string part in pieces)
        {
            int index = text.IndexOf(part, start, StringComparison.Ordinal);
            Assert.True(index >= 0, "Missing or out-of-order: " + part);
            start = index + part.Length;
        }
    }

    private static string Between(string text, string first, string last)
    {
        int start = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = text.IndexOf(last, start + first.Length, StringComparison.Ordinal);
        Assert.True(end > start);
        return text[start..end];
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.CorporateNamedAccounts.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }
}
