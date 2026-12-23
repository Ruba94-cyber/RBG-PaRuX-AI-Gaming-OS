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
        string view = ReadSource("src/PaRuX.App/Views/DocumentSearchView.cs");
        Assert.Contains("!ReferenceEquals(activeRow, row) || !identity.IsAvailable(_sources)", view);
        Assert.Contains("Capture(item.Source)", view);
        var search = view[view.IndexOf("private async Task SearchAsync()", StringComparison.Ordinal)..];
        int before = search.IndexOf("!scope.IsAvailable(_sources)", StringComparison.Ordinal);
        int request = search.IndexOf("await KnowledgeClient.Current.SearchAsync", StringComparison.Ordinal);
        int after = search.LastIndexOf("!scope.IsAvailable(_sources)", StringComparison.Ordinal);
        int currentCore = search.IndexOf("TryReadReviewedCoreIdentity() != reviewedCore", StringComparison.Ordinal);
        int publish = search.IndexOf("_openFeedback.BeginResults()", StringComparison.Ordinal);
        Assert.True(0 <= before && before < request && request < after && after < currentCore && currentCore < publish);
        Assert.Contains("SearchAsync(q, mode, requested, search.Token, scope)", search);
        string client = ReadSource("src/PaRuX.App/Services/KnowledgeClient.cs");
        Assert.Contains("source.RegistrationFingerprint", client);
        Assert.Contains("/api/v1/knowledge/search-in-reviewed-source", client);
        Assert.DoesNotContain("/api/v1/knowledge/search-in-source", client);
        Assert.DoesNotContain("EscapeDataString(source.Path)", client);
        int start = client.IndexOf("private static async Task<JsonElement> ReadReviewedSearchAsync", StringComparison.Ordinal);
        int end = client.IndexOf("// A null selection deliberately", start, StringComparison.Ordinal);
        string exactSender = client[start..end];
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", exactSender);
        Assert.DoesNotContain("EnsureRunningAsync", exactSender);
        int dispatch = exactSender.IndexOf("await http.SendAsync(request, ct)", StringComparison.Ordinal);
        int parse = exactSender.IndexOf("await JsonDocument.ParseAsync", StringComparison.Ordinal);
        int postFence = exactSender.LastIndexOf("TryReadReviewedCoreIdentity() != core", StringComparison.Ordinal);
        Assert.True(dispatch >= 0 && dispatch < parse && parse < postFence);
        Assert.DoesNotContain("SetSearchScope(null)", search);
    }

    [Fact]
    public void Corporate_search_omits_proof_and_selected_source_keeps_attested_identity()
    {
        string client = ReadSource("src/PaRuX.App/Services/KnowledgeClient.cs");
        int flag = client.IndexOf("bool requestPositionProof = !CorporateMode.IsActive;", StringComparison.Ordinal);
        int regular = client.IndexOf("if (requestPositionProof && PaRuXServerController.TryReadReviewedCoreIdentity()", StringComparison.Ordinal);
        int selected = client.IndexOf("if (source.RegistrationFingerprint", StringComparison.Ordinal);
        int exact = client.IndexOf("ReadReviewedSearchAsync(existing, HttpMethod.Post,", selected, StringComparison.Ordinal);
        int proof = client.IndexOf("(requestPositionProof ? \"?positionProof=true\" : string.Empty)", exact, StringComparison.Ordinal);
        int parse = client.IndexOf("!requestPositionProof || CorporateMode.IsActive || peer is null ? null", proof, StringComparison.Ordinal);
        Assert.True(0 <= flag && flag < regular && regular < selected && selected < exact && exact < proof && proof < parse);
        Assert.Contains("TryReadReviewedCoreIdentity()", client[selected..exact]);
        Assert.DoesNotContain("EnsureRunningAsync", client[selected..parse]);
    }

    private static RagSourceDto Item(string id, string path, bool later = false, bool enabled = true) => new()
    {
        Id = id, FolderPath = path, Enabled = enabled, AddedUtc = DateTime.UnixEpoch.AddHours(later ? 1 : 0)
    };

    private static string ReadSource(string relative)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
