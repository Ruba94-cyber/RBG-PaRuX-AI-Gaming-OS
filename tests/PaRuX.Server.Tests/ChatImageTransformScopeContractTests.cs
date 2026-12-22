using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageTransformScopeContractTests
{
    [Fact]
    public void Rotation_binds_lifetime_before_decode_and_carries_it_to_the_saved_copy()
    {
        string source = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        int capture = source.IndexOf("using var scope = new ImageTransformScope(", StringComparison.Ordinal);
        int decode = source.IndexOf("await BitmapDecoder.CreateAsync(stream)", StringComparison.Ordinal);
        Assert.True(capture >= 0 && decode > capture);
        Assert.Contains("using var editLifetime = CancellationTokenSource.CreateLinkedTokenSource(scope.Token, storyboard?.Token ?? default);", source);
        Assert.Contains("storyboard?.Token.Register(scope.Cancel)", source);
        Assert.Contains("ContentDialogResult choice = await scope.ShowAsync(dialog)", source);
        Assert.Contains("review.TryConfirm(ReadChoice())", source);
        Assert.Contains("review.Accepted is not { } accepted || !StillReviewed()", source);
        Assert.Contains("ChatImageQuarterTurn.CopyBgra(original, width, height, accepted, ct)", source);
        Assert.Contains("geometryChanged && (accepted.Mirror || accepted.VerticalMirror), accepted.Grayscale, accepted.Brightness,", source);
        AssertExactCopyGate(source);
        Assert.Contains("session.ConversationChanged += Revoke;", source);
        Assert.Contains("view.Unloaded += OnUnloaded;", source);
        Assert.Contains("_gaming.StateChanged += OnGamingChanged;", source);
        Assert.Contains("_session.ConversationChanged -= Revoke;", source);
        Assert.Contains("_view.Unloaded -= OnUnloaded;", source);
        Assert.Contains("_gaming.StateChanged -= OnGamingChanged;", source);
        Assert.Contains("if (!IsCurrent()) args.Cancel = true;", source);
    }

    [Fact]
    public void Hiding_cached_chat_retires_all_shared_image_reviews_before_copy_can_continue()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        int begin = view.IndexOf("private sealed class ImageTransformScope", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string scope = view[begin..];
        Assert.Contains("_visibilityCallback = view.RegisterPropertyChangedCallback(VisibilityProperty", scope);
        Assert.Contains("if (view.Visibility != Visibility.Visible) Revoke();", scope);
        Assert.Contains("if (Token.IsCancellationRequested) return false;", scope);
        Assert.Contains("_view.IsLoaded && _view.Visibility == Visibility.Visible", scope);
        Assert.Contains("try { _lifetime.Cancel(); }", scope);
        Assert.Contains("_view.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallback);", scope);
        foreach (string source in new[] { "ChatView.ImageCrop.cs", "ChatView.ImageDownsize.cs", "ChatView.ImageCanvasFit.cs" })
        {
            string entry = ReadSource("src", "PaRuX.App", "Views", source);
            int capture = entry.IndexOf("using var scope = new ImageTransformScope(", StringComparison.Ordinal);
            int admission = entry.IndexOf("if (!scope.IsCurrent()", capture, StringComparison.Ordinal);
            int open = entry.IndexOf("new FileStream(", capture, StringComparison.Ordinal);
            Assert.True(capture >= 0 && admission > capture && open > admission, source);
        }
    }

    [Fact]
    public void Rotation_verifies_straight_png_pixels_before_attachment_publication()
    {
        string source = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        int convert = source.IndexOf("PrepareStraightPngPixels(transformed.Pixels, ct)", StringComparison.Ordinal);
        int encode = source.IndexOf("encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,", StringComparison.Ordinal);
        int decode = source.IndexOf("savedCopy.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,", StringComparison.Ordinal);
        int verify = source.IndexOf("MatchesStraightPngReadback(result.Pixels, savedPixels, ct)", StringComparison.Ordinal);
        int publish = source.IndexOf("session.SaveTransformedImageCopyAsync", StringComparison.Ordinal);
        Assert.True(convert >= 0 && convert < encode && encode < decode && decode < verify && verify < publish);
    }

    [Fact]
    public void Cancelled_image_save_cannot_publish_or_retain_its_owned_uncommitted_copy()
    {
        string source = ReadSource("src", "PaRuX.App", "Services", "ChatSession.ImageCrop.cs");
        int start = source.IndexOf("private async Task<bool> SaveChatImageCopyAsync(", StringComparison.Ordinal);
        int end = source.IndexOf("internal sealed record ReviewedAttachedVideoCopy", start, StringComparison.Ordinal);
        string save = source[start..end];
        Assert.Contains("!ct.IsCancellationRequested && owner.Id == ownerId && ConversationRevision == visit", save);
        Assert.Contains("CanEditChatMedia(owner, source, selectedPath)", save);
        Assert.Contains("DocumentFileIntake.OpenWindowsStage(path)", save);
        Assert.Contains("await stage.WriteAsync(png.AsMemory(), ct);", save);
        Assert.Contains("if (!StillOwned() || HistoryStore.SaveReviewedChatImageCopy(owner, checkpoint", save);
        Assert.Contains("if (!committed) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle)", save);
        Assert.DoesNotContain("File.Delete", save);
    }

    [Fact]
    public void Contextual_reset_restores_only_pending_controls_and_never_calls_save()
    {
        string source = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        Assert.Contains("Chat_ImageRotation_Reset", source);
        Assert.Contains("reset.Click += (_, _) => ResetPendingEdits();", source);
        Assert.Contains("if (!resetting && StillAllowed() && !IsComparing()) Refresh();", source);
        int start = source.IndexOf("void ResetPendingEdits()", StringComparison.Ordinal);
        int end = source.IndexOf("void Refresh()", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string reset = source[start..end];
        Assert.Contains("if (resetting || !reset.IsEnabled || !StillAllowed() || IsComparing()) return;", reset);
        Assert.Contains("turns = 0;", reset);
        Assert.Contains("mirror.IsChecked = false;", reset);
        Assert.Contains("verticalMirror.IsChecked = false;", reset);
        Assert.Contains("grayscale.IsChecked = false;", reset);
        Assert.Contains("brightness.Value = ChatImageQuarterTurn.NeutralBrightness;", reset);
        Assert.Contains("saturation.Value = ChatImageQuarterTurn.NeutralSaturation;", reset);
        Assert.Contains("contrast.Value = ChatImageQuarterTurn.NeutralContrast;", reset);
        Assert.Contains("if (StillAllowed()) Refresh();", reset);
        Assert.DoesNotContain("Save", reset);
        Assert.DoesNotContain("BitmapEncoder", reset);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = !comparing && !next.IsIdentity;", source);
    }

    [Fact]
    public void Contextual_saturation_uses_the_same_review_and_records_only_effective_saturation()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        string session = ReadSource("src", "PaRuX.App", "Services", "ChatSession.ImageCrop.cs");
        Assert.Contains("Chat_ImageRotation_Saturation", view);
        Assert.Contains("(int)Math.Round(saturation.Value)", view);
        Assert.Contains("saturation.ValueChanged += (_, _) => RefreshFromControl();", view);
        Assert.Contains("saturation.IsEnabled = !comparing && !next.Grayscale;", view);
        Assert.Contains("bool adjustedSaturation = !grayscale && saturationPercent != ChatImageQuarterTurn.NeutralSaturation;", session);
        Assert.Contains("!grayscale && !adjustedBrightness && !adjustedSaturation", session);
        Assert.Contains("adjustedSaturation ? \"saturation-\"", session);
    }

    [Fact]
    public void Contextual_contrast_uses_existing_preview_reset_and_ordinary_separate_copy_save()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        string session = ReadSource("src", "PaRuX.App", "Services", "ChatSession.ImageCrop.cs");
        Assert.Contains("Chat_ImageRotation_Contrast", view);
        Assert.Contains("(int)Math.Round(contrast.Value)", view);
        Assert.Contains("contrast.ValueChanged += (_, _) => RefreshFromControl();", view);
        Assert.Contains("contrast.Value = ChatImageQuarterTurn.NeutralContrast;", view);
        AssertExactCopyGate(view);
        Assert.Contains("!ChatImageQuarterTurn.IsSupportedContrast(contrastPercent)", session);
        Assert.Contains("!adjustedSaturation && !adjustedContrast", session);
        Assert.Contains("adjustedContrast ? \"contrast-\"", session);
    }

    [Fact]
    public void Contextual_midtones_use_the_exact_review_and_save_the_separate_copy()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        string session = ReadSource("src", "PaRuX.App", "Services", "ChatSession.ImageCrop.cs");
        Assert.Contains("Chat_ImageRotation_Midtones", view);
        Assert.Contains("(int)Math.Round(midtones.Value)", view);
        Assert.Contains("midtones.ValueChanged += (_, _) => RefreshFromControl();", view);
        Assert.Contains("midtones.Value = ChatImageQuarterTurn.NeutralMidtones;", view);
        AssertExactCopyGate(view);
        Assert.Contains("!ChatImageQuarterTurn.IsSupportedMidtones(midtonesPercent)", session);
        Assert.Contains("!adjustedContrast && !adjustedMidtones", session);
        Assert.Contains("adjustedMidtones ? \"midtones-\"", session);
    }

    [Fact]
    public void Warmth_is_bound_to_the_same_review_and_only_announced_when_color_is_preserved()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "ChatView.ImageRotation.cs");
        string session = ReadSource("src", "PaRuX.App", "Services", "ChatSession.ImageCrop.cs");
        Assert.Contains("Chat_ImageRotation_Warmth", view);
        Assert.Contains("warmth.Value = settings.Warmth;", view);
        Assert.Contains("warmth.Value = 0;", view);
        Assert.Contains("warmth.IsEnabled = !comparing && !next.Grayscale && next.Saturation != 0;", view);
        AssertExactCopyGate(view);
        Assert.Contains("UsesColorWarmth(grayscale, saturationPercent, warmthPercent)", session);
        Assert.Contains("!ChatImageQuarterTurn.IsSupportedWarmth(warmthPercent)", session);
    }

    private static void AssertExactCopyGate(string view)
    {
        const string gate = "if (!StillReviewed()) return;";
        const string geometry = "bool geometryChanged = !accepted.HasIdenticalGeometry;";
        const string ordinary = "await session.SaveTransformedImageCopyAsync(owner, source, selectedPath, output.ToArray(),";
        const string options = "accepted.Saturation, accepted.Contrast, accepted.Midtones, accepted.Warmth, ct);";
        string text = view.ReplaceLineEndings("\n");
        int exactGate = text.IndexOf(gate + "\n            " + geometry, StringComparison.Ordinal);
        Assert.True(exactGate >= 0);
        int save = text.IndexOf(ordinary, exactGate, StringComparison.Ordinal);
        int exactOptions = text.IndexOf(options, exactGate, StringComparison.Ordinal);
        Assert.True(save > exactGate && exactOptions > save);
        Assert.DoesNotContain("await ", text[(exactGate + gate.Length)..save]
            .Replace("await storyboard.Save(output.ToArray(), result.Width, result.Height, ct)", "", StringComparison.Ordinal));
    }

    private static string ReadSource(params string[] relative)
    {
        for (DirectoryInfo? path = new(AppContext.BaseDirectory); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "PaRuX.sln")))
                return File.ReadAllText(Path.Combine(path.FullName, Path.Combine(relative)));
        throw new DirectoryNotFoundException("PaRuX source checkout unavailable.");
    }
}
