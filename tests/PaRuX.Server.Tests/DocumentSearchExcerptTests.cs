using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchExcerptTests
{
    [Theory]
    [InlineData("switch operating at a safe café", "cafe\u0301 switch", true)]
    [InlineData("switch operating at a safe café", "cafe\u0301\tswitch", true)]
    [InlineData("switch operating at a safe café", "switch boiler", false)]
    [InlineData("safe café and filter", "cafe filter", false)]
    [InlineData("switch 2 and filter", "switch-2 filter", false)]
    [InlineData("both terms", "   ", true)]
    public void Every_term_must_match_in_the_same_returned_excerpt(string excerpt, string query, bool expected)
    {
        Assert.Equal(expected, DocumentSearchResultFilter.MatchesExcerpt(
            DocumentSearchExcerpt.FromReturnedText(excerpt), query, allTerms: true));
    }

    [Fact]
    public void Multiple_filters_reuse_only_the_bounded_excerpt_and_agree_with_phrase_and_term_modes()
    {
        var shown = DocumentSearchExcerpt.FromReturnedText("valve cafe\u0301 " + new string('x', 4100) + " hidden");
        var entry = new DocumentSearchResultFilter.SearchableExcerpt(shown);
        Assert.True(new DocumentSearchResultFilter.ExcerptQuery("café valve", true).Matches(entry));
        Assert.False(new DocumentSearchResultFilter.ExcerptQuery("café valve", false).Matches(entry));
        Assert.False(new DocumentSearchResultFilter.ExcerptQuery("… hidden", true).Matches(entry));
        Assert.False(new DocumentSearchResultFilter.ExcerptQuery(new string('x', 201), true).Matches(entry));
        Assert.True(new DocumentSearchResultFilter.ExcerptQuery("  ", true).Matches(entry));
    }

    [Fact]
    public void Retyping_a_filter_reuses_prepared_text_for_50_returned_excerpts()
    {
        string prefix = string.Concat(Enumerable.Repeat("cafe\u0301 ", 200));
        var rows = Enumerable.Range(0, 50)
            .Select(i => new DocumentSearchResultFilter.SearchableExcerpt(
                DocumentSearchExcerpt.FromReturnedText(prefix + (i % 2 == 0 ? "motor" : "valve")))).ToArray();
        string[] queries = ["cafe\u0301 motor", "café valve"];
        Assert.Equal(25, Scan(queries[0]));
        Assert.Equal(25, Scan(queries[1]));
        long start = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < 60; i++) total += Scan(queries[i % 2]);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"60 prepared excerpt filter passes x 50 rows: {bytes} managed bytes");
        Assert.Equal(1500, total);
        // Far above the measured cost of 60 small queries, but below even one
        // re-normalization of every decomposed excerpt in each pass.
        Assert.InRange(bytes, 0, 128_000);

        int Scan(string text)
        {
            var query = new DocumentSearchResultFilter.ExcerptQuery(text, true);
            int matches = 0;
            foreach (var row in rows) if (query.Matches(row)) matches++;
            return matches;
        }
    }

    [Fact]
    public void All_terms_does_not_change_phrase_mode_or_allow_clipped_words()
    {
        var separated = DocumentSearchExcerpt.FromReturnedText("valve is open after the pump");
        Assert.False(DocumentSearchResultFilter.MatchesExcerpt(separated, "pump valve"));
        Assert.True(DocumentSearchResultFilter.MatchesExcerpt(separated, "pump valve", allTerms: true));
        var clipped = DocumentSearchExcerpt.FromReturnedText("valve " + new string('x', 5000) + " pump");
        Assert.False(DocumentSearchResultFilter.MatchesExcerpt(clipped, "valve pump", allTerms: true));
    }

    [Fact]
    public void A_short_excerpt_needs_no_expansion()
    {
        var preview = DocumentSearchExcerpt.FromReturnedText("fixture");
        Assert.Equal("fixture", preview.Summary);
        Assert.Null(preview.Expanded);
    }

    [Fact]
    public void Expansion_is_only_a_bounded_part_of_the_original_returned_text()
    {
        string returned = new string('a', 319) + "😀" + new string('b', 4100);
        var preview = DocumentSearchExcerpt.FromReturnedText(returned);
        Assert.Equal(returned[..319] + "…", preview.Summary);
        Assert.Equal(returned[..4096] + "…", preview.Expanded);
        Assert.Contains("😀", preview.Expanded);
    }

    [Fact]
    public void Full_excerpt_limit_does_not_split_a_surrogate_pair()
    {
        string returned = new string('a', 4095) + "😀" + "b";
        var preview = DocumentSearchExcerpt.FromReturnedText(returned);
        Assert.Equal(new string('a', 4095) + "…", preview.Expanded);
    }

    [Theory]
    [InlineData("consegna del caffè", "CAFFÈ", true)]
    [InlineData("consegna del caffè", "caffe", false)]
    [InlineData("budget [9]", "[9]", true)]
    [InlineData("budget finale", "budget.*", false)]
    [InlineData("budget finale", "  ", true)]
    [InlineData("budget … finale", "…", true)]
    public void Excerpt_filter_matches_only_literal_returned_text(string excerpt, string query, bool expected) =>
        Assert.Equal(expected, DocumentSearchResultFilter.MatchesExcerpt(DocumentSearchExcerpt.FromReturnedText(excerpt), query));

    [Fact]
    public void Expanded_preview_is_searchable_but_extra_bytes_and_synthetic_marker_are_not()
    {
        var shown = DocumentSearchExcerpt.FromReturnedText(new string('x', 350) + "milestone"
            + new string('x', 3900) + "hidden end");
        Assert.DoesNotContain("milestone", shown.Summary);
        Assert.True(DocumentSearchResultFilter.MatchesExcerpt(shown, "milestone"));
        Assert.False(DocumentSearchResultFilter.MatchesExcerpt(shown, "hidden end"));
        Assert.False(DocumentSearchResultFilter.MatchesExcerpt(shown, "…"));
        Assert.False(DocumentSearchResultFilter.MatchesExcerpt(shown, new string('x', 201)));
    }

    [Fact]
    public void A_retired_or_hidden_result_cannot_expand()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var first = feedback.BeginResults();
        Assert.True(feedback.IsDisplayed(first));
        feedback.Suspend();
        Assert.False(feedback.IsDisplayed(first));
        feedback.Resume();
        Assert.True(feedback.IsDisplayed(first));
        var latest = feedback.BeginResults();
        Assert.False(feedback.IsDisplayed(first));
        Assert.True(feedback.IsDisplayed(latest));
        feedback.RetireResults();
        Assert.False(feedback.IsDisplayed(latest));
    }
}
