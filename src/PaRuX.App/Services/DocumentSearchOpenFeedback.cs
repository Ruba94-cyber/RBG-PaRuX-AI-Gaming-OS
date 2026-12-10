using System;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>UI-thread ownership of feedback, not cancellation of an admitted document open.</summary>
internal sealed class DocumentSearchOpenFeedback
{
    internal sealed class ResultList { }

    private ResultList? _current;
    private object? _latestClick;
    private bool _suspended;

    public ResultList BeginResults()
    {
        RetireResults();
        return _current = new ResultList();
    }

    public void RetireResults()
    {
        _current = null;
        _latestClick = null;
    }

    public void Suspend()
    {
        _suspended = true;
        _latestClick = null;
    }

    public void Resume() => _suspended = false;

    public Task OpenAsync(ResultList displayed, Func<Task<string>> open, Action<string> publish) =>
        OpenReviewedAsync(displayed, async _ => await open(), publish);

    public async Task OpenReviewedAsync(ResultList displayed, Func<Func<bool>, Task<string?>> open, Action<string> publish)
    {
        if (_suspended || !ReferenceEquals(_current, displayed)) return;

        var click = new object();
        _latestClick = click;
        bool IsCurrent() => !_suspended && ReferenceEquals(_current, displayed) && ReferenceEquals(_latestClick, click);
        string? status = await open(IsCurrent);
        if (status is not null && IsCurrent()) publish(status);
    }
}
