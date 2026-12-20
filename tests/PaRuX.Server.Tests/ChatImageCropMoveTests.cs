using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCropMoveTests
{
    [Theory]
    [InlineData(30, 20, 10, 8, 8, 4, 12, 6)]
    [InlineData(30, 20, 10, 8, 7, 4, 11, 7)]
    [InlineData(30, 20, 28, 12, 2, 8, 22, 15)]
    [InlineData(30, 20, 0, 0, 8, 2, 3, 0)]
    public void Swapping_dimensions_preserves_area_and_keeps_the_center_when_possible(
        int width, int height, int left, int top, int columns, int rows, int x, int y)
    {
        var original = new ChatImageCropBounds(left, top, columns, rows);
        Assert.Equal(new ChatImageCropBounds(x, y, rows, columns), Swap(width, height, original));
    }

    [Fact]
    public void Swap_refuses_an_invalid_or_unfittable_rectangle_and_leaves_a_square_unchanged()
    {
        Assert.Null(Swap(12, 5, new(0, 0, 6, 2)));
        Assert.Null(Swap(5, 12, new(0, 0, 2, 6)));
        Assert.Null(Swap(12, 5, new(-1, 0, 3, 2)));
        Assert.Equal(new ChatImageCropBounds(8, 1, 3, 3), Swap(12, 5, new(8, 1, 3, 3)));
    }

    [Fact]
    public void Swap_only_changes_the_exact_rectangle_passed_to_the_existing_crop_copy()
    {
        byte[] source = Enumerable.Range(0, 100).Select(value => (byte)value).ToArray();
        byte[] original = source.ToArray();
        var crop = Swap(5, 5, new(0, 2, 3, 1));
        Assert.Equal(new ChatImageCropBounds(1, 1, 1, 3), crop);
        Assert.Equal(source[24..28].Concat(source[44..48]).Concat(source[64..68]),
            ChatImageCropGeometry.CopyBgra(source, 5, 5, crop!.Value));
        Assert.Equal(original, source);
    }

    [Fact]
    public void Swap_checks_the_settled_owned_rectangle_and_never_saves_from_the_control()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("swapSelectionDimensions.Click +=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string action = view[start..view.IndexOf("centerSelection.Click +=", start, StringComparison.Ordinal)];
        Assert.Contains("opaqueCover || pointerId.HasValue || !CanMoveSelection()", action);
        Assert.Contains("current != selected", action);
        Assert.Contains("swapped == current", action);
        Assert.Contains("SetFields(swapped);", action);
        Assert.Contains("Select(ReadFields());", action);
        Assert.DoesNotContain("Save", action);
        Assert.DoesNotContain("await ", action);
        Assert.Contains("if (!opaqueCover) content.Children.Add(swapSelectionDimensions);", view);
    }

    private static ChatImageCropBounds? Swap(int width, int height, ChatImageCropBounds area) =>
        ChatImageCropGeometry.SwapSelectionDimensions(width, height, area);

    [Theory]
    [InlineData(9, 8, 2, 3, 3, 2)]
    [InlineData(8, 9, 2, 3, 3, 3)]
    [InlineData(2, 3, 2, 3, 0, 0)]
    public void Centers_the_exact_rectangle_without_changing_its_size(int width, int height, int columns, int rows, int x, int y)
    {
        var original = new ChatImageCropBounds(width - columns, height - rows, columns, rows);
        var expected = new ChatImageCropBounds(x, y, columns, rows);
        Assert.Equal(expected, ChatImageCropGeometry.CenterSelection(width, height, original));
        Assert.Equal(expected, ChatImageCropGeometry.CenterSelection(width, height, expected));
    }

    [Fact]
    public void Centering_does_not_replace_an_invalid_rectangle_with_a_valid_one()
    {
        Assert.Null(ChatImageCropGeometry.CenterSelection(9, 8, new(-1, 0, 2, 3)));
        Assert.Null(ChatImageCropGeometry.CenterSelection(9, 8, new(8, 0, 2, 3)));
        Assert.Null(ChatImageCropGeometry.CenterSelection(9, 0, new(0, 0, 2, 3)));
    }

    [Fact]
    public void Centering_is_preview_only_and_unavailable_for_covers_ovals_lassos_and_unowned_reviews()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string interaction = view.Split("centerSelection.Click +=", StringSplitOptions.None)[1]
            .Split("foreach (var field", StringSplitOptions.None)[0];
        Assert.Contains("opaqueCover || pointerId.HasValue || !CanMoveSelection()", interaction);
        Assert.Contains("current != selected", interaction);
        Assert.Contains("SetFields(centered);", interaction);
        Assert.Contains("Select(ReadFields());", interaction);
        Assert.DoesNotContain("Save", interaction);
        Assert.DoesNotContain("await ", interaction);
        Assert.Contains("if (!opaqueCover) content.Children.Add(centerSelection);", view);
        Assert.Contains("bool CanMoveSelection() => oval.IsChecked != true && lasso.IsChecked != true", view);
        Assert.Contains("!GamingManager.Current.IsActive && CanEditSelection();", view);
    }

    [Theory]
    [InlineData(5, 5, 10, 7, 40, 9)]
    [InlineData(10, 7, 5, 5, 0, 0)]
    [InlineData(5, 5, 100000, -100000, 60, 0)]
    public void Drag_uses_source_pixel_offsets_from_the_existing_rectangle_without_resizing(
        double x0, double y0, double x1, double y1, int x, int y)
    {
        Assert.Equal(new ChatImageCropBounds(x, y, 40, 21),
            ChatImageCropGeometry.MoveFromPreview(100, 30, 25, 10, new(20, 6, 40, 21),
                x0, y0, x1, y1));
    }

    [Fact]
    public void Fractional_motion_rounds_once_without_drift_across_pointer_samples()
    {
        var original = new ChatImageCropBounds(10, 10, 20, 20);
        Assert.Equal(original, ChatImageCropGeometry.MoveFromPreview(100, 100, 80, 80, original, 20, 20, 20.25, 20));
        Assert.Equal(original with { X = 11 }, ChatImageCropGeometry.MoveFromPreview(
            100, 100, 80, 80, original, 20, 20, 20.5, 20));
        Assert.Null(ChatImageCropGeometry.MoveFromPreview(100, 100, 80, 80, original, double.NaN, 20, 20.5, 20));
        Assert.Null(ChatImageCropGeometry.MoveFromPreview(100, 100, 0, 80, original, 20, 20, 20.5, 20));
    }

    [Fact]
    public void Nudge_and_existing_copy_use_only_the_translated_source_pixels()
    {
        byte[] source = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
        byte[] original = source.ToArray();
        var area = ChatImageCropGeometry.MovePixels(4, 4, new(1, 0, 2, 2), 1, 1);
        Assert.Equal(ChatImageCropGeometry.ResolveExact(4, 4, "2", "1", "2", "2"), area);
        Assert.Equal(source[24..32].Concat(source[40..48]), ChatImageCropGeometry.CopyBgra(source, 4, 4, area!.Value));
        Assert.Equal(original, source);
        Assert.Equal(new ChatImageCropBounds(2, 0, 2, 2),
            ChatImageCropGeometry.MovePixels(4, 4, area.Value, int.MaxValue, int.MinValue));
        Assert.Null(ChatImageCropGeometry.MovePixels(4, 4, new(3, 0, 2, 2), -1, 0));
    }
    [Theory]
    [InlineData(1, 0, false, 9, 8)]
    [InlineData(1, 0, true, 18, 8)]
    [InlineData(-1, 0, true, 0, 8)]
    [InlineData(0, -1, false, 8, 7)]
    [InlineData(0, 1, true, 8, 11)]
    public void Keyboard_nudge_preserves_the_crop_size_and_clamps_the_exact_source_pixel_step(
        int dx, int dy, bool coarse, int x, int y)
    {
        var crop = new ChatImageCropBounds(8, 8, 10, 9);
        Assert.Equal(new ChatImageCropBounds(x, y, 10, 9),
            ChatImageCropGeometry.NudgePixels(30, 20, crop, dx, dy, coarse));
    }

    [Fact]
    public void Keyboard_nudge_does_not_invent_a_direction_or_a_new_invalid_crop()
    {
        var crop = new ChatImageCropBounds(8, 8, 10, 9);
        Assert.Null(ChatImageCropGeometry.NudgePixels(30, 20, crop, 1, -1, true));
        Assert.Null(ChatImageCropGeometry.NudgePixels(30, 20, crop, 0, 0, false));
        Assert.Null(ChatImageCropGeometry.NudgePixels(30, 20, crop, int.MaxValue, 0, true));
        Assert.Null(ChatImageCropGeometry.NudgePixels(12, 12, crop, 0, -1, false));
    }

    [Fact]
    public void Shift_arrows_go_through_the_existing_owned_crop_interaction_and_no_save()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("moveSelection.PreviewKeyDown +=", StringComparison.Ordinal);
        int end = view.IndexOf("oval.Checked +=", begin, StringComparison.Ordinal);
        string interaction = view[begin..end];
        Assert.Contains("e.Handled || moveSelection.IsChecked != true || pointerId.HasValue", interaction);
        Assert.Contains("!CanMoveSelection()) return;", interaction);
        Assert.Contains("bool coarse = Down(Windows.System.VirtualKey.Shift);", interaction);
        Assert.Contains("SetFields(ChatImageCropGeometry.NudgePixels(width, height, current, dx, dy, coarse));", interaction);
        Assert.Contains("Select(ReadFields());", interaction);
        Assert.DoesNotContain("Save", interaction);
        Assert.DoesNotContain("await ", interaction);
    }
    [Fact]
    public void Crop_nudge_only_claims_plain_or_shift_arrows_from_the_current_focused_control()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("moveSelection.PreviewKeyDown +=", StringComparison.Ordinal);
        int end = view.IndexOf("oval.Checked +=", begin, StringComparison.Ordinal);
        string interaction = view[begin..end];
        int mutation = interaction.IndexOf("SetFields(ChatImageCropGeometry.NudgePixels", StringComparison.Ordinal);
        Assert.True(mutation > 0);
        string admission = interaction[..mutation];
        Assert.Contains("!moveSelection.IsLoaded || !moveSelection.IsEnabled", admission);
        Assert.Contains("!ReferenceEquals(moveSelection.XamlRoot, root)", admission);
        Assert.Contains("!ReferenceEquals(FocusManager.GetFocusedElement(root), moveSelection)", admission);
        Assert.Contains("if (Down(Windows.System.VirtualKey.Control) || Down(Windows.System.VirtualKey.Menu)", admission);
        Assert.Contains("|| Down(Windows.System.VirtualKey.LeftWindows) || Down(Windows.System.VirtualKey.RightWindows)) return;", admission);
        Assert.Contains("bool coarse = Down(Windows.System.VirtualKey.Shift);", admission);
    }

    [Fact]
    public void Shape_switch_retires_pointer_before_capture_loss_and_never_adopts_an_unreleased_preview()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string controls = view.Split("bool RetireGestureForModeChange()", StringSplitOptions.None)[1]
            .Split("void TraceLasso", StringSplitOptions.None)[0];
        Assert.Contains("pointerId = null;", controls);
        Assert.True(controls.IndexOf("pointerId = null;", StringComparison.Ordinal) <
            controls.IndexOf("canvas.ReleasePointerCaptures();", StringComparison.Ordinal));
        Assert.Contains("void SwitchOval(bool next)\n            {\n                bool hadGesture = RetireGestureForModeChange();", controls.ReplaceLineEndings("\n"));
        Assert.Contains("Select(hadGesture ? ReadFields() : selected);", controls);
        Assert.Contains("void SwitchLasso(bool next)\n            {\n                RetireGestureForModeChange();", controls.ReplaceLineEndings("\n"));
        Assert.Contains("SetFields(null);", controls);
        Assert.DoesNotContain("Save", controls);
    }

}
