using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RoleViewReviewContractTests
{
    [Fact]
    public void Paired_device_review_does_not_publish_a_superseded_inventory()
    {
        string source = ReadRoleView();
        int generation = source.IndexOf("long revision = Interlocked.Increment(ref _rolesViewRevision);", StringComparison.Ordinal);
        int clear = source.IndexOf("_rolesList.Children.Clear();", StringComparison.Ordinal);
        int fetch = source.IndexOf("await OwnerRecordsClient.Current.RemoteStatusAsync(", StringComparison.Ordinal);
        Assert.True(generation >= 0 && generation < clear && clear < fetch);
        Assert.Contains("bool IsCurrent() => revision == Interlocked.Read(ref _rolesViewRevision)", source);
        Assert.Contains("view == _rolesExplanationGeneration && section.IsLoaded && section.Visibility == Visibility.Visible", source);
        Assert.Contains("ReferenceEquals(_rolesSection, section) && ReferenceEquals(XamlRoot, root)", source);
        Assert.Contains("ReferenceEquals(section.XamlRoot, root);", source);
        Assert.Contains("section.Loaded += (_, _) => StartRoleVisit();", source);
        Assert.Contains("section.Unloaded += (_, _) => EndRoleVisit();", source);
        Assert.Contains("if (section.Visibility == Visibility.Visible) StartRoleVisit();", source);
        Assert.Contains("if (!ReferenceEquals(_rolesSection, section)) return;\n                Interlocked.Increment(ref _rolesViewRevision);", source);
        Assert.Contains("RemoteStatusAsync(CancellationToken.None);\n                if (!IsCurrent()) return;", source);
        Assert.Contains("GetRolePolicyAsync(CancellationToken.None);\n                if (!IsCurrent()) return;", source);
        Assert.Contains("ListRolesAsync(CancellationToken.None);\n                if (!IsCurrent()) return;", source);
        Assert.Contains("if (!IsCurrent()) return;\n                _rolesList.Children.Clear();", source);
    }

    [Fact]
    public void A_retired_role_row_cannot_publish_mutation_or_summary_status_into_a_new_review()
    {
        string source = ReadRoleView();
        Assert.Contains("if (!IsCurrent() || !choice.IsEnabled || choice.SelectedItem", source);
        Assert.Contains("principal, role, current, CancellationToken.None);\n                                if (!IsCurrent()) return;", source);
        Assert.Contains("current = role;\n                                _rolesStatus!.Text", source);
        Assert.Contains("if (IsCurrent())\n                                {\n                                    choice.IsEnabled = policy.StoreHealthy;", source);
        Assert.Contains("await RefreshRolesAsync(T(\"Could not confirm the role change.\"", source);
        Assert.DoesNotContain("ex.Message", source);
    }

    private static string ReadRoleView()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs");
            if (!File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) || !File.Exists(path)) continue;
            string source = File.ReadAllText(path).ReplaceLineEndings("\n");
            int start = source.IndexOf("private StackPanel BuildRolesSection(", StringComparison.Ordinal);
            int end = source.IndexOf("private sealed class AccessibleStackPanel", StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start);
            return source[start..end];
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
