using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services;

public sealed partial class ChatSession
{
    internal sealed record FullNarrationCopyReview(HistoryStore.NamedStoryboardCheckpoint Checkpoint,
        ChatCharacterReferencePolicy.NarrationPickerSelection Selection, ChatFullStoryNarrationCopy.Exact Exact,
        long Visit);

    internal FullNarrationCopyReview? PrepareFullNarrationCopy(Conversation owner, long visit,
        ChatMessage marker, StoryNarrationReceipt receipt)
    {
        if (!OperatingSystem.IsWindows() || !ReferenceEquals(Conversation, owner) || ConversationRevision != visit
            || !CanReviewStoryNarrationPicker
            || ChatCharacterReferencePolicy.CaptureDisplayedNarrationVerification(owner, marker, receipt) is not { } selection
            || ChatFullStoryNarrationCopy.Capture(owner, selection.Number) is not { } exact
            || HistoryStore.CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true) is not { } checkpoint
            || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
            || ChatFullStoryNarrationCopy.Capture(checkpoint.Conversation, selection.Number) != exact)
            return null;
        var review = new FullNarrationCopyReview(checkpoint, selection, exact, visit);
        return OwnsFullNarrationCopy(owner, review) ? review : null;
    }

    internal bool OwnsFullNarrationCopy(Conversation owner, FullNarrationCopyReview review) =>
        ReferenceEquals(owner, Conversation) && ConversationRevision == review.Visit && !owner.IsIncognito
        && CanReviewStoryNarrationPicker
        && ChatCharacterReferencePolicy.MatchesNarrationVerification(owner, review.Selection)
        && ChatFullStoryNarrationCopy.Capture(owner, review.Exact.Number) == review.Exact;

    internal async Task<string?> SaveFullNarrationCopyAsync(Conversation owner, FullNarrationCopyReview review,
        string folder, Func<bool> ownsView, CancellationToken ct)
    {
        bool Owns() => !ct.IsCancellationRequested && ownsView() && OwnsFullNarrationCopy(owner, review);
        if (!OperatingSystem.IsWindows() || !Owns() || !Path.IsPathFullyQualified(folder)
            || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, review.Checkpoint))
            return null;

        string targetFolder = Path.GetFullPath(folder);
        string relative = Path.GetRelativePath(AppPaths.PaRuXRoot, targetFolder);
        if (!Path.IsPathFullyQualified(relative)
            && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null; // Only a separate owner-selected folder, not PaRuX-managed data.

        var exact = review.Exact;
        string sourceFolder = StoryNarrationWav.ScopedDirectory(StoryNarrationRoot, exact.Target);
        using var sourceDirectory = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(sourceFolder, ct);
        using var outputDirectory = LocalDepthPackStorage.TryOpenExistingLocalReadDirectory(targetFolder, ct);
        if (sourceDirectory is null || outputDirectory is null || !Owns()) return null;

        string source = Path.Combine(sourceFolder, Guid.ParseExact(exact.Receipt.AssetId, "N").ToString("N") + ".wav");
        await using var held = StoryNarrationWav.OpenOrdinaryWindowsStageRead(source);
        byte[]? bytes = await ChatFullStoryNarrationCopy.ReadHeldAsync(held, exact.Receipt, Owns, ct);
        if (bytes is null || !Owns()) return null;
        DocumentFileIntake.VerifyWindowsHandle(held.SafeFileHandle, source);

        string name = FormattableString.Invariant($"parux-scene-{exact.Number}-narration-{Guid.NewGuid():N}.wav");
        string destination = Path.Combine(targetFolder, name);
        string pending = destination + ".partial";
        bool published = false;
        using var stage = DocumentFileIntake.OpenWindowsStage(pending, needRead: true);
        try
        {
            DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, pending);
            if (!Owns()) return null;
            await stage.WriteAsync(bytes.AsMemory(), ct);
            await Task.Run(() => stage.Flush(flushToDisk: true), ct);
            stage.Position = 0;
            if (stage.Length != exact.Receipt.SizeBytes || !CryptographicOperations.FixedTimeEquals(
                await SHA256.HashDataAsync(stage, ct), Convert.FromHexString(exact.Receipt.Sha256)) || !Owns()) return null;

            lock (_persistGate)
            {
                if (!Owns()) return null;
                HistoryStore.PublishReviewedFullStoryNarration(owner, review.Checkpoint, exact, Owns, () =>
                {
                    if (!Owns()) return false;
                    DocumentFileIntake.VerifyWindowsHandle(held.SafeFileHandle, source);
                    DocumentFileIntake.VerifyWindowsHandle(stage.SafeFileHandle, pending);
                    if (!Owns()) return false;
                    published = DocumentFileIntake.RenameWindowsStage(stage.SafeFileHandle, destination);
                    return published;
                });
            }
            return published ? name : null;
        }
        finally
        {
            // The final copy belongs to the user once published; never remove
            // it in a late callback. Cleanup is only on this held stage handle.
            if (!published) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle);
        }
    }
}
