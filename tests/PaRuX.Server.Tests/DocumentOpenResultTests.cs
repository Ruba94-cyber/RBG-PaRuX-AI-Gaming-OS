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
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Verified_position_never_retries_after_ambiguous_failure_even_if_click_or_core_retires(
        bool exception, bool retireCore)
    {
        const string where = "Results!B7";
        OpenPlan plan = DocumentOpenPlanner.Plan("synthetic.xlsx", null, "Results", "B7", null, null, _ => null, true, false);
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool currentClick = true, currentCore = true;
        int attempts = 0;
        Task<string> open = DocumentOpenPlanner.OpenVerifiedPositionAsync(plan, where, () => currentClick && currentCore, _ =>
        {
            attempts++;
            return completion.Task;
        }, italian: false);
        Assert.Equal(1, attempts);
        if (retireCore) currentCore = false; else currentClick = false;
        if (exception) completion.SetException(new InvalidOperationException("Synthetic uncertain result."));
        else completion.SetResult(1);
        string status = await open;
        Assert.Equal(1, attempts);
        Assert.Contains("may already have opened the file", status);
        Assert.Contains("No second open was requested", status);
        Assert.Contains(where, status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Verified_position_does_not_dispatch_shell_or_retired_click(bool unsupported)
    {
        OpenPlan plan = DocumentOpenPlanner.Plan("synthetic.xlsx", null, "Results", "B7", null, null, _ => null, !unsupported, false);
        string status = await DocumentOpenPlanner.OpenVerifiedPositionAsync(plan, "Results!B7",
            () => unsupported, _ => throw new Xunit.Sdk.XunitException("Unexpected dispatch."), italian: false);
        Assert.Contains("No positioned open was requested", status);
        Assert.Contains("requires separate confirmation", status);
    }

    [Fact]
    public async Task Verified_office_partial_receipt_says_read_only_without_claiming_a_jump()
    {
        OpenPlan plan = DocumentOpenPlanner.Plan("synthetic.pptx", null, null, null, 8, null, _ => null, false, true);
        string status = await DocumentOpenPlanner.OpenVerifiedPositionAsync(plan, "slide 8",
            () => true, _ => Task.FromResult(10), italian: false);
        Assert.Equal("Opened read-only, but could not jump to the citation. Look for: slide 8.", status);
    }

    [Fact]
    public void Verified_app_dispatch_is_separate_from_the_legacy_shell_and_excludes_macro_formats()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string opener = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "DocumentOpener.cs"));
        int entry = opener.IndexOf("internal static Task<string> OpenVerifiedPositionAsync", StringComparison.Ordinal);
        int port = opener.IndexOf("private static async Task<int> RunPositionedAsync", StringComparison.Ordinal);
        Assert.True(entry >= 0 && port > entry);
        string verified = opener[entry..port];
        Assert.Contains("extension is \".pdf\" or \".xlsx\" or \".pptx\"", verified);
        Assert.Contains("where, CanDispatch, RunPositionedAsync, italian", verified);
        Assert.DoesNotContain("UseShellExecute", verified);
        Assert.DoesNotContain("OpenPlannedAsync(", verified);
    }

}
