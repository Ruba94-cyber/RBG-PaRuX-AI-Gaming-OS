namespace PaRuX.Server.Automation;

/// <summary>A stop cancels the exact running generation even if Resume follows immediately.</summary>
internal sealed class AutomationPauseSignal
{
    private readonly object _gate = new();
    private CancellationTokenSource _running = new();
    private bool _paused;

    internal CancellationToken Token
    {
        get { lock (_gate) return _running.Token; }
    }

    internal bool IsPaused
    {
        get { lock (_gate) return _paused; }
        set
        {
            lock (_gate)
            {
                if (_paused == value) return;
                _paused = value;
                if (value)
                {
                    // CancelAsync marks the token cancelled synchronously, without running
                    // a request's callbacks while the generation lock is held.
                    _ = _running.CancelAsync();
                }
                else _running = new();
            }
        }
    }
}
