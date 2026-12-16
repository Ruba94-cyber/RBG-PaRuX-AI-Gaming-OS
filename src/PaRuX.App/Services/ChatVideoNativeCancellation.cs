using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PaRuX.Services;

/// <summary>Ask an in-flight local codec operation to cancel without abandoning its task or stream.</summary>
internal static class ChatVideoNativeCancellation
{
    internal static CancellationTokenRegistration Register(CancellationToken token, Action cancel) =>
        token.CanBeCanceled ? token.Register(static state =>
        {
            try { ((Action)state!).Invoke(); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        }, cancel) : default;
}
