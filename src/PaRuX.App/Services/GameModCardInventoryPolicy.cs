using System;
using System.Linq;
using System.Threading;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal enum GameModCardReadKind { Result, Unknown, Offline, Error }
internal sealed record GameModCardRead(GameModCardReadKind Kind, GameModDropInCardInventoryDto? Value = null);
internal enum GameModCardState { Ready, Empty, Unknown, Deferred, Offline, Error }
internal enum GameModCardPrerequisiteChain { Unavailable, None, Verified, Unverified }

internal static class GameModCardInventoryPolicy
{
    internal static bool IsEligible(ManualGameDto game) =>
        game.Kind == ManualEntryKinds.Game && string.IsNullOrWhiteSpace(game.EmulatorId) &&
        string.IsNullOrWhiteSpace(game.GameFilePath) && InventoryPath(game.Id) != null;

    internal static string? InventoryPath(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 100 || id is "." or ".." ||
            id.Any(c => char.IsControl(c) || c is '/' or '\\'))
            return null;
        return "/api/v1/gaming/library/" + Uri.EscapeDataString(id) + "/mods/drop-in";
    }

    internal static GameModCardState State(GameModCardRead read) => read.Kind switch
    {
        GameModCardReadKind.Offline => GameModCardState.Offline,
        GameModCardReadKind.Error => GameModCardState.Error,
        GameModCardReadKind.Result => read.Value switch
        {
            { State: "gaming" } => GameModCardState.Deferred,
            { State: "verified-empty", Items.Count: 0 } => GameModCardState.Empty,
            { State: "available", Items.Count: > 0 and <= 200 } value when value.Items.All(item =>
                IsKnownReceipt(item) && item.State is not ("unverified" or "unsafe") && item.ArchiveState != "unverified") =>
                GameModCardState.Ready,
            _ => GameModCardState.Unknown
        },
        _ => GameModCardState.Unknown
    };

    internal static GameModCardPrerequisiteChain PrerequisiteChain(GameModDropInCardReceiptDto item) =>
        item.TransitiveDependencyState switch
        {
            null => GameModCardPrerequisiteChain.Unavailable,
            "none" => GameModCardPrerequisiteChain.None,
            "verified" => GameModCardPrerequisiteChain.Verified,
            _ => GameModCardPrerequisiteChain.Unverified
        };

    internal static bool IsKnownReceipt(GameModDropInCardReceiptDto? item) =>
        item?.ReceiptId is { Length: 32 } id && id.All(Uri.IsHexDigit) &&
        item.State is "installed" or "backup-only" or "missing" or "changed" or "unsafe" or "unverified" &&
        item.ArchiveState is "none" or "staged" or "pending" or "unverified";
}

/// <summary>Single UI-thread owner of one inline card read; closing/replacement invalidates ownership before cancellation.</summary>
internal sealed class GameModCardInventoryRequests : IDisposable
{
    private CancellationTokenSource _view = new();
    private CancellationTokenSource? _current;

    internal CancellationTokenSource Begin()
    {
        Close();
        return _current = CancellationTokenSource.CreateLinkedTokenSource(_view.Token);
    }

    internal bool IsCurrent(CancellationTokenSource request) =>
        ReferenceEquals(_current, request) && !request.IsCancellationRequested;

    internal void Close()
    {
        var previous = _current;
        _current = null;
        previous?.Cancel();
    }

    internal void CancelView()
    {
        Close();
        _view.Cancel();
        _view.Dispose();
        _view = new();
    }

    internal void Complete(CancellationTokenSource request)
    {
        if (ReferenceEquals(_current, request)) _current = null;
        request.Dispose();
    }

    public void Dispose()
    {
        Close();
        _view.Cancel();
        _view.Dispose();
    }
}
