using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedModeOnlyDiffTests
{
    private const string ModeAdded = "diff --git a/tools/demo.sh b/tools/demo.sh\nold mode 100644\nnew mode 100755\n";
    private const string ModeRemoved = "diff --git a/tools/demo.sh b/tools/demo.sh\nold mode 100755\nnew mode 100644\n";
    private static readonly string TextChange = CodingSavedDiffFileOverviewTests.Section("ordinary.cs",
        "@@ -1 +1 @@\n-prior row\n+replacement row\n");

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Exact_saved_mode_change_keeps_zero_source_counts_and_independent_text_review(bool added, bool mixed)
    {
        string mode = added ? ModeAdded : ModeRemoved;
        string original = mixed ? mode + TextChange : mode;
        AgentTaskDto task = Persisted(original);
        string exact = Assert.IsType<string>(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "verified-fixture"));
        Assert.Equal(original, exact);
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(exact));

        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact));
        var overview = Assert.IsType<CodingHunkReviewPlanner.SavedDiffFileOverview>(snapshot.ReadFileOverview());
        var first = overview.Files[0];
        Assert.Equal("tools/demo.sh", first.Label);
        Assert.Equal(added, first.SavedExecutableAfterChange);
        Assert.Equal((0, 0, 0), (first.Hunks, first.Additions, first.Removals));
        Assert.Null(snapshot.BeginHunkReview(mixed ? 1 : 0));
        Assert.Null(snapshot.LocateSourceLine("1", mixed ? 1 : 0, oldSide: false));
        Assert.Null(snapshot.ReadFindingFile("tools/demo.sh", 1, 1));
        Assert.Equal(0, snapshot.SearchAllLines("new mode")?.Total ?? 0);

        if (mixed)
        {
            Assert.Equal((1, 1, 1), (overview.Hunks, overview.Additions, overview.Removals));
            var files = Assert.IsAssignableFrom<IReadOnlyList<CodingHunkReviewPlanner.SavedDiffFile>>(snapshot.NavigationFiles);
            Assert.Equal(mode, exact.Substring(files[0].Offset, files[0].Length));
            Assert.Equal(TextChange, exact.Substring(files[1].Offset, files[1].Length));
            Assert.Equal(1, snapshot.SearchChangedLines("replacement", fileScopeIndex: 2)!.Total);
            Assert.NotNull(snapshot.BeginHunkReview(2));
        }
        else
        {
            Assert.Equal((0, 0, 0), (overview.Hunks, overview.Additions, overview.Removals));
            Assert.Null(snapshot.NavigationFiles);
        }

        Assert.Null(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "different-task"));
        task.ResultJson = task.ResultJson!.Replace("100644", "100600", StringComparison.Ordinal);
        Assert.Null(CodingTaskApplyAdmissionPolicy.TryGetSavedInlineDiff(task, "verified-fixture"));
    }

    [Theory]
    [InlineData("old mode 100644\n", "old mode 120000\n")]
    [InlineData("new mode 100755\n", "new mode 100644\n")]
    [InlineData("new mode 100755\n", "new mode 100755")]
    [InlineData("new mode 100755\n", "new mode 100755\n\n")]
    [InlineData("new mode 100755\n", "new mode 100755\nindex 1111111..1111111\n")]
    [InlineData("new mode 100755\n", "new mode 100755\nrename to other.sh\n")]
    [InlineData("b/tools/demo.sh", "b/tools/other.sh")]
    [InlineData("tools/demo.sh", "tools/CON.sh")]
    [InlineData("tools/demo.sh", "tools/a?.sh")]
    public void Unsupported_metadata_sections_do_not_project_partial_overviews(string from, string to)
    {
        string bad = ModeAdded.Replace(from, to, StringComparison.Ordinal);
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(bad));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(TextChange + bad));
    }

    [Fact]
    public void Duplicate_or_case_alias_mode_sections_do_not_give_two_file_identities()
    {
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(ModeAdded + ModeRemoved));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(ModeAdded
            + ModeRemoved.Replace("demo", "DEMO", StringComparison.Ordinal)));
        string alternate = CodingSavedDiffFileOverviewTests.Section("tools/ｄemo.sh", "@@ -1 +1 @@\n-old\n+new\n");
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(ModeAdded + alternate));
    }

    private static AgentTaskDto Persisted(string diff)
    {
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        string head = new('1', 40), diffSha256 = Hash(diff);
        return new AgentTaskDto
        {
            Id = "verified-fixture", Goal = "Review fixture", Role = "coding", Status = AgentTaskStatus.Completed,
            VerificationStatus = "pass", CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch,
            ResultJson = JsonSerializer.Serialize(new
            {
                goalReported = true, verifiedByCommand = true, verificationPending = false, browserPostconditionPending = false,
                checkpointSessionId = "verified-fixture", verifiedWorkspaceFingerprint = Hash(".:" + head + ":" + diffSha256),
                workspaceMode = "single-repository", diff, verifiedInlineDiff = new { version = 1, head, diffSha256 }
            })
        };
    }
}
