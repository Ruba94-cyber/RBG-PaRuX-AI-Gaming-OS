using PaRuX.Server.Knowledge;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReturnedDocumentGroupsTests
{
    private static KnowledgeHit Hit(long chunkId, string path = "source-a/report.pdf", long fileId = 12,
        string? hash = "first", bool previous = false, DocumentPosition? position = null) =>
        new(chunkId, path, "report.pdf", "excerpt", position ?? new DocumentPosition(Page: (int)chunkId), 1.0, "lexical")
        {
            IndexedFileId = fileId, IndexedFileHash = hash, IsPreviousIndexedVersion = previous
        };

    [Fact]
    public void Repeated_version_gets_one_random_token_in_original_rank_order()
    {
        var ranked = new[] { Hit(5), Hit(3, path: "source-b/report.pdf"), Hit(2), Hit(1, path: "source-b/report.pdf") };
        var first = ReturnedDocumentGroups.Create(ranked);
        var second = ReturnedDocumentGroups.Create(ranked);
        Assert.Equal(first[0], first[2]);
        Assert.Equal(first[1], first[3]);
        Assert.False(first[0] == first[1]);
        Assert.False(first[0] == second[0]);
        Assert.False(first[1] == second[1]);
        Assert.NotNull(DocumentSearchResultFilter.ParseReturnedDocumentGroup(first[0]));
        Assert.NotNull(DocumentSearchResultFilter.ParseReturnedDocumentGroup(first[1]));
        Assert.Equal(new long[] { 5, 3, 2, 1 }.AsEnumerable(), ranked.Select(x => x.ChunkId));
    }

    [Fact]
    public void Equal_names_do_not_cross_paths_source_file_versions_or_previous_state()
    {
        var ranked = new[] { Hit(1), Hit(2, path: "source-b/report.pdf"), Hit(3, fileId: 13),
            Hit(4, hash: "second"), Hit(5, previous: true), Hit(6, hash: null), Hit(7, fileId: 0) };
        foreach (var token in ReturnedDocumentGroups.Create(ranked)) Assert.Null(token);
    }

    [Fact]
    public void A_previous_version_can_only_group_with_its_own_previous_matches()
    {
        var ranked = new[] { Hit(1, previous: true), Hit(2), Hit(3, previous: true), Hit(4) };
        var tokens = ReturnedDocumentGroups.Create(ranked);
        Assert.NotNull(tokens[0]);
        Assert.NotNull(tokens[1]);
        Assert.Equal(tokens[0], tokens[2]);
        Assert.Equal(tokens[1], tokens[3]);
        Assert.False(tokens[0] == tokens[1]);
    }

    [Theory]
    [InlineData("source-a/REPORT.ZIP")]
    [InlineData("source-a/report.tar.gz")]
    [InlineData("source-a/report.7z")]
    public void Archives_with_typed_duplicate_names_or_unknown_members_do_not_get_tokens(string path)
    {
        var named = new DocumentPosition(Heading: "same heading") { ArchiveMemberPath = ["inner!literal/report.pdf"] };
        var ranked = new[] { Hit(1, path, position: named), Hit(2, path, position: named), Hit(3, path), Hit(4, path) };
        foreach (var token in ReturnedDocumentGroups.Create(ranked)) Assert.Null(token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("D772353755534D44B2C27ED3B7A24DDD")]
    [InlineData("d7723537-5553-4d44-b2c2-7ed3b7a24ddd")]
    [InlineData("not/a/token")]
    public void Older_or_invalid_wire_tokens_refuse_group_selection(string? raw)
    {
        Assert.Null(DocumentSearchResultFilter.ParseReturnedDocumentGroup(raw));
        Assert.True(DocumentSearchResultFilter.MatchesDocumentGroup(null, raw));
    }

    [Fact]
    public void Group_and_existing_text_filter_can_be_cleared_independently()
    {
        const string active = "d772353755534d44b2c27ed3b7a24ddd";
        const string other = "d772353755534d44b2c27ed3b7a24ddf";
        Assert.Equal(active, DocumentSearchResultFilter.ParseReturnedDocumentGroup(active));
        bool Visible(string? selected, string? row, string filter) =>
            DocumentSearchResultFilter.MatchesDocumentGroup(selected, row) &&
            DocumentSearchResultFilter.Matches("report.pdf", "p. 7", filter);
        Assert.True(Visible(active, active, "p. 7"));
        Assert.False(Visible(active, null, "p. 7"));
        Assert.False(Visible(active, other, "p. 7"));
        Assert.False(Visible(active, active, "p. 8"));
        Assert.True(Visible(active, active, ""));
        Assert.True(Visible(null, other, "p. 7"));
        Assert.False(Visible(null, other, "p. 8"));
    }

    [Fact]
    public void Windows_action_only_changes_current_visible_returned_rows()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        int start = view.IndexOf("button.Click += (_, _) =>", view.IndexOf("DocSearch_RestrictToDocument_Button", StringComparison.Ordinal), StringComparison.Ordinal);
        string action = view[start..view.IndexOf("restrictToGroup = button;", start, StringComparison.Ordinal)];
        Assert.Contains("!CanUseRow()", action);
        Assert.Contains("!ReferenceEquals(_displayedResults, displayed)", action);
        Assert.Contains("row.Card.Visibility == Visibility.Visible", action);
        Assert.Contains("< 2", action);
        Assert.Contains("_openFeedback.RetirePendingOpen()", action);
        Assert.Contains("ApplyReturnedResultFilter()", action);
        Assert.DoesNotContain("SearchAsync", action);
        Assert.DoesNotContain("DocumentOpener", action);
        Assert.DoesNotContain("KnowledgeClient", action);
        Assert.Contains("DocSearch_ClearDocumentFilter_Button", view);
    }
}
