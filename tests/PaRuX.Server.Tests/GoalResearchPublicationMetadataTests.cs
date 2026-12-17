using PaRuX.Server.Workflow;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchPublicationMetadataTests
{
    private static readonly DateTimeOffset Retrieved = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("<meta property='article:published_time' content='2026-12-02T18:15:00+02:00'>", "2026-12-02T16:15:00.0000000Z", "instant")]
    [InlineData("<META CONTENT='2026-12-01' ITEMPROP='datePublished' />", "2026-12-01", "date")]
    [InlineData("<meta content='2026-12-02T16:15:00Z' property='article:published_time'><meta itemprop='datePublished' content='2026-12-02T18:15:00+02:00'>", "2026-12-02T16:15:00.0000000Z", "instant")]
    [InlineData("<meta property='article:published_time' content='2026-12-0&#50;'>", "2026-12-02", "date")]
    [InlineData("<meta itemprop='datePublished' content='2026-12-02'><meta property='article:published_time' content='2026-12-02T18:15:00+02:00'>", "2026-12-02", "date")]
    [InlineData("<meta property='article:published_time' content='2026-12-02T18:15:00+02:00'><meta itemprop='datePublished' content='2026-12-02'>", "2026-12-02", "date")]
    public void Reads_only_canonical_explicit_publication(string head, string value, string precision)
    {
        var date = GoalResearchPublicationMetadata.Read("<!doctype html><html><head>" + head + "</head><body>Article</body></html>", Retrieved, default);
        Assert.NotNull(date);
        Assert.Equal(value, date!.Value);
        Assert.Equal(precision, date.Precision);
        Assert.Equal(date, GoalResearchPublicationMetadata.Parse(date.Value, Retrieved));
    }

    [Theory]
    [InlineData("<meta property='article:modified_time' content='2026-12-01'>")]
    [InlineData("<meta name='date' content='2026-12-01'>")]
    [InlineData("<!-- <meta property='article:published_time' content='2026-12-01'> -->")]
    [InlineData("<script>var text = \"<meta property='article:published_time' content='2026-12-01'>\";</script>")]
    [InlineData("<title><meta itemprop='datePublished' content='2026-12-01'></title>")]
    [InlineData("<noscript><meta itemprop='datePublished' content='2026-12-01'></noscript>")]
    [InlineData("<meta x=\"property='article:published_time' content='2026-12-01'\">")]
    [InlineData("<meta property='article:published_time' content='2026-12-01'><meta itemprop='datePublished' content='2026-12-02'>")]
    [InlineData("<meta itemprop='datePublished' content='2026-12-06'>")]
    [InlineData("<meta itemprop='datePublished' content='2026-12-05T12:00:01Z'>")]
    [InlineData("<meta itemprop='datePublished' content='2026-12-05T11:00:00'>")]
    [InlineData("<meta itemprop='datePublished' content='2026-12-05T11:00:00-00:00'>")]
    [InlineData("<meta itemprop='datePublished' content='2026-02-31'>")]
    [InlineData("<meta itemprop='datePublished' content='2026-12-01' content='2026-12-02'>")]
    [InlineData("<meta itemprop='datePublished' content='2026-12-02'><meta property='article:published_time' content='2026-12-02T00:15:00+02:00'>")]
    [InlineData("<meta property='article:published_time' content='2026-12-02T09:00:00Z'><meta itemprop='datePublished' content='2026-12-02'><meta property='article:published_time' content='2026-12-02T10:00:00Z'>")]
    public void Does_not_invent_publication_from_other_markup_or_ambiguous_values(string head) =>
        Assert.Null(GoalResearchPublicationMetadata.Read("<html><head>" + head + "</head><body>Article</body></html>", Retrieved, default));

    [Fact]
    public void Body_metadata_and_unclosed_or_overlarge_head_are_not_used()
    {
        const string meta = "<meta itemprop='datePublished' content='2026-12-01'>";
        Assert.Null(GoalResearchPublicationMetadata.Read("<html><head></head><body>" + meta + "</body></html>", Retrieved, default));
        Assert.Null(GoalResearchPublicationMetadata.Read("<html><head>" + meta + "<body>Article</body></html>", Retrieved, default));
        Assert.Null(GoalResearchPublicationMetadata.Read("<html><head>" + meta + "<script>" + new string('x', 100 * 1024) + "</script></head>", Retrieved, default));
    }
    [Theory]
    [InlineData("2026-11-07T09:59:59.9999999Z", true, false)]
    [InlineData("2026-11-07T10:00:00Z", true, false)]
    [InlineData("2026-11-07T10:00:00.0000001Z", false, false)]
    [InlineData("2026-11-09T13:59:59.9999999Z", false, false)]
    [InlineData("2026-11-09T14:00:00Z", false, true)]
    [InlineData("2026-11-09T14:00:00.0000001Z", false, true)]
    public void Unzoned_date_uses_both_inclusive_start_and_exclusive_end_cutoffs(
        string cutoff, bool certainlyRecent, bool certainlyOlder)
    {
        var page = new GoalResearchPage("https://one.example.com/article", "Fixture", "Test excerpt.",
            false, Retrieved, new("2026-11-08", "date"));
        var instant = DateTimeOffset.Parse(cutoff, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(certainlyRecent, GoalResearchPublicationMetadata.IsCertainlyAtOrAfter(page, instant));
        Assert.Equal(certainlyOlder, GoalResearchPublicationMetadata.IsCertainlyBefore(page, instant));
        Assert.Equal(new DateTimeOffset(2026, 11, 8, 0, 0, 0, TimeSpan.Zero),
            GoalResearchPublicationMetadata.LowerBoundUtc(page));
    }

    [Theory]
    [InlineData("2026-11-08T11:59:59.9999999Z", true, false)]
    [InlineData("2026-11-08T12:00:00Z", true, false)]
    [InlineData("2026-11-08T12:00:00.0000001Z", false, true)]
    public void A_verified_zoned_instant_has_no_uncertainty_envelope(
        string cutoff, bool certainlyRecent, bool certainlyOlder)
    {
        var published = GoalResearchPublicationMetadata.Parse("2026-11-08T14:00:00+02:00", Retrieved);
        var page = new GoalResearchPage("https://one.example.com/article", "Fixture", "Test excerpt.",
            false, Retrieved, published);
        var instant = DateTimeOffset.Parse(cutoff, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(certainlyRecent, GoalResearchPublicationMetadata.IsCertainlyAtOrAfter(page, instant));
        Assert.Equal(certainlyOlder, GoalResearchPublicationMetadata.IsCertainlyBefore(page, instant));
    }

}
