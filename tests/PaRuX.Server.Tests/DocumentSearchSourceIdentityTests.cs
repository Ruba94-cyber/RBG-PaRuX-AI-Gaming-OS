using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchSourceIdentityTests
{
    [Fact]
    public void Current_reference_rejects_reused_id_new_path_registration_or_ambiguous_observation()
    {
        var original = Item("id", "/fixture/test");
        var exact = DocumentSearchSourceIdentity.Capture(original);
        Assert.True(exact.IsAvailable([Item("other-id", "/fixture/other"), Item("id", "/fixture/test")]));
        Assert.False(exact.IsAvailable([Item("id", "/fixture/retargeted")]));
        Assert.False(exact.IsAvailable([Item("id", "/fixture/test", later: true)]));
        Assert.False(exact.IsAvailable([Item("id", "/fixture/test", enabled: false)]));
        Assert.False(exact.IsAvailable([original, Item("id", "/fixture/test")]));
        Assert.False(exact.IsAvailable([Item("id", "/fixture/retargeted"), original]));
        Assert.False(exact.IsAvailable([Item("other-id", "/fixture/test")]));
        Assert.False(exact.IsAvailable([]));
    }

    [Fact]
    public void Exact_scope_is_checked_at_click_admission_and_result_publication()
    {
        string view = File.ReadAllText("src/PaRuX.App/Views/DocumentSearchView.cs");
        Assert.Contains("!ReferenceEquals(activeRow, row) || !identity.IsAvailable(_sources)", view);
        Assert.Contains("Capture(item.Source)", view);
        var search = view[view.IndexOf("private async Task SearchAsync()", StringComparison.Ordinal)..];
        int before = search.IndexOf("!scope.IsAvailable(_sources)", StringComparison.Ordinal);
        int request = search.IndexOf("await KnowledgeClient.Current.SearchAsync", StringComparison.Ordinal);
        int after = search.LastIndexOf("!scope.IsAvailable(_sources)", StringComparison.Ordinal);
        int publish = search.IndexOf("_openFeedback.BeginResults()", StringComparison.Ordinal);
        Assert.True(0 <= before && before < request && request < after && after < publish);
        Assert.Contains("string? sourceId = scope?.Id;", search);
        Assert.DoesNotContain("SetSearchScope(null)", search);
    }

    private static RagSourceDto Item(string id, string path, bool later = false, bool enabled = true) => new()
    {
        Id = id, FolderPath = path, Enabled = enabled, AddedUtc = DateTime.UnixEpoch.AddHours(later ? 1 : 0)
    };
}
