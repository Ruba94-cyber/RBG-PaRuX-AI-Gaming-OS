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
