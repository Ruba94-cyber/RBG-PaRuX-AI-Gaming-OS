using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatFullStoryNarrationCopy
{
    internal sealed record Exact(int Number, ChatCharacterReferencePolicy.NarrationTarget Target,
        string? Activation, string MarkerId, StoryNarrationReceipt Receipt);

    internal static Exact? Capture(Conversation owner, int number)
    {
        if (owner.IsIncognito || owner.ParentConversationId is not null || owner.ParentMessageId is not null
            || owner.Messages.Count > 10_000 || !LocalStoryboardRenderArchive.IsCanonicalId(owner.Id)
            || ChatCharacterReferencePolicy.CaptureNarrationVerification(owner, number)
                is not { Receipt: { } receipt, Marker: { MessageId: { } id } } selection
            || !LocalStoryboardRenderArchive.IsCanonicalId(id)
            || !ChatCharacterReferencePolicy.HasExactCurrentNarrationCopyEvidence(owner, selection))
            return null;
        return new(number, selection.Target, selection.BoardActivation, id, receipt);
    }

    internal static async Task<byte[]?> ReadHeldAsync(Stream held, StoryNarrationReceipt exact,
        Func<bool> ownsReview, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ownsReview() || !StoryNarrationWav.IsReceipt(exact) || !held.CanRead || !held.CanSeek
            || held.Length != exact.SizeBytes) return null;
        held.Position = 0;
        var bytes = new byte[(int)exact.SizeBytes];
        await held.ReadExactlyAsync(bytes, ct);
        if (!ownsReview() || await held.ReadAsync(new byte[1], ct) != 0 || !MatchesBytes(bytes, exact))
            return null;
        ct.ThrowIfCancellationRequested();
        return ownsReview() ? bytes : null;
    }

    internal static bool MatchesBytes(ReadOnlySpan<byte> bytes, StoryNarrationReceipt exact) =>
        StoryNarrationWav.IsReceipt(exact) && bytes.Length == exact.SizeBytes
        && StoryCanonicalPcm.TryInspect(bytes, out var pcm)
        && pcm.Frames == exact.Frames && pcm.Rate == exact.SampleRate && pcm.Channels == exact.Channels
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(exact.Sha256));
}
