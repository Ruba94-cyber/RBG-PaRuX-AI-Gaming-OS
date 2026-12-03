using System.Security.Cryptography;

namespace PaRuX.Server.Knowledge;

/// <summary>Legacy PowerPoint text requires a complete bounded CFB and visible authored slide proof.</summary>
internal sealed class LegacyPptExtractor : IDocumentExtractor
{
    internal const string PriorName = "ppt97";
    internal const string CurrentName = "ppt97-visible-slides-v2";
    public string Name => CurrentName;

    // Unproven .ppt files remain discoverable by metadata and carry the
    // current marker, including files whose content is not even CFB.
    public bool CanHandle(string path) => Path.GetExtension(path).Equals(".ppt", StringComparison.OrdinalIgnoreCase);

    public ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        long length = stream.Length;
        if (length > LegacyPptCfbStreamProof.MaximumCompoundBytes || length > limits.MaxStructuredFileBytes)
            return Metadata(truncated: true);

        var snapshot = new byte[(int)length];
        for (int offset = 0; offset < snapshot.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(snapshot, offset, Math.Min(4096, snapshot.Length - offset));
            if (read == 0) return Metadata(truncated: false);
            offset += read;
        }
        ct.ThrowIfCancellationRequested();
        if (stream.Length != length || stream.ReadByte() != -1) return Metadata(truncated: false);

        int characters = (int)Math.Clamp(limits.MaxCharacters, 0L, LegacyPptStoredZipTextProof.MaximumAggregateCharacters);
        var status = LegacyPptStoredZipTextProof.ReadCompound(snapshot, LegacyPptStoredZipTextProof.MaximumSlides,
            characters, out var slides, ct);
        if (status != LegacyPptRevisionStatus.Proven || slides is null)
            return Metadata(status == LegacyPptRevisionStatus.LimitReached);

        var visible = new List<DocumentSegment>(slides.Count);
        long offsetInText = 0;
        foreach (var slide in slides)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(slide.Text)) continue;
            // Newline separators cost space too; never publish part of the proof.
            if (offsetInText + slide.Text.Length > characters) return Metadata(truncated: true);
            visible.Add(new DocumentSegment(slide.Text, new DocumentPosition(Slide: slide.Ordinal, CharOffset: offsetInText)));
            offsetInText += slide.Text.Length + 1L;
        }
        ct.ThrowIfCancellationRequested();
        if (visible.Count == 0) return Metadata(truncated: false);

        return new ExtractedDocument(path, DocumentTier.Structured, visible, false, null, Name)
        {
            ProvenSnapshotSha256 = Convert.ToHexString(SHA256.HashData(snapshot))
        };

        ExtractedDocument Metadata(bool truncated) =>
            new(path, DocumentTier.MetadataOnly, [], truncated,
                "Visible slide text could not be verified; indexed by file name and metadata only.", Name);
    }
}
