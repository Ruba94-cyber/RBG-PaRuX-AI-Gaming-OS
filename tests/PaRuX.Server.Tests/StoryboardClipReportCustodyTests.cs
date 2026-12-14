using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryboardClipReportCustodyTests
{
    [Fact]
    public void Whole_board_and_single_clip_reports_recheck_before_history_publication()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = source.IndexOf("private async Task CheckCharacterStoryAsync(", StringComparison.Ordinal);
        Assert.True(method >= 0);
        string check = source[method..source.IndexOf("internal async Task ProvisionStoryRuntimeFromPickerAsync(", method, StringComparison.Ordinal)];
        Assert.Contains("MatchesStoryExportSelection(owner, reviewedBoard, manifest, CharacterImageLimit)", check);
        Assert.Contains("MatchesSingleStoryClipSelection(", check);
        Assert.Contains("CoreReceiptVerified = coreReceiptVerified", check);
        Assert.Contains("ConversationChanged += RetireReport", check);
        Assert.Contains("if (created && !committed)", check);
        int write = check.IndexOf("output.Flush(flushToDisk: true)", StringComparison.Ordinal);
        int reviewed = check.LastIndexOf("CheckReportSelection();", StringComparison.Ordinal);
        int save = check.IndexOf("HistoryStore.Save(owner, localCheckpoint: true)", reviewed, StringComparison.Ordinal);
        Assert.True(write >= 0 && reviewed > write && save > reviewed);
    }
}
