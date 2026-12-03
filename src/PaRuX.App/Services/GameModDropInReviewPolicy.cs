using System;
using System.IO;
using System.Linq;
using System.Threading;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class GameModDropInReviewPolicy
{
    internal static bool CanRemove(string? state, string? archiveState) =>
        archiveState == "none" && state is "installed" or "missing";

    internal static bool CanStageBackup(string? state, string? archiveState, string? hash) =>
        state == "installed" && archiveState is "none" or "pending" &&
        hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    internal static bool CanRestoreBackup(string? state, string? archiveState, string? hash) =>
        state == "backup-only" && archiveState == "staged" && hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    internal static bool IsConfirmedRestore(GameModDropInReceiptDto reviewed, GameModDropInReceiptDto? result) =>
        CanRestoreBackup(reviewed.State, reviewed.ArchiveState, reviewed.InstalledSha256) &&
        result is { State: "installed", ArchiveState: "staged" } &&
        string.Equals(result.Id, reviewed.Id, StringComparison.Ordinal) &&
        string.Equals(result.InstalledSha256, reviewed.InstalledSha256, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(result.InstalledFile, reviewed.InstalledFile, StringComparison.OrdinalIgnoreCase);

    private static bool IsReviewIdentity(string? id, string? digest) =>
        id is { Length: 32 } && id.All(Uri.IsHexDigit) &&
        digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    internal static GameModDropInDetachPreviewRequest? DetachReviewRequest(
        GameModDropInReceiptDto? selected, bool closedConfirmed) =>
        closedConfirmed && selected is { State: "installed", ArchiveState: "staged" } &&
        IsReviewIdentity(selected.Id, selected.InstalledSha256)
            ? new(selected.Id, selected.InstalledSha256) : null;

    internal static GameModDetachReviewResult BindDetachReview(
        GameModDropInDetachPreviewRequest request, GameModDropInDetachPreviewDto? result)
    {
        if (!IsReviewIdentity(request.ReceiptId, request.InstalledSha256) ||
            result is not { State: "verified-pair" } ||
            !string.Equals(result.ReceiptId, request.ReceiptId, StringComparison.Ordinal) ||
            !string.Equals(result.InstalledSha256, request.InstalledSha256, StringComparison.OrdinalIgnoreCase))
            return new(false, GameModReverseReview.Unknown);

        return new(true, result.ReverseDependencyState switch
        {
            "clear" => GameModReverseReview.Clear,
            "blocked" => GameModReverseReview.Blocked,
            _ => GameModReverseReview.Unknown
        });
    }

    internal static bool Matches(string? expectedHash, string? expectedFolder, string? expectedAsset,
        string? actualHash, string? actualFolder, string? actualAsset)
    {
        if (expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit) ||
            !string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(expectedAsset) || string.IsNullOrWhiteSpace(actualAsset) ||
            !string.Equals(expectedAsset.Replace('\\', '/'), actualAsset.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            if (string.IsNullOrWhiteSpace(expectedFolder) || string.IsNullOrWhiteSpace(actualFolder) ||
                !Path.IsPathFullyQualified(expectedFolder) || !Path.IsPathFullyQualified(actualFolder))
                return false;
            StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedFolder)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(actualFolder)), pathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}


internal enum GameModReverseReview { Unknown, Clear, Blocked }
internal readonly record struct GameModDetachReviewResult(bool PairVerified, GameModReverseReview Dependencies);

/// <summary>Single dialog-thread ownership of one read-only review.</summary>
internal sealed class GameModDetachReviewAttempt : IDisposable
{
    private CancellationTokenSource? _current;
    private bool _closed;
    internal bool IsBusy => _current is not null;

    internal CancellationTokenSource? TryBegin() =>
        _closed || _current != null ? null : (_current = new CancellationTokenSource());

    internal bool Owns(CancellationTokenSource attempt) =>
        !_closed && ReferenceEquals(_current, attempt) && !attempt.IsCancellationRequested;

    internal void Invalidate()
    {
        var previous = _current;
        _current = null;
        previous?.Cancel();
    }

    internal void Finish(CancellationTokenSource attempt)
    {
        if (ReferenceEquals(_current, attempt)) _current = null;
        attempt.Dispose();
    }

    public void Dispose()
    {
        _closed = true;
        Invalidate();
    }
}
