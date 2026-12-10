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

    public async Task OpenAsync(ResultList displayed, Func<Task<string>> open, Action<string> publish)
    {
        if (_suspended || !ReferenceEquals(_current, displayed)) return;

        var click = new object();
        _latestClick = click;
        string status = await open();
        if (!_suspended && ReferenceEquals(_current, displayed) && ReferenceEquals(_latestClick, click))
            publish(status);
    }
}
