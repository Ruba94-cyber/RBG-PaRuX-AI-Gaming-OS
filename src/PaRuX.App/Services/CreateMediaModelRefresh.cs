using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One inventory read pair per visible Create epoch or completed setting write. Used on the UI thread.</summary>
internal sealed class CreateMediaModelRefresh(
    Func<CancellationToken, Task<MediaLaneStatus>> getLane,
    Func<CancellationToken, Task<List<MediaCheckpointStatus>>> getCheckpoints,
    Action changed)
{
    internal sealed record Read<T>(T? Value, Exception? Error) where T : class;
    internal sealed record Batch(Read<MediaLaneStatus> Lane, Read<List<MediaCheckpointStatus>> Checkpoints)
    {
        internal MediaCheckpointStatus? ForKind(string kind) => Checkpoints.Value?.Find(
            entry => string.Equals(entry.Type, kind, StringComparison.Ordinal));
    }

    private volatile bool _visible;
    private bool _writing;
    private CancellationTokenSource? _read;
    private long _visibilityEpoch;
    private long _videoPreferenceRevision;
    private bool _videoPreferenceWriting;
    private long _imagePreferenceRevision;
    private volatile bool _imagePreferenceWriting;
    private long _imagePreferenceWriteEpoch;
    private volatile CreateImagePreference? _imagePreference;

    internal CreateImagePreference? ReadImagePreference() =>
        _visible && !_imagePreferenceWriting ? _imagePreference : null;

    private void ObserveImagePreference(Batch? batch)
    {
        MediaCheckpointStatus? route = batch?.Checkpoints.Value is { } entries
            && entries.Where(entry => entry?.Type == "image").Take(2).ToArray() is [var exact] ? exact : null;
        string? lane = batch?.Lane.Value?.Lane;
        CreateImagePreference? observed = lane is "Standard" or "Uncensored" or "Automatic"
            && route is { RoutingRefusalCode: null }
            && !string.IsNullOrWhiteSpace(route.CurrentFile) && !string.IsNullOrWhiteSpace(route.Template)
            && route.RoutingMode is "Automatic" or "Prefer" or "Force"
            && (!route.IsCheckpointPinned || !string.IsNullOrWhiteSpace(route.PinnedFile))
            ? new(_imagePreferenceRevision, lane, route.CurrentFile, route.Template, route.Family,
                route.IsCheckpointPinned, route.PinnedFile, route.IsOverridden, route.RoutingMode, route.RoutingUsesOverride)
            : null;
        if (observed == _imagePreference) return;
        ++_imagePreferenceRevision;
        _imagePreference = observed is null ? null : observed with { Revision = _imagePreferenceRevision };
    }


    // Create's local write epoch only. This does not pin or attest Core routing.
    internal long? ReadVideoPreferenceRevision() => _videoPreferenceWriting ? null : _videoPreferenceRevision;
    internal Batch? Current { get; private set; }

    internal void Observe(bool loadedAndVisible)
    {
        if (_visible == loadedAndVisible) return;
        _visible = loadedAndVisible;
        _visibilityEpoch++;
        ObserveImagePreference(null);
        Invalidate();
        if (_visible && !_writing) _ = RefreshAsync();
    }

    internal async Task MutateAsync(Func<Task> write, Action<Exception> report, bool affectsVideoPreference = false,
        bool affectsImagePreference = false)
    {
        if (!_visible || _writing || Current is null) return;
        _writing = true;
        if (affectsVideoPreference)
        {
            // Even a rejected/ambiguous write could have reached Core. Never revive
            // an older draft, including a same-value choice or a return to the old value.
            ++_videoPreferenceRevision;
            _videoPreferenceWriting = true;
        }
        if (affectsImagePreference)
        {
            _imagePreferenceWriting = true;
            ++_imagePreferenceRevision;
            ++_imagePreferenceWriteEpoch;
            _imagePreference = null;
        }
        long imagePreferenceWriteEpoch = _imagePreferenceWriteEpoch;
        long videoPreferenceRevision = _videoPreferenceRevision;
        long visibility = _visibilityEpoch;
        Invalidate();
        Exception? error = null;
        try { await write(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { error = ex; }
        catch (OperationCanceledException) { }
        finally { _writing = false; }

        try
        {
            if (!_visible) return;
            Task<bool> refresh = RefreshAsync();
            if (await refresh && error != null && _visibilityEpoch == visibility)
                report(error);
        }
        finally
        {
            if (affectsVideoPreference && _videoPreferenceRevision == videoPreferenceRevision)
                _videoPreferenceWriting = false;
            if (affectsImagePreference && _imagePreferenceWriteEpoch == imagePreferenceWriteEpoch)
                _imagePreferenceWriting = false;
        }
    }

    private void Invalidate()
    {
        CancellationTokenSource? prior = _read;
        _read = null;
        Current = null;
        prior?.Cancel();
        changed();
    }

    private async Task<bool> RefreshAsync()
    {
        using var read = new CancellationTokenSource();
        _read = read;
        try
        {
            var lane = CaptureAsync(getLane, read.Token);
            var models = CaptureAsync(getCheckpoints, read.Token);
            await Task.WhenAll(lane, models);
            if (!_visible || !ReferenceEquals(_read, read) || read.IsCancellationRequested) return false;
            Current = new Batch(await lane, await models);
            ObserveImagePreference(Current);
            changed();
            return _visible && ReferenceEquals(_read, read) && !read.IsCancellationRequested;
        }
        finally
        {
            if (ReferenceEquals(_read, read)) _read = null;
        }
    }

    private static async Task<Read<T>> CaptureAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
        where T : class
    {
        try { return new(await operation(token), null); }
        catch (Exception ex) { return new(null, ex); }
    }
}
