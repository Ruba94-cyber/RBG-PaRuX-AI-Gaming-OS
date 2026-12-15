using Xunit;
using PaRuX.Services;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoCalculatedMarksUndoTests
{
    [Fact]
    public void Undo_restores_exact_reviewed_text_only_from_the_exact_replacement_and_timeline()
    {
        TimeSpan duration = TimeSpan.FromSeconds(30);
        var undo = ChatVideoCalculatedMarksUndo.Capture(duration, "1,50", "03.750", "0.000", "30.000");
        Assert.NotNull(undo);
        Assert.Equal(("1,50", "03.750"), undo.Value.Restore(duration, "0.000", "30.000"));
        Assert.Null(undo.Value.Restore(duration, "0", "30.000")); // equal position, different visible text
        Assert.Null(undo.Value.Restore(duration, "0.000", "10.000"));
        Assert.Null(undo.Value.Restore(duration + TimeSpan.FromTicks(1), "0.000", "30.000"));
    }

    [Theory]
    [InlineData("", "5", "1", "5")]
    [InlineData("4", "4", "0", "5")]
    [InlineData("1", "5", "0", "6")]
    [InlineData("1,00", "5.0", "1.000", "5")]
    [InlineData("1", "5", "1.001", "1.050")]
    public void Blank_invalid_or_same_pair_cannot_create_an_undo(string priorStart, string priorEnd, string newStart, string newEnd) =>
        Assert.Null(ChatVideoCalculatedMarksUndo.Capture(TimeSpan.FromSeconds(5), priorStart, priorEnd, newStart, newEnd));

    [Fact]
    public void Undo_surface_is_bound_to_the_same_timeline_and_existing_mark_fields_only()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int a = view.IndexOf("bool OwnsCalculatedMarks()", StringComparison.Ordinal);
        int b = view.IndexOf("void SetRangeMarks(", a, StringComparison.Ordinal);
        string flow = view[a..b];
        Assert.Contains("OwnsSeekControls() && startField.IsEnabled && endField.IsEnabled", flow);
        Assert.Contains("player.PlaybackSession.NaturalDuration == duration", flow);
        Assert.Contains("calculatedUndo?.Restore(duration, startField.Text, endField.Text)", flow);
        Assert.Contains("SetRangeFields(previous.Start, previous.End)", flow);
        Assert.DoesNotContain("Export", flow);
        Assert.DoesNotContain("player.Play()", flow);
        Assert.DoesNotContain("PlaybackSession.Position =", flow);
        Assert.Contains("void ChangedMarkText()", view);
        Assert.Contains("ClearCalculatedUndo();", view[view.IndexOf("void Release()", StringComparison.Ordinal)..]);
    }
}
