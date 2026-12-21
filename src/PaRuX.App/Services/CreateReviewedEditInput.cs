using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record CreateReviewedEditInput(long Visit, long Revision, string Mode,
    InpaintSourceSnapshot Source, string Prompt, double? Strength)
{
    internal const string SourceChanged = "The source image no longer matches the reviewed image.";

    internal static CreateReviewedEditInput? Capture(long visit, long revision, string mode,
        InpaintSourceSnapshot? source, long selection, string? path, string prompt, double variationStrength)
    {
        if (mode is not ("edit" or "img2img") || source is null || source.Selection != selection
            || !string.Equals(source.Path, path, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(prompt)
            || mode == "img2img" && !double.IsFinite(variationStrength)) return null;
        return new(visit, revision, mode, source, prompt, mode == "img2img" ? Math.Clamp(variationStrength, 0.05, 1) : null);
    }

    internal bool Owns(long visit, long revision, string mode, InpaintSourceSnapshot? source,
        long selection, string? path) => Visit == visit && Revision == revision && Mode == mode
        && ReferenceEquals(Source, source) && Source.Selection == selection && string.Equals(Source.Path, path, StringComparison.Ordinal);

    internal async Task<byte[]> ReadReviewedAsync(Func<bool> ownsReview, Func<string, Stream> open, CancellationToken ct)
    {
        Check();
        await using Stream held = open(Source.Path);
        Check();
        if (held.Length != Source.Length) throw new InvalidDataException(SourceChanged);
        byte[] bytes = await CutoutSourceFile.ReadOpenedAsync(held, ct);
        Check();
        if (!InpaintSourceSnapshot.Matches(Source, bytes)) throw new InvalidDataException(SourceChanged);
        Check();
        return bytes;

        void Check()
        {
            ct.ThrowIfCancellationRequested();
            if (!ownsReview()) throw new OperationCanceledException(ct);
        }
    }

    internal void Apply(MediaJobRequest request, byte[] reviewedSource)
    {
        request.Prompt = Prompt;
        request.Strength = Strength;
        request.SourceImageBase64 = Convert.ToBase64String(reviewedSource);
    }
}
