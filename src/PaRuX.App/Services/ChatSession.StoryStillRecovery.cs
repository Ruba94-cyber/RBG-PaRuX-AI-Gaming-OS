using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal sealed record StillRecoveryReview(HistoryStore.NamedStoryboardCheckpoint Checkpoint,
        ChatCharacterReferencePolicy.MissingStoryboardStill Exact, long Visit, long Limit, string Directory, string Destination);

    internal StillRecoveryReview? PrepareMissingStoryboardStill(Conversation owner, int number)
    {
        if (!OperatingSystem.IsWindows() || !ReferenceEquals(Conversation, owner) || IsBusy || _characterIntake
            || GamingManager.Current.IsActive) return null;
        long visit = ConversationRevision, limit = CharacterImageLimit;
        if (ChatCharacterReferencePolicy.CaptureMissingStoryboardStill(owner, number, limit) is not { } target
            || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
            || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
            || ChatCharacterReferencePolicy.CaptureMissingStoryboardStill(checkpoint.Conversation, number, limit) != target
            || ConversationRevision != visit || !ReferenceEquals(owner, Conversation)) return null;

        string folder = AppPaths.GeneratedImagesDir;
        string path = Path.Combine(folder, target.Leaf);
        // File basename and attachment ID are independent in existing histories.
        // Match the exact previously recorded path, not just a plausible name.
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))) != target.Asset.PathSha256
            || !StoryMissingCopyPath.IsAbsentManagedWindowsPngLeaf(path, target.Leaf, folder)) return null;
        return new(checkpoint, target, visit, limit, folder, path);
    }

    internal bool OwnsMissingStoryboardStill(Conversation owner, StillRecoveryReview review) =>
        ReferenceEquals(owner, Conversation) && ConversationRevision == review.Visit && !owner.IsIncognito
        && !GamingManager.Current.IsActive && !IsBusy && !_characterIntake && CharacterImageLimit == review.Limit
        && review.Directory == AppPaths.GeneratedImagesDir && review.Destination == Path.Combine(review.Directory, review.Exact.Leaf)
        && Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(review.Destination))) == review.Exact.Asset.PathSha256
        && ChatCharacterReferencePolicy.CaptureMissingStoryboardStill(owner, review.Exact.Number, review.Limit) == review.Exact;

    internal async Task<bool> RestoreMissingStoryboardStillAsync(Conversation owner, StillRecoveryReview review,
        string sourcePath, FileStream heldSource, Func<bool> ownsView, CancellationToken ct)
    {
        bool Owns() => !ct.IsCancellationRequested && ownsView() && OwnsMissingStoryboardStill(owner, review);
        bool Missing() => StoryMissingCopyPath.IsAbsentManagedWindowsPngLeaf(
            review.Destination, review.Exact.Leaf, review.Directory);
        if (!Owns() || !Missing()) return false;
        DocumentFileIntake.VerifyWindowsHandle(heldSource.SafeFileHandle, sourcePath);
        heldSource.Position = 0;
        var bytes = await ChatCharacterReferencePolicy.VerifyMissingStoryboardStillAsync(heldSource, review.Exact, Owns, ct);
        if (bytes is null || !Owns() || !Missing() || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, review.Checkpoint))
            return false;
        StorageQuotaService.EnsureCapacity(bytes.LongLength);

        // These read handles protect every already-existing ordinary parent
        // component against rename/replacement throughout the publication.
        using var directory = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(review.Directory, ct);
        if (directory is null || !Owns() || !Missing()) return false;
        string working = Path.Combine(review.Directory, ".pa-story-restore-" + Guid.NewGuid().ToString("N") + ".partial");
        bool kept = false;
        using (var output = DocumentFileIntake.OpenWindowsStage(working, needRead: true))
        {
            try
            {
                DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, working);
                if (!Owns()) return false;
                await output.WriteAsync(bytes.AsMemory(), ct);
                await Task.Run(() => output.Flush(flushToDisk: true), ct);
                output.Position = 0;
                if (output.Length != review.Exact.Size
                    || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(output, ct),
                        Convert.FromHexString(review.Exact.Asset.Sha256))) return false;
                lock (_persistGate)
                {
                    if (!Owns() || !Missing()) return false;
                    kept = HistoryStore.PublishMissingStoryboardStill(owner, review.Checkpoint, review.Exact, review.Limit, Owns, () =>
                    {
                        if (!Owns() || !Missing()) return false;
                        DocumentFileIntake.VerifyWindowsHandle(heldSource.SafeFileHandle, sourcePath);
                        DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, working);
                        if (!DocumentFileIntake.RenameWindowsStage(output.SafeFileHandle, review.Destination)) return false;
                        DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, review.Destination);
                        return Owns();
                    });
                }
            }
            finally
            {
                if (!kept) DocumentFileIntake.DiscardWindowsStage(output.SafeFileHandle);
            }
        }

        if (kept && Owns())
        {
            var row = owner.Messages[review.Exact.ReplyRow];
            try { NotifyMediaChanged(row); }
            catch (Exception) { } // The recorded reference already points to the exact restored file.
        }
        return kept;
    }
}
