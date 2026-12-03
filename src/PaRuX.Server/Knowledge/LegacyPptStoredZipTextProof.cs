namespace PaRuX.Server.Knowledge;

internal readonly record struct LegacyPptVisibleSlideText(int Ordinal, uint SlideId, string Text);
internal sealed record LegacyPptStoredZipText(string MemberName, IReadOnlyList<LegacyPptVisibleSlideText> Slides);

/// <summary>All-or-nothing in-memory proof for one narrowly admitted STORED legacy presentation.</summary>
internal static class LegacyPptStoredZipTextProof
{
    internal const int MaximumSlides = 8;
    internal const int MaximumAggregateCharacters = 1024;

    internal static LegacyPptRevisionStatus Read(ReadOnlySpan<byte> stableZip, int slideLimit, int characterLimit,
        out LegacyPptStoredZipText? result, CancellationToken ct = default)
    {
        result = null;
        ct.ThrowIfCancellationRequested();
        int maxSlides = Math.Min(slideLimit, MaximumSlides);
        int remaining = Math.Min(characterLimit, MaximumAggregateCharacters);
        if (maxSlides <= 0 || remaining <= 0) return LegacyPptRevisionStatus.LimitReached;

        var zipStatus = LegacyPptStoredZipMemberProof.Read(stableZip, out var member, ct);
        if (zipStatus != LegacyPptStoredZipStatus.Proven)
            return zipStatus switch
            {
                LegacyPptStoredZipStatus.Unsupported => LegacyPptRevisionStatus.Unsupported,
                LegacyPptStoredZipStatus.LimitReached => LegacyPptRevisionStatus.LimitReached,
                _ => LegacyPptRevisionStatus.Invalid
            };

        var status = ReadCompound(member.Bytes.Span, maxSlides, remaining, out var slides, ct);
        if (status != LegacyPptRevisionStatus.Proven || slides is null) return status;
        result = new(member.Name, slides);
        return LegacyPptRevisionStatus.Proven;
    }

    // Direct .ppt and the admitted archive member share precisely the same
    // all-or-nothing projection from owned, bounded in-memory CFB bytes.
    internal static LegacyPptRevisionStatus ReadCompound(ReadOnlySpan<byte> bytes, int slideLimit, int characterLimit,
        out IReadOnlyList<LegacyPptVisibleSlideText>? result, CancellationToken ct = default)
    {
        result = null;
        ct.ThrowIfCancellationRequested();
        int maxSlides = Math.Min(slideLimit, MaximumSlides);
        int remaining = Math.Min(characterLimit, MaximumAggregateCharacters);
        if (maxSlides <= 0 || remaining <= 0) return LegacyPptRevisionStatus.LimitReached;
        var status = LegacyPptCfbStreamProof.Read(bytes, out var streams, ct);
        if (status != LegacyPptRevisionStatus.Proven) return status;
        status = LegacyPptCurrentRevisionProof.ReadCurrentSlides(streams.CurrentUser.Span,
            streams.PowerPointDocument.Span, out var slides, ct);
        if (status != LegacyPptRevisionStatus.Proven) return status;
        if (slides.Count > maxSlides) return LegacyPptRevisionStatus.LimitReached;

        var captured = new List<LegacyPptVisibleSlideText>(slides.Count);
        for (int i = 0; i < slides.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = slides[i];
            switch (slide.Visibility)
            {
                case LegacyPptSlideVisibility.Hidden: continue;
                case LegacyPptSlideVisibility.ExplicitlyVisible: break;
                default: return LegacyPptRevisionStatus.Unsupported;
            }

            // Do not publish even an earlier successful slide if a later visible slide fails.
            status = LegacyPptCurrentRevisionProof.ReadAuthoredTextboxText(streams.CurrentUser.Span,
                streams.PowerPointDocument.Span, slide.SlideId, remaining, out var text, ct);
            if (status != LegacyPptRevisionStatus.Proven) return status;
            if (text is null) return LegacyPptRevisionStatus.Invalid;
            remaining -= text.Length;
            captured.Add(new(i + 1, slide.SlideId, text));
        }
        if (captured.Count == 0) return LegacyPptRevisionStatus.Unsupported;
        ct.ThrowIfCancellationRequested();
        result = captured.AsReadOnly();
        return LegacyPptRevisionStatus.Proven;
    }
}
