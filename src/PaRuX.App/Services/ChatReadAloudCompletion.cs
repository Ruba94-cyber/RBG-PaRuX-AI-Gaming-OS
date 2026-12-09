using System;
using System.Threading;

namespace PaRuX.Services;

/// <summary>Apply a native audio completion only to the attempt still active on the UI thread.</summary>
internal static class ChatReadAloudCompletion
{
    internal static Action ForAttempt(CancellationTokenSource attempt, Func<CancellationTokenSource?> current,
        Action<Action> post, Action stop) =>
        () => post(() =>
        {
            if (ReferenceEquals(current(), attempt)) stop();
        });
}
