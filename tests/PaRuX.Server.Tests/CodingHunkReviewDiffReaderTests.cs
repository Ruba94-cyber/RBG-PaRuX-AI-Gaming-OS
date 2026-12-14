using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingHunkReviewDiffReaderTests
{
    [Fact]
    public void Git_name_only_zero_list_is_parsed_without_losing_last_path()
    {
        IReadOnlyList<string>? parsed = CodingHunkReviewDiffReader.ParsePathList(
            "src/Agent.cs\0tests/AgentTests.cs\0");
        Assert.Equal(new[] { "src/Agent.cs", "tests/AgentTests.cs" }, parsed);
        Assert.Empty(CodingHunkReviewDiffReader.ParsePathList("")!);
    }

    [Theory]
    [InlineData("../escape.cs")]
    [InlineData("src/../escape.cs")]
    [InlineData("/root/source.cs")]
    [InlineData("C:/source.cs")]
    [InlineData("src\\source.cs")]
    [InlineData(".git/config")]
    [InlineData("src/.git/config")]
    [InlineData("two words.cs")]
    [InlineData("tab\tpath.cs")]
    [InlineData("a//b.cs")]
    [InlineData("src./ordinary.cs")]
    [InlineData("src/ordinary.cs.")]
    public void Untrusted_paths_are_rejected_before_git_execution(string path) =>
        Assert.False(CodingHunkReviewDiffReader.SafePath(path));

    [Theory]
    [InlineData("src/[draft].cs")]
    [InlineData("src/draft.cs")]
    [InlineData("-notes.cs")]
    public void Diff_command_passes_one_root_anchored_literal_argument(string path)
    {
        Assert.Equal(new[] { "--no-renames", "--unified=3", "HEAD", "--", ":(top,literal)" + path },
            CodingHunkReviewDiffReader.ExactFileDiffArguments(path));
        Assert.Equal(path, Assert.Single(CodingHunkReviewDiffReader.ParsePathList(path + "\0")!));
    }

    [Fact]
    public void Ordinary_space_names_need_full_review_but_independent_files_remain_selectable()
    {
        const string listing = "src/Parser.cs\0My Project/notes.cs\0docs/review notes.md\0tests/ParserTests.cs\0";
        Assert.Equal(new[] { "src/Parser.cs", "tests/ParserTests.cs" }, CodingHunkReviewDiffReader.ParsePathList(listing));
        Assert.Empty(CodingHunkReviewDiffReader.ParsePathList("My Project/notes.cs\0")!);
        Assert.False(CodingHunkReviewDiffReader.SafePath("My Project/notes.cs"));
        Assert.Null(CodingHunkReviewDiffReader.ExactFileDiffArguments("My Project/notes.cs"));
    }

    [Theory]
    [InlineData("src/leading/ name.cs")]
    [InlineData("src/trailing.cs ")]
    [InlineData("src/tab\tpath.cs")]
    [InlineData("src/non\u00a0breaking.cs")]
    [InlineData("src/.git/My Project.txt")]
    [InlineData("src/NUL .txt")]
    [InlineData("My Project/COM8.txt")]
    [InlineData("src/file space?.txt")]
    [InlineData("src/../My Project.txt")]
    [InlineData("src/normal.cs ")]
    [InlineData("SRC/NORMAL.CS")]
    [InlineData("my project/notes.CS")]
    public void Potentially_invalid_or_ambiguous_names_still_refuse_the_whole_listing(string name)
    {
        const string listing = "src/normal.cs\0My Project/notes.cs\0";
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList(listing + name + "\0"));
    }

    [Fact]
    public void Literal_scope_does_not_make_an_unsafe_path_reviewable()
    {
        Assert.Null(CodingHunkReviewDiffReader.ExactFileDiffArguments("../[draft].cs"));
        Assert.Null(CodingHunkReviewDiffReader.ExactFileDiffArguments(":(glob)src/[draft].cs"));
    }

    [Fact]
    public void Malformed_truncated_oversized_and_duplicate_path_lists_fail_closed()
    {
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList(null));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList("src/file.cs"));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList("src/file.cs\0src/file.cs\0"));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList("src/file.cs\0SRC/File.cs\0"));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList("src/file.cs\0\0tests/other.cs\0"));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList("src/file.cs\0\0"));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList("\0"));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList(
            string.Join("", Enumerable.Range(0, 101).Select(i => "src/f" + i + ".cs\0"))));
        Assert.Null(CodingHunkReviewDiffReader.ParsePathList(new string('a', 65_537) + "\0"));
    }

    [Fact]
    public async Task Missing_worktree_cannot_be_mistaken_for_a_clean_verified_diff()
    {
        var listing = await CodingHunkReviewDiffReader.ChangedPathsAsync(
            Path.Combine(Path.GetTempPath(), "parux-missing-worktree-"
                + Guid.NewGuid().ToString("N")), CancellationToken.None);
        Assert.Null(listing);
        var attempt = await CodingHunkReviewDiffReader.ReadAsync(
            Path.Combine(Path.GetTempPath(), "parux-missing-worktree-"
                + Guid.NewGuid().ToString("N")), "src/test.cs", CancellationToken.None);
        Assert.False(attempt.Ready);
        Assert.Null(attempt.Diff);
    }
}
