using System.Text;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Worker-side producer prerequisite. Projects already-extracted member text into PRXA V2, without
/// opening an archive, creating a process, or deciding that any worker is safe to launch.
/// </summary>
internal static class ArchiveWorkerRecordProjection
{
    // Reserve more than the V2 preamble and terminal consume. Each text-frame estimate below
    // allows the larger two-member overhead even for one member. The protocol writer still
    // validates the exact paths, record/encoding limits, framing, and total before emitting bytes.
    private const int EnvelopeReserve = 32;
    private const int TwoMemberFrameOverhead = 2 + 3 * sizeof(int);
    private const int MaxSegmentsExamined = 2 * ArchiveWorkerProtocol.MaxRecords;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static Task WriteAsync(Stream output, ExtractedDocument document, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A metadata-only listing is not a successful text extraction, even when it has no
        // note or includes positioned entries. Unknown tiers must not attest completion either.
        if (document.Tier is not (DocumentTier.Structured or DocumentTier.Text))
            return ArchiveWorkerProtocol.WriteAsync(output, new(ArchiveWorkerStatus.Failed, []), cancellationToken);

        var records = new List<ArchiveWorkerText>();
        // Existing extractors can report a partial read in Note without setting Truncated.
        // Never carry raw notes/paths or promote a synthesized, unpositioned listing as text.
        bool truncated = document.Truncated || !string.IsNullOrEmpty(document.Note);
        int remaining = ArchiveWorkerProtocol.MaxTotalBytes - EnvelopeReserve;
        int examined = 0;
        foreach (DocumentSegment segment in document.Segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++examined > MaxSegmentsExamined)
            {
                truncated = true;
                break;
            }
            var members = segment.Position.ArchiveMemberPath;
            if (members.IsDefaultOrEmpty || string.IsNullOrEmpty(segment.Text)) continue;
            if (members.Length > 2 || records.Count == ArchiveWorkerProtocol.MaxRecords ||
                !TryCharge(segment.Text, members[0], members.Length == 2 ? members[1] : null, ref remaining))
            {
                truncated = true;
                break;
            }
            records.Add(new(new ArchiveWorkerMemberPath(members[0], members.Length == 2 ? members[1] : null), segment.Text));
        }

        // Complete here describes the member-text projection only. PRXA V2 does not
        // serialize rich document positions or prove that a native process was contained.
        cancellationToken.ThrowIfCancellationRequested();
        ArchiveWorkerStatus status = truncated ? ArchiveWorkerStatus.Truncated : ArchiveWorkerStatus.Complete;
        return ArchiveWorkerProtocol.WriteAsync(output, new(status, records), cancellationToken);
    }

    private static bool TryCharge(string text, string member, string? nested, ref int remaining)
    {
        // Check character limits before counting UTF-8; no encode or partial string allocation.
        if (text.Length > ArchiveWorkerProtocol.MaxFrameBytes || member.Length > ArchiveWorkerProtocol.MaxPathBytes ||
            nested is { Length: > ArchiveWorkerProtocol.MaxPathBytes })
            return false;
        try
        {
            int nestedBytes = nested is null ? 0 : 1 + Utf8.GetByteCount(nested);
            int pathBytes = Utf8.GetByteCount(member) + nestedBytes;
            int payload = TwoMemberFrameOverhead + pathBytes + Utf8.GetByteCount(text);
            if (pathBytes > ArchiveWorkerProtocol.MaxPathBytes || payload > ArchiveWorkerProtocol.MaxFrameBytes ||
                payload + sizeof(int) > remaining)
                return false;
            remaining -= payload + sizeof(int);
            return true;
        }
        catch (EncoderFallbackException) { return false; }
    }
}
