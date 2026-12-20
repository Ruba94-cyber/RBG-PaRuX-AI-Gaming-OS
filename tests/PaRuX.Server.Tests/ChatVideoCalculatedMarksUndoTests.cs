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

    [Fact]
    public void Redo_applies_only_the_exact_saved_calculation_to_the_exact_undone_pair()
    {
        TimeSpan duration = TimeSpan.FromSeconds(30);
        var change = ChatVideoCalculatedMarksUndo.Capture(duration, "1,50", "03.750", "0.000", "30.000")!.Value;
        Assert.Equal(("0.000", "30.000"), change.Reapply(duration, "1,50", "03.750"));
        Assert.Null(change.Reapply(duration, "1.5", "03.750"));
        Assert.Null(change.Reapply(duration, "1,50", "3.75"));
        Assert.Null(change.Reapply(duration, "0.000", "30.000"));
        Assert.Null(change.Reapply(duration + TimeSpan.FromTicks(1), "1,50", "03.750"));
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
        Assert.Contains("ClearCalculatedHistory();", view[view.IndexOf("void Release()", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void The_opposite_action_is_available_only_inside_the_current_review_and_direct_edits_clear_it()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string redo = view.Split("redoCalculatedMarks.Click +=", StringSplitOptions.None)[1]
            .Split("void SetRangeMarks(", StringSplitOptions.None)[0];
        Assert.Contains("!OwnsCalculatedMarks()", redo);
        Assert.Contains("calculatedRedo?.Reapply(duration, startField.Text, endField.Text)", redo);
        Assert.Contains("calculatedUndo = calculatedRedo;", redo);
        Assert.Contains("calculatedRedo = null;", redo);
        Assert.Contains("SetRangeFields(replacement.Start, replacement.End);", redo);
        Assert.DoesNotContain("PlaybackSession.Position", redo);
        Assert.DoesNotContain("Export", redo);
        string undo = view.Split("undoCalculatedMarks.Click +=", StringSplitOptions.None)[1]
            .Split("redoCalculatedMarks.Click +=", StringSplitOptions.None)[0];
        Assert.Contains("calculatedRedo = calculatedUndo;", undo);
        Assert.Contains("calculatedUndo = null;", undo);
        string typedEdit = view.Split("void ChangedMarkText()", StringSplitOptions.None)[1]
            .Split("frameField.TextChanged", StringSplitOptions.None)[0];
        Assert.Contains("if (settingMarks) return;", typedEdit);
        Assert.Contains("ClearCalculatedHistory();", typedEdit);
        string normalized = view.Replace("\r\n", "\n", StringComparison.Ordinal);
        const string clearBeforeCapture = "calculatedRedo = null;\n                calculatedUndo = ChatVideoCalculatedMarksUndo.Capture";
        Assert.Equal(3, normalized.Split(clearBeforeCapture, StringSplitOptions.None).Length - 1);
    }
}
