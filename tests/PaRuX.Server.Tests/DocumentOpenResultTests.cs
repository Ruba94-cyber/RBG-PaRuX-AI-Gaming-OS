using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentOpenResultTests
{
    [Theory]
    [InlineData(true, 10)]
    [InlineData(false, 10)]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    public async Task Office_feedback_respects_the_fixed_exit_status_and_does_not_open_a_second_copy_on_navigation_failure(
        bool excel, int exitCode)
    {
        const string excelWhere = "Results!B7";
        const string slideWhere = "slide 8";
        string where = excel ? excelWhere : slideWhere;
        OpenPlan plan = excel
            ? DocumentOpenPlanner.Plan("synthetic.xlsx", null, "Results", "B7", null, null, _ => null, true, false)
            : DocumentOpenPlanner.Plan("synthetic.pptx", null, null, null, 8, null, _ => null, false, true);
        int positioned = 0, shell = 0;
        string result = await DocumentOpenPlanner.OpenPlannedAsync(plan, where, observed =>
        {
            Assert.Same(plan, observed);
            positioned++;
            return Task.FromResult(exitCode);
        }, () => shell++);
        Assert.Equal(1, positioned);
        Assert.Contains(where, result);
        if (exitCode == DocumentOpenPlanner.OpenedWithoutPositionExitCode)
        {
            Assert.Equal(0, shell);
            Assert.Equal("Opened read-only, but could not jump to the citation. Look for: " + where + ".", result);
        }
        else if (exitCode == 0)
        {
            Assert.Equal(0, shell);
            Assert.Equal(plan.Message, result);
        }
        else
        {
            Assert.Equal(1, shell);
            Assert.Contains("jumping to the position did not work", result);
        }
    }

    [Fact]
    public async Task The_fixed_receipt_code_is_not_applied_to_an_unrelated_viewer()
    {
        var plan = DocumentOpenPlanner.Plan("synthetic.pdf", 9, null, null, null, null,
            _ => "synthetic-viewer.exe", false, false);
        int shell = 0;
        string text = await DocumentOpenPlanner.OpenPlannedAsync(plan, "page 9",
            _ => Task.FromResult(DocumentOpenPlanner.OpenedWithoutPositionExitCode), () => shell++);
        Assert.Equal(1, shell);
        Assert.Contains("page 9", text);
        Assert.DoesNotContain("Opened read-only", text);
    }
}
