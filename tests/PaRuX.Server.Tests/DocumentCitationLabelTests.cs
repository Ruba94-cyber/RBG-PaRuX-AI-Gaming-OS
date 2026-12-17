using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentCitationLabelTests
{
    [Fact]
    public void Repeated_citations_from_one_group_remain_plain()
    {
        var labels = DocumentCitationLabels.ForReturnedRows([
            new("Notes, p. 3", "group-a"), new("Notes, p. 3", "group-a"),
            new("Notes, p. 5", "group-b")]);
        Assert.All(labels, label => Assert.Null(label));
    }

    [Fact]
    public void Colliding_citations_share_a_stable_number_for_each_known_source()
    {
        var labels = DocumentCitationLabels.ForReturnedRows([
            new("Notes, p. 3", "first-private-marker"), new("Notes, p. 3", "second-private-marker"),
            new("Other, p. 8", "second-private-marker"), new("Notes, p. 3", "first-private-marker"),
            new("Other, p. 8", "first-private-marker"), new("Unrelated", "first-private-marker")]);
        Assert.Equal(new DocumentCitationLabels.Qualifier?[]
        {
            new(1, true), new(2, true), new(2, true), new(1, true), new(1, true), null
        }, labels);
    }

    [Fact]
    public void Missing_group_uses_result_number_and_does_not_claim_a_distinct_source()
    {
        var labels = DocumentCitationLabels.ForReturnedRows([
            new("Unique", null), new("Notes, p. 3", null), new("Notes, p. 3", "group-a"),
            new("Notes, p. 3", ""), new("notes, p. 3", "group-b"), new(" ", null), new(" ", null)]);
        Assert.Equal(new DocumentCitationLabels.Qualifier?[]
        {
            null, new(2, false), new(1, true), new(4, false), null, null, null
        }, labels);
    }

    [Fact]
    public void View_displays_the_same_qualifier_in_comparison_and_copies_the_literal_citation()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        Assert.Contains("Text = displayCitation", view);
        Assert.Contains("new DocumentSearchExcerptComparison.Row(displayed, card, displayCitation", view);
        Assert.Contains("AddCitationCopyAction(item, hit.Citation, hit.IsPreviousIndexedVersion, CanUseRow);", view);
        Assert.Contains("DocumentSearchResultFilter.SearchableExcerpt(excerpt)", view);
    }
}
