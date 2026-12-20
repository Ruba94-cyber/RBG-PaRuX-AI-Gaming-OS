using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One reviewed local-music generation. The original managed checkpoint stays held;
/// this gate does not assert which bytes a separate runtime opened or cached.</summary>
internal sealed class ReviewedMusicCheckpointAdmission(Func<bool> ownsReview,
    LocalDepthPackStorage.IReviewedAssetLease held) : IDisposable
{
    internal const string Refusal = "The managed music checkpoint review is missing or changed. In Create > Music, choose Verify local music checkpoint and try again.";

    internal static ReviewedMusicCheckpointAdmission Open<T>(Func<T?> readCurrent,
        Func<T, LocalDepthPackStorage.IReviewedAssetLease?> openHeld, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        T review = readCurrent() ?? throw Unavailable();
        var held = openHeld(review) ?? throw Unavailable();
        var admission = new ReviewedMusicCheckpointAdmission(() => ReferenceEquals(readCurrent(), review), held);
        try
        {
            admission.RequireCurrent(ct);
            return admission;
        }
        catch
        {
            admission.Dispose();
            throw;
        }
    }

    internal void RequireCurrent(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool same;
        try { same = ownsReview() && held.StillMatches() && ownsReview(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { same = false; }
        if (!same) throw Unavailable();
        ct.ThrowIfCancellationRequested();
    }

    internal static InvalidDataException Unavailable() => new(Refusal);

    public void Dispose() => held.Dispose();
}
