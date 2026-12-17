using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingOrdinaryHunkDisplayAdmissionTests
{
    private const string Path = "src/Worker.cs";
    private static readonly string Verified = new('a', 64);
    private static readonly string Other = new('b', 64);
    private static CodingHunkDiffRead Diff(string replacement)
    {
        string text = "diff --git a/src/Worker.cs b/src/Worker.cs\n"
            + "--- a/src/Worker.cs\n+++ b/src/Worker.cs\n@@ -1 +1 @@\n-old\n+" + replacement + "\n";
        return new(true, string.Empty, text, CodingHunkReviewPlanner.Parse(text));
    }

    [Theory]
    [InlineData("stable", "CFDF", true)]
    [InlineData("task retired", "C", false)]
    [InlineData("receipt replaced", "C", false)]
    [InlineData("changed while picking", "CF", false)]
    [InlineData("selected diff changed", "CFD", false)]
    [InlineData("workspace changed during read", "CFDF", false)]
    [InlineData("view retired before read", "CF", false)]
    [InlineData("view retired during read", "CFD", false)]
    [InlineData("view retired during final capture", "CFDF", false)]
    [InlineData("path mismatch", "", false)]
    public async Task Review_only_progresses_while_the_exact_receipt_path_and_snapshot_match(
        string scenario, string expectedCalls, bool admitted)
    {
        string calls = string.Empty;
        int observations = 0;
        bool current = true;
        bool result = await CodingHunkReviewDiffReader.ConfirmVerifiedDisplayAsync(
            Diff("new"), scenario == "path mismatch" ? "src/worker.cs" : Path, Verified,
            () => current,
            () =>
            {
                calls += "C";
                return Task.FromResult((scenario != "task retired",
                    (string?)(scenario == "receipt replaced" ? Other : Verified)));
            },
            () =>
            {
                calls += "F";
                if (scenario == "view retired before read") current = false;
                observations++;
                if (scenario == "view retired during final capture" && observations == 2) current = false;
                return Task.FromResult<string?>(scenario == "changed while picking"
                    || (scenario == "workspace changed during read" && observations == 2) ? Other : Verified);
            },
            () =>
            {
                calls += "D";
                if (scenario == "view retired during read") current = false;
                return Task.FromResult(Diff(scenario == "selected diff changed" ? "different" : "new"));
            });
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(admitted, result);
    }

    [Fact]
    public void Every_ordinary_selection_dialog_is_below_snapshot_gate_and_apply_still_revalidates()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(System.IO.Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(System.IO.Path.Combine(root.FullName, "src", "PaRuX.App", "Views",
            "ChatView.SelectiveHunkReview.cs"));
        int choose = view.IndexOf("await chooseFile.ShowAsync()", StringComparison.Ordinal);
        int loop = view.IndexOf("while (true)", choose, StringComparison.Ordinal);
        int gate = view.IndexOf("CodingHunkReviewDiffReader.ConfirmVerifiedDisplayAsync(", loop, StringComparison.Ordinal);
        int display = view.IndexOf("await reviewDialog.ShowAsync()", loop, StringComparison.Ordinal);
        int finalApply = view.IndexOf("bool nowApproved", display, StringComparison.Ordinal);
        Assert.True(choose >= 0 && loop > choose && gate > loop && gate < display && finalApply > display);
        Assert.Contains("if (!currentSnapshot)", view[gate..display], StringComparison.Ordinal);
        Assert.Contains("retainedDecisions = decisions;", view[display..finalApply], StringComparison.Ordinal);
        Assert.Contains("CodingHunkDiffRead freshDiff", view[finalApply..], StringComparison.Ordinal);
    }
}
