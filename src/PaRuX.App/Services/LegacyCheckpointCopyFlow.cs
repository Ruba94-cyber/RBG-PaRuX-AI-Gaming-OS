using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal sealed record LegacyCheckpointInventoryItem(string FileName, string FamilyId, long SizeBytes);
internal sealed record LegacyCheckpointReview(string ReviewId, string FileName, long SizeBytes,
    string Sha256, string Family, string DestinationFolder);
internal sealed record LegacyCheckpointCopyReply(string? Status, string? Reason, string? Error = null);

internal enum LegacyCheckpointCopyResult
{
    Superseded, Busy, ReviewUnavailable, Declined, Refused, Copied, AlreadyInstalled, Unconfirmed
}

/// <summary>One reviewed file, one consent, one copy dispatch. A lost copy response is never retried.</summary>
internal sealed class LegacyCheckpointCopyFlow
{
    private int _running;
    internal bool IsBusy => Volatile.Read(ref _running) != 0;

    internal static bool IsReviewable(LegacyCheckpointInventoryItem item) =>
        item is { FileName: { Length: > 0 and <= 240 } name, FamilyId: { Length: > 0 and <= 100 },
            SizeBytes: > 0 and <= 48L * 1024 * 1024 * 1024 }
        && name == name.Trim() && name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
        && name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) < 0 && !name.Any(char.IsControl)
        && item.FamilyId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal async Task<LegacyCheckpointCopyResult> RunAsync(LegacyCheckpointInventoryItem selected,
        Func<LegacyCheckpointInventoryItem, CancellationToken, Task<LegacyCheckpointReview>> prepare,
        Func<LegacyCheckpointReview, Task<bool>> confirm,
        Func<string, Task<LegacyCheckpointCopyReply>> copy,
        Func<bool> isCurrent, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && isCurrent();
        if (!Current()) return LegacyCheckpointCopyResult.Superseded;
        if (!IsReviewable(selected)) return LegacyCheckpointCopyResult.ReviewUnavailable;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return LegacyCheckpointCopyResult.Busy;
        try
        {
            LegacyCheckpointReview reply;
            try { reply = await prepare(selected, ct); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { return Current() ? LegacyCheckpointCopyResult.ReviewUnavailable : LegacyCheckpointCopyResult.Superseded; }
            if (!Current()) return LegacyCheckpointCopyResult.Superseded;
            if (reply is not { ReviewId: { Length: 32 }, Sha256: { Length: 64 } }
                || !Guid.TryParseExact(reply.ReviewId, "N", out _)
                || !reply.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
                || reply.FileName != selected.FileName || reply.SizeBytes != selected.SizeBytes
                || reply.Family != selected.FamilyId || reply.DestinationFolder is not ("checkpoints" or "diffusion_models"))
                return LegacyCheckpointCopyResult.ReviewUnavailable;

            bool approved;
            try { approved = await confirm(reply); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { return Current() ? LegacyCheckpointCopyResult.ReviewUnavailable : LegacyCheckpointCopyResult.Superseded; }
            if (!Current()) return LegacyCheckpointCopyResult.Superseded;
            if (!approved) return LegacyCheckpointCopyResult.Declined;

            // This method owns the single attempt even if the initiating panel has disappeared.
            try
            {
                LegacyCheckpointCopyReply outcome = await copy(reply.ReviewId);
                if (outcome is { Status: "copied", Reason: "original_preserved" }) return LegacyCheckpointCopyResult.Copied;
                if (outcome is { Status: "already_installed", Reason: "exact_bytes_already_present" }) return LegacyCheckpointCopyResult.AlreadyInstalled;
                if (outcome?.Status is "refused" or "busy" || outcome?.Error == "checkpoint_migration_paused_for_gaming")
                    return LegacyCheckpointCopyResult.Refused;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            return LegacyCheckpointCopyResult.Unconfirmed;
        }
        finally { Volatile.Write(ref _running, 0); }
    }
}
