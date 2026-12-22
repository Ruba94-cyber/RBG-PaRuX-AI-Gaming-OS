using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateNamedRoleHydrationContractTests
{
    [Fact]
    public void Confirmed_sign_in_starts_only_one_same_peer_role_presentation_read()
    {
        string view = ReadView();
        string signIn = Between(view, "private async Task BeginNamedDesktopSessionAsync", "private async Task ReadInitialNamedRoleAsync");
        After(signIn, "if (!accepted || result.Capability is not string capability)",
            "var session = _namedDesktopSession = new(visit, peer, capability, account);",
            "status.Text = confirmed;", "renderSession();", "_ = ReadInitialNamedRoleAsync(status, owns, session, confirmed);");
        Assert.Equal(1, view.Split("_ = ReadInitialNamedRoleAsync(", StringSplitOptions.None).Length - 1);

        string initial = Between(view, "private async Task ReadInitialNamedRoleAsync", "private async Task ShowOwnNamedAccessAsync");
        After(initial, "session.InitialRoleReview is not { } review", "ReferenceEquals(_namedDesktopSession, session)",
            "ReferenceEquals(session.InitialRoleReview, review)", "PaRuXServerController.TryReadReviewedCoreIdentity() == session.Peer",
            "if (!Current()) return;", "CreateLinkedTokenSource(session.OperationToken)",
            "timeout.CancelAfter(TimeSpan.FromSeconds(2))", "ReadNamedHumanOwnAccessAtPeerAsync(session.Peer,",
            "session.Capability, timeout.Token", "if (!Current()) return;", "access.IsDisplayable()",
            "access.State != CorporateNamedHumanOwnAccess.Confirmed", "access.Role == CorporateNamedAccountReview.Operator",
            "session.OperatorHint = true;", "session.RefreshRoleControls?.Invoke()");
        Assert.DoesNotContain("access.DisplayName", initial);
        Assert.DoesNotContain("RetireNamedDesktopSession(", initial);
        Assert.DoesNotContain("BeginNamedHumanAtPeerAsync(", initial);
        Assert.DoesNotContain("ChangeNamedAccountAccessAsync(", initial);
        Assert.DoesNotContain("Inspect", initial);
    }

    [Fact]
    public void Explicit_role_review_supersedes_hydration_and_existing_session_controls_are_not_rebuilt_by_it()
    {
        string view = ReadView();
        string retire = Between(view, "internal void RetireOperations()", "private StackPanel BuildCorporateNamedAccountsSection()");
        After(retire, "InitialRoleReview = null;", "RefreshRoleControls = null;", "_operations.Cancel()");
        string manual = Between(view, "private async Task ShowOwnNamedAccessAsync", "private async Task ShowNamedOwnerHistoryAsync");
        After(manual, "!OwnsSession()) return;", "session.InitialRoleReview = null;", "ReadNamedHumanOwnAccessAtPeerAsync(session.Peer,");
        string roleControls = Between(view, "void RefreshRoleControls()", "foreach (CorporateNamedAccountRow account in review.Accounts)");
        After(roleControls, "ReferenceEquals(_namedDesktopSession, session)", "sessionControls.Children.Contains(roleControls)",
            "roleControls.Children.Clear()", "if (!session.OperatorHint) return;", "roleControls.Children.Add(history);",
            "roleControls.Children.Add(asset);", "roleControls.Children.Add(starter);", "roleControls.Visibility = Visibility.Visible");
        Assert.DoesNotContain("sessionControls.Children.Clear()", roleControls);
        Assert.DoesNotContain(".Focus(", roleControls);
    }

    private static string Between(string text, string first, string last)
    {
        int start = text.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = text.IndexOf(last, start + first.Length, StringComparison.Ordinal);
        Assert.True(end > start);
        return text[start..end];
    }

    private static void After(string text, params string[] pieces)
    {
        int start = 0;
        foreach (string part in pieces)
        {
            int index = text.IndexOf(part, start, StringComparison.Ordinal);
            Assert.True(index >= 0, "Missing or out-of-order: " + part);
            start = index + part.Length;
        }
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
