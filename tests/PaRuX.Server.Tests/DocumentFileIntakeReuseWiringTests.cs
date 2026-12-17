using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentFileIntakeReuseWiringTests
{
    [Fact]
    public void All_reused_batch_follows_the_existing_index_acknowledgment_and_target_is_checked_before_read()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PaRuX.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        string view = File.ReadAllText(Path.Combine(dir.FullName, "src/PaRuX.App/Views/DocumentSearchView.cs"));
        int start = view.IndexOf("private async Task ImportDocumentFilesAsync", StringComparison.Ordinal);
        int branch = view.IndexOf("if (!staged.HasCollectionFiles)", start, StringComparison.Ordinal);
        int startIndex = view.IndexOf("KnowledgeClient.Current.StartAsync(source.Id, CancellationToken.None);", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && branch > start && startIndex > branch);
        Assert.Contains("staged.Summary(state, UiText.IsItalian)", view[startIndex..]);
        string service = File.ReadAllText(Path.Combine(dir.FullName, "src/PaRuX.App/Services/DocumentFileIntake.cs"));
        int reuse = service.IndexOf("private static bool TryReusePrimary", StringComparison.Ordinal);
        Assert.True(reuse >= 0);
        int guard = service.IndexOf("!IsOrdinaryPath(candidate, directory: false)", reuse, StringComparison.Ordinal);
        int open = service.IndexOf("using var existing = OpenSource(candidate);", reuse, StringComparison.Ordinal);
        int match = service.IndexOf("MatchExactBytes(source, existing, length", reuse, StringComparison.Ordinal);
        Assert.True(guard > reuse && open > guard && match > open);
        Assert.Contains("visit.TryPublish", service[match..service.IndexOf("internal static bool MatchExactBytes", match, StringComparison.Ordinal)]);
    }
}
