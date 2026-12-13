using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class NamedDocumentScopeTests
{
    private static KnowledgeHit Hit(long id, string name, string text = "Lighthouse duration: four minutes.",
        bool previous = false, double? relevance = null, string? heading = null) =>
        new KnowledgeHit(id, $"fixtures/{id}/{name}", name, text, new DocumentPosition(Page: 1, Heading: heading),
            1.0, "lexical", relevance) { IsPreviousIndexedVersion = previous };

    [Theory]
    [InlineData("Explain duration in Luma report.pdf.", "Luma report.pdf")]
    [InlineData("Explain duration in luma-report.pdf.", "Luma-report.pdf")]
    [InlineData("Explain duration in Luma_report.pdf.", "Luma_report.pdf")]
    public void The_complete_filename_wins_over_a_suffix(string question, string exactName)
    {
        var older = Hit(1, "report.pdf", previous: true);
        var selected = Hit(2, exactName);
        var kept = DocumentChatPlanner.KeepNamedFiles(question, [older, selected]);
        Assert.Same(selected, Assert.Single(kept));
    }

    [Fact]
    public void A_later_independent_mention_does_not_disappear_under_a_longer_one()
    {
        var plain = Hit(1, "report.pdf");
        var longer = Hit(2, "Luma report.pdf");
        var unrelated = Hit(3, "overview.pdf");
        var kept = DocumentChatPlanner.KeepNamedFiles("Compare Luma report.pdf and report.pdf.", [plain, longer, unrelated]);
        Assert.Equal(new[] { plain, longer }, kept);
    }

    [Fact]
    public void A_filename_cannot_match_inside_another_extension()
    {
        var plain = Hit(1, "report.pdf");
        var unrelated = Hit(2, "notes.txt");
        var hits = new[] { plain, unrelated };
        // Preserve the established no-names fallback, without promoting
        // report.pdf as the specifically requested file.
        Assert.Same(hits, DocumentChatPlanner.KeepNamedFiles("Is report.pdf.backup indexed?", hits));
    }

    [Theory]
    [InlineData("Explain duration in luma report.pdf")]
    [InlineData("Explain duration in luma report.pdf.")]
    public void Confidence_from_a_suffix_file_cannot_ground_an_empty_requested_passage(string query)
    {
        var wrong = Hit(1, "report.pdf", previous: true, relevance: 9);
        var named = Hit(2, "luma report.pdf", "File: luma report.pdf", heading: "file name");
        Assert.False(DocumentChatPlanner.IsSufficient(query, [wrong,named]));
        var plan = DocumentChatPlanner.Plan(query, [wrong,named]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.Empty(plan.Hits);
        Assert.Empty(plan.Citations);
    }

    [Theory]
    [InlineData("Explain duration in Luma report.pdf")]
    [InlineData("Explain duration in Luma report.pdf.")]
    public void A_positive_named_passage_does_not_cite_the_retained_suffix_hit(string question)
    {
        var wrong = Hit(1, "report.pdf", "Duration: fifty minutes.", previous: true, relevance: 1);
        var named = Hit(2, "Luma report.pdf", "Duration: four minutes.", relevance: 1);
        var plan = DocumentChatPlanner.Plan(question, [wrong,named]);
        Assert.Equal(DocumentChatKind.NeedsModel, plan.Kind);
        Assert.Same(named, Assert.Single(plan.Hits));
        Assert.Equal(named.Citation, Assert.Single(plan.Citations));
    }
}
