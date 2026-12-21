using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryboardClipReportCustodyTests
{
    [Fact]
    public void Range_report_reuses_clip_manifest_custody_and_never_assembles_or_checks_Core_receipts()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative)).Replace("\r\n", "\n");
        Assert.Contains("== ChatCharacterReferencePolicy.CheckStoryboardRange\n                && (Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId))",
            source.Replace("\r\n", "\n"));
        int start = source.IndexOf("if (command.Operation == ChatCharacterReferencePolicy.CheckStoryboardRange)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        // Limit the no-assembly invariant to the clip-report branch, not the
        // independently dispatched neighboring export commands.
        int end = source.IndexOf("\n            }", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string dispatch = source[start..end];
        Assert.Contains("boardVisit != ConversationRevision", dispatch);
        Assert.Contains("CheckCharacterStoryAsync(assemble: false, narrated: false,", dispatch);
        Assert.Contains("new ChatCharacterReferencePolicy.StorySceneRange(command.Number, command.Destination)", dispatch);
        Assert.DoesNotContain("assemble: true", dispatch);
        string reportSection = source.Split("void CheckReportSelection()", 2)[1];
        Assert.Contains("MatchesStoryExportSelection(owner, reviewedBoard, manifest, CharacterImageLimit, exportRange)", reportSection);
        Assert.Contains("if (reviewedScene is not null && reviewedBoard is not null)", reportSection);
        Assert.Contains("Checked only the local clips for scenes {checkedRange.First} to {checkedRange.Last}", reportSection);
        Assert.Contains("Core receipts were not checked and no film was assembled.", reportSection);
    }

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
