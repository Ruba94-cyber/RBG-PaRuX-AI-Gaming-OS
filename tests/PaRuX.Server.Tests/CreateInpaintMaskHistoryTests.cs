using System;
using System.IO;
using System.Reflection;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateInpaintMaskHistoryTests
{
    [Fact]
    public void Multiple_stamps_in_a_stroke_undo_together_and_redo_the_exact_png()
    {
        var mask = InpaintMaskModel.ForSource(100, 70);
        byte[] blank = mask.ToPng();
        Assert.True(Invoke(mask, "BeginEdit"));
        mask.StampLine(4, 4, 50, 50, 3, erase: false);
        Assert.False(Invoke(mask, "Undo"));
        Assert.False(Invoke(mask, "BeginEdit"));
        mask.StampLine(50, 50, 60, 80, 2, erase: false);
        End(mask);
        byte[] painted = mask.ToPng();
        Assert.NotEqual(blank, painted);
        Assert.True(Invoke(mask, "Undo"));
        Assert.Equal(blank, mask.ToPng());
        Assert.False(Invoke(mask, "Undo"));
        Assert.True(Invoke(mask, "Redo"));
        Assert.Equal(painted, mask.ToPng());
        Assert.False(Invoke(mask, "Redo"));
    }

    [Fact]
    public void Erase_invert_and_clear_are_separate_reversible_operations()
    {
        var mask = new InpaintMaskModel(32, 32);
        Edit(mask, () => mask.Stamp(12, 12, 8, erase: false));
        byte[] painted = mask.ToPng();
        Edit(mask, () => mask.Stamp(12, 12, 2, erase: true));
        byte[] erased = mask.ToPng();
        Edit(mask, mask.Invert);
        byte[] inverted = mask.ToPng();
        Edit(mask, mask.Clear);
        Assert.False(mask.HasSelection);
        Assert.True(Invoke(mask, "Undo"));
        Assert.Equal(inverted, mask.ToPng());
        Assert.True(Invoke(mask, "Undo"));
        Assert.Equal(erased, mask.ToPng());
        Assert.True(Invoke(mask, "Undo"));
        Assert.Equal(painted, mask.ToPng());
    }

    [Fact]
    public void No_op_does_not_consume_history_or_drop_redo_but_divergence_does()
    {
        var mask = new InpaintMaskModel(32, 32);
        Edit(mask, () => mask.Stamp(8, 8, 4, erase: false));
        Assert.True(Invoke(mask, "Undo"));
        Edit(mask, mask.Clear);
        Assert.False(Invoke(mask, "Undo"));
        Assert.True(Invoke(mask, "Redo"));
        Assert.True(Invoke(mask, "Undo"));
        Edit(mask, mask.Invert);
        Assert.False(Invoke(mask, "Redo"));
        Assert.Equal(1d, mask.PaintedFraction);
    }

    [Fact]
    public void History_is_capped_at_eight_steps_and_does_not_cross_source_models()
    {
        var original = InpaintMaskModel.ForSource(20, 9);
        for (int i = 0; i < 9; i++) Edit(original, original.Invert);
        for (int i = 0; i < 8; i++) Assert.True(Invoke(original, "Undo"));
        Assert.False(Invoke(original, "Undo"));
        Assert.Equal(1d, original.PaintedFraction);
        var replacement = InpaintMaskModel.ForSource(20, 9);
        Assert.False(Invoke(replacement, "Undo"));
        Assert.False(Invoke(replacement, "Redo"));
        Assert.False(Invoke(new InpaintMaskModel(513, 8), "BeginEdit"));
    }

    [Fact]
    public void Editor_wires_explicit_commands_one_pointer_and_exact_current_snapshot()
    {
        string view = Source("CreateWorkspaceView.Inpaint.cs");
        Assert.Contains("MoveInpaintMaskHistory(redo: false)", view);
        Assert.Contains("MoveInpaintMaskHistory(redo: true)", view);
        Assert.Contains("_inpaintPointerId != e.Pointer.PointerId", view);
        Assert.Contains("_inpaintStrokeVisit != _editVisit", view);
        Assert.Contains("!_operations.IsBusy", view);
        Assert.Contains("OwnsInpaintSnapshot(snapshot, _editVisit)", view);
        Assert.Contains("_inpaintMask?.EndEdit()", view);
        Assert.Contains("FinishInpaintStroke();\n            _inpaintMask = null;", view);
        Assert.Contains("FinishInpaintStroke();", Source("CreateWorkspaceView.Tabs.cs"));
        Assert.Contains("FinishInpaintStroke();", Source("CreateWorkspaceView.Result.cs"));
        Assert.Contains("FinishInpaintStroke();", Source("CreateWorkspaceView.cs"));
    }

    private static string Source(string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative)).Replace("\r\n", "\n");
    }

    private static void Edit(InpaintMaskModel mask, Action action)
    {
        Assert.True(Invoke(mask, "BeginEdit"));
        action();
        End(mask);
    }

    private static bool Invoke(InpaintMaskModel mask, string method) =>
        (bool)Find(method).Invoke(mask, null)!;

    private static void End(InpaintMaskModel mask) => Find("EndEdit").Invoke(mask, null);

    private static MethodInfo Find(string name) =>
        typeof(InpaintMaskModel).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"The mask does not implement {name}.");
}
