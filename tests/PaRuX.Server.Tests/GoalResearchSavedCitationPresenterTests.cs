using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchSavedCitationPresenterTests
{
    private const string Quote = "This exact line is a saved source excerpt.";
    private static readonly Guid Run = new("731d9493-5046-42db-9bbb-5d22f70e4d14");
    private static readonly DateTimeOffset Retrieved = new(2026, 12, 9, 8, 41, 12, TimeSpan.FromHours(1));

    private static GoalResearchSavedDraft Draft(int sourceIndex = 1, Guid? run = null) =>
        new(run ?? Run, "ready", Evidence: [new(sourceIndex, Quote)]);

    private static GoalResearchSavedCollection Collection(GoalResearchDeclaredPublication? publication = null,
        string excerpt = Quote, DateTimeOffset? retrieved = null, string url = "https://fixture.invalid/path") =>
        new(Run, Retrieved, new([new(url, "Fixture", excerpt, false,
            retrieved ?? Retrieved, publication)], 1, 0, 0, 0));

    private static string Present(GoalResearchSavedDraft draft, GoalResearchSavedCollection collection, int evidenceId = 1,
        bool italian = false, IReadOnlyList<string>? hosts = null) =>
        GoalResearchSavedCollectionPresenter.PresentSavedCitation(draft, collection, evidenceId, hosts ?? ["fixture.invalid"], italian);

    [Fact]
    public void Day_precision_is_not_invented_as_a_time_and_retrieval_is_separate()
    {
        string line = Present(Draft(), Collection(new("2026-12-01", "date")));
        Assert.Contains("Source 1: " + Quote, line);
        Assert.Contains("Publisher-declared publication (unverified): 2026-12-01\n", line);
        Assert.Contains("Retrieved (not the publication date): 2026-12-09 07:41:12 UTC", line);
    }

    [Fact]
    public void Exact_publisher_timestamp_remains_unverified_and_uses_utc()
    {
        string line = Present(Draft(), Collection(new("2026-12-04T10:11:12.1234000Z", "instant")), italian: true);
        Assert.Contains("Pubblicazione dichiarata dalla fonte (non verificata): 2026-12-04 10:11:12.1234000 UTC", line);
        Assert.Contains("Consultata (non è la data di pubblicazione): 2026-12-09 07:41:12 UTC", line);
    }

    [Theory]
    [InlineData("2026-12-11", "date")]
    [InlineData("2026-12-09T08:41:12.0000000Z", "instant")]
    [InlineData("2026-12-04T10:11:12.0000000", "instant")]
    [InlineData("private value", "instant")]
    [InlineData("2026-12-01", "unknown")]
    public void Invalid_or_future_metadata_is_not_substituted_from_fetch_time(string value, string precision)
    {
        string line = Present(Draft(), Collection(new(value, precision)));
        Assert.Contains("Publisher-declared publication date unavailable or ambiguous.", line);
        Assert.Contains("Retrieved (not the publication date): 2026-12-09 07:41:12 UTC", line);
        Assert.DoesNotContain(value, line);
    }

    [Fact]
    public void Missing_timestamps_do_not_show_default_dates()
    {
        Assert.Contains("Retrieval time unavailable.", Present(Draft(), Collection(retrieved: default(DateTimeOffset))));
        Assert.DoesNotContain("0001-", Present(Draft(), Collection(retrieved: default(DateTimeOffset))));
    }

    [Fact]
    public void Wrong_run_out_of_range_and_nonordinal_excerpt_never_borrow_a_source_or_date()
    {
        var collection = Collection(new("2026-12-01", "date"));
        const string expected = "Saved citation could not be matched to this run’s source excerpt.";
        Assert.Equal(expected, Present(Draft(run: Guid.NewGuid()), collection));
        Assert.Equal(expected, Present(Draft(run: Guid.Empty), collection));
        Assert.Equal(expected, Present(Draft(sourceIndex: 2), collection));
        Assert.Equal(expected, Present(Draft(), collection, evidenceId: 2));
        Assert.Equal(expected, Present(Draft(), Collection(excerpt: Quote.ToUpperInvariant())));
    }

    [Fact]
    public void The_literal_url_and_quote_are_reviewed_together_as_the_same_saved_source()
    {
        const string exact = "https://fixture.invalid/a%20b?item=7";
        var result = Present(Draft(), Collection(url: exact), italian: true);
        Assert.Contains(Quote, result);
        Assert.Contains("\nIndirizzo della fonte salvato: " + exact, result);
        Assert.DoesNotContain(exact, Present(Draft(run: Guid.NewGuid()), Collection(url: exact)));
        Assert.DoesNotContain(exact, Present(Draft(), Collection(excerpt: Quote.ToUpperInvariant(), url: exact)));
    }

    [Theory]
    [InlineData("http://fixture.invalid/unsafe")]
    [InlineData("https://sub.fixture.invalid/nested")]
    [InlineData("https://fixture.invalid.evil.invalid/suffix")]
    [InlineData("https://fixture.invalid@evil.invalid/userinfo")]
    [InlineData("https://@fixture.invalid/empty")]
    [InlineData("https://fixture.invalid:444/odd")]
    [InlineData("https://fixture.invalid/path#fragment")]
    [InlineData("https://fixture.invalid/path\nheader")]
    [InlineData("https://fixture.invalid/path\u202e")]
    [InlineData("https://fixture.invalid\\path")]
    [InlineData("https://fixture.invalid/../mutated")]
    public void Unsafe_urls_are_not_rendered_but_do_not_erase_a_valid_quote(string unsafeUrl)
    {
        string line = Present(Draft(), Collection(url: unsafeUrl));
        Assert.Contains(Quote, line);
        Assert.Contains("Saved HTTPS address could not be confirmed.", line);
        Assert.DoesNotContain(unsafeUrl, line);
    }

    [Fact]
    public void Approved_scope_is_exact_and_not_inferred_from_the_excerpt()
    {
        var collection = Collection();
        Assert.DoesNotContain("https://", Present(Draft(), collection, hosts: []));
        Assert.DoesNotContain("https://", Present(Draft(), collection, hosts: ["elsewhere.invalid"]));
        Assert.DoesNotContain("https://", Present(Draft(), collection, hosts: ["fixture.invalid", "fixture.invalid"]));
        Assert.DoesNotContain("https://", Present(Draft(), Collection(url: "https://127.0.0.1/path"), hosts: ["127.0.0.1"]));
        Assert.DoesNotContain("https://", Present(Draft(), Collection(url: "https://fixture.local/path"), hosts: ["fixture.local"]));
        Assert.Contains("https://fixture.invalid/path", Present(Draft(), collection, hosts: ["other.invalid", "fixture.invalid"]));
    }

    [Fact]
    public void Desktop_binds_inline_citations_to_the_same_saved_collection_without_fetching()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int renderer = view.IndexOf("void RenderResultContent(GoalResearchSavedCollection collection", StringComparison.Ordinal);
        Assert.True(renderer >= 0);
        string rendered = view[renderer..view.IndexOf("if (details.LastCollection is", renderer, StringComparison.Ordinal)];
        Assert.Contains("AddDraftResult(draft, collection, approval.Scope.ApprovedHosts, AddContent)", rendered);
        Assert.Contains("PresentSavedCitation(draft, collection, id, approvedHosts, italian)", view);
        Assert.Contains("PresentSavedSourceAddress(page.Url, approval.Scope.ApprovedHosts", view);
        Assert.Contains("Saved citation references are unavailable.", view);
    }
}
