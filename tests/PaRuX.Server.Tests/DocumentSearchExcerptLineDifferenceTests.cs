using PaRuX.Server;
using PaRuX.Server.Knowledge;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchExcerptLineDifferenceTests
{
    [Fact]
    public void Literal_alignment_keeps_labels_and_physical_lines_in_each_returned_excerpt()
    {
        var review = Compare("same\r\nA value\nagain\r\nfinish", "same\nB value\r\nagain\nfinish\nextra");
        Assert.Equal(DocumentSearchExcerptLineDifference.Outcome.Compared, review.Outcome);
        Assert.Equal(new DocumentSearchExcerptLineDifference.ChangedLine[]
        {
            new(true, 2, "A value"), new(false, 2, "B value"), new(false, 5, "extra")
        }, review.Lines);
        Assert.Equal(0, review.AdditionalChanges);
    }

    [Fact]
    public void Changed_line_endings_are_not_text_differences_but_whitespace_and_unicode_are_literal()
    {
        Assert.Empty(Compare("same\nline\n", "same\r\nline\r").Lines);
        var review = Compare("same\n\t👩‍🔬", "same\n 👩‍🔬");
        Assert.Equal(new DocumentSearchExcerptLineDifference.ChangedLine[]
        {
            new(true, 2, "\t👩‍🔬"), new(false, 2, " 👩‍🔬")
        }, review.Lines);
        Assert.Single(Compare("same\n", "same").Lines, row => row.FromFirst && row.LineNumber == 2 && row.Text == "");
        Assert.Equal(2, Compare("Café", "Cafe\u0301").Lines.Count);
    }

    [Fact]
    public void Clipped_or_invalid_text_is_never_certified_equal_and_output_is_bounded()
    {
        string clipped = new('x', 4097);
        Assert.Equal(DocumentSearchExcerptLineDifference.Outcome.ClippedExcerpt, Compare(clipped, clipped).Outcome);
        Assert.Equal(DocumentSearchExcerptLineDifference.Outcome.UnsupportedText, Compare("x\uD800", "x\uD800").Outcome);
        Assert.Equal(DocumentSearchExcerptLineDifference.Outcome.UnsupportedText, Compare("one\u2028two", "one\u2028two").Outcome);
        Assert.Equal(DocumentSearchExcerptLineDifference.Outcome.TooManyLines,
            Compare(string.Join("\n", Enumerable.Repeat("x", 129)), "x").Outcome);
        var limit = Compare(string.Join("\n", Enumerable.Repeat("left", 128)), string.Join("\n", Enumerable.Repeat("right", 128)));
        const int shown = DocumentSearchExcerptLineDifference.MaximumDisplayedChangesPerSide;
        Assert.Equal(2 * shown, limit.Lines.Count);
        Assert.Equal(256 - limit.Lines.Count, limit.AdditionalChanges);
        Assert.All(limit.Lines.Take(shown), row => Assert.True(row.FromFirst)); // deterministic A-before-B tie
        Assert.All(limit.Lines.Skip(shown), row => Assert.False(row.FromFirst)); // neither excerpt can hide all of the other
    }

    [Fact]
    public void Review_requires_exact_both_visible_selections_in_order_without_modifying_them()
    {
        var feedback = new DocumentSearchOpenFeedback();
        var shown = feedback.BeginResults();
        var pair = new DocumentSearchExcerptComparison();
        var a = new DocumentSearchExcerptComparison.Row(shown, new object(), "A", DocumentSearchExcerpt.FromReturnedText("First"), false);
        var b = new DocumentSearchExcerptComparison.Row(shown, new object(), "B", DocumentSearchExcerpt.FromReturnedText("Second"), true);
        Assert.True(pair.TryAdd(shown, a, _ => true));
        Assert.True(pair.TryAdd(shown, b, _ => true));
        Assert.NotNull(pair.ReviewLineDifferences(shown, a, b, _ => true));
        Assert.Null(pair.ReviewLineDifferences(shown, a with { }, b, _ => true));
        Assert.Null(pair.ReviewLineDifferences(shown, b, a, _ => true));
        Assert.Null(pair.ReviewLineDifferences(shown, a, b, card => !ReferenceEquals(card, b.Card)));
        Assert.Null(pair.ReviewLineDifferences(feedback.BeginResults(), a, b, _ => true));
        Assert.Equal((a, b), pair.RetainVisible(shown, _ => true)); // read path never changes the exact selection
    }

    [Fact]
    public async Task Returned_ordinary_text_passages_are_compared_after_the_fixture_files_are_gone()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-line-review-");
        string source = temp.CreateSubdirectory("ordinary-source").FullName;
        string firstPath = Path.Combine(source, "first.txt"), secondPath = Path.Combine(source, "second.txt");
        string db = Path.Combine(temp.FullName, "knowledge.db");
        try
        {
            await File.WriteAllTextAsync(firstPath, "Spectrometer commissioning\nCalibrate with a ceramic plate.\nRecord the reading.");
            await File.WriteAllTextAsync(secondPath, "Spectrometer commissioning\nCalibrate with a copper plate.\nRecord the reading.");
            using var index = new KnowledgeIndex(db) { GamingActive = () => false };
            await index.IndexFolderAsync("fixture-source", source);
            var results = index.Search("Spectrometer", KnowledgeSearchMode.Keyword, topK: 10);
            var hitA = Assert.Single(results, hit => hit.FileName == "first.txt");
            var hitB = Assert.Single(results, hit => hit.FileName == "second.txt");
            Assert.Contains("ceramic", hitA.Text);
            Assert.Contains("copper", hitB.Text);
            Assert.Contains("\n", hitA.Text);
            Assert.Contains("\n", hitB.Text);
            Assert.True(File.Exists(db));

            // The UI can only see these two immutable returned values. It cannot
            // open these removed originals or substitute another indexed result.
            File.Delete(firstPath);
            File.Delete(secondPath);
            var shown = new DocumentSearchOpenFeedback.ResultList();
            var first = new DocumentSearchExcerptComparison.Row(shown, new object(), "first.txt",
                DocumentSearchExcerpt.FromReturnedText(hitA.Text), false);
            var second = new DocumentSearchExcerptComparison.Row(shown, new object(), "second.txt",
                DocumentSearchExcerpt.FromReturnedText(hitB.Text), false);
            var comparison = new DocumentSearchExcerptComparison();
            Assert.True(comparison.TryAdd(shown, first, _ => true));
            Assert.True(comparison.TryAdd(shown, second, _ => true));
            var review = Assert.IsType<DocumentSearchExcerptLineDifference.Review>(
                comparison.ReviewLineDifferences(shown, first, second, _ => true));
            Assert.Equal(DocumentSearchExcerptLineDifference.Outcome.Compared, review.Outcome);
            Assert.Contains(review.Lines, row => row.FromFirst && row.Text.Contains("ceramic"));
            Assert.Contains(review.Lines, row => !row.FromFirst && row.Text.Contains("copper"));
            Assert.DoesNotContain(review.Lines, row => row.Text.Contains("Record the reading") && row.Text == "Record the reading.");
            Assert.Equal((first, second), comparison.RetainVisible(shown, _ => true));
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(db);
            temp.Delete(recursive: true);
        }
    }

    private static DocumentSearchExcerptLineDifference.Review Compare(string a, string b) =>
        DocumentSearchExcerptLineDifference.Build(DocumentSearchExcerpt.FromReturnedText(a), DocumentSearchExcerpt.FromReturnedText(b));
}
