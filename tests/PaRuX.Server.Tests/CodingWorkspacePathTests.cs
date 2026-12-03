using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingWorkspacePathTests
{
    [WindowsWorkspacePathTheory]
    // Live test: the code-folder picker stored the git metadata folder as the coding workspace.
    [InlineData(@"C:\work\cart-repo\.git\hooks", @"C:\work\cart-repo")]
    [InlineData(@"C:\work\cart-repo\.git", @"C:\work\cart-repo")]
    [InlineData(@"C:\work\cart-repo\.GIT\refs\heads", @"C:\work\cart-repo")]
    [InlineData(@"D:\.git\objects", @"D:\")]
    [InlineData(@"C:\work\cart-repo", @"C:\work\cart-repo")]
    [InlineData(@"C:\work\cart-repo\src\.github\workflows", @"C:\work\cart-repo\src\.github\workflows")] // .github is not .git
    [InlineData("  ", "")]
    public void Git_metadata_folders_resolve_to_their_working_tree(string input, string expected) =>
        Assert.Equal(expected, CodingWorkspacePath.Normalize(input));

    [Theory]
    [InlineData(".git", null)]
    [InlineData(".git", "objects")]
    [InlineData(".GIT", "refs")]
    public void Host_native_git_metadata_paths_resolve_to_their_owned_working_tree(string metadata, string? child)
    {
        string workspace = Path.Combine(Path.GetTempPath(), "parux-workspace-fixture", "cart-repo");
        string selected = Path.Combine(workspace, metadata);
        if (child is not null) selected = Path.Combine(selected, child);
        Assert.Equal(workspace, CodingWorkspacePath.Normalize(selected));
    }

    [Fact]
    public void A_host_native_github_folder_is_not_git_metadata()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "parux-workspace-fixture", "cart-repo");
        string selected = Path.Combine(workspace, "src", ".github", "workflows");
        Assert.Equal(selected, CodingWorkspacePath.Normalize(selected));
        Assert.Equal(workspace, CodingWorkspacePath.Normalize(workspace));
        Assert.Equal("", CodingWorkspacePath.Normalize("  "));
    }

    private sealed class WindowsWorkspacePathTheoryAttribute : TheoryAttribute
    {
        public WindowsWorkspacePathTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows separator semantics for the original literal paths.";
        }
    }
}
