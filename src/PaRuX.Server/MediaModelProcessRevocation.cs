using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace PaRuX.Server;

/// <summary>Retires the exact already-owned Python child when its captured Internet permission expires.
/// This is process lifetime management, not a network sandbox.</summary>
internal static class MediaModelProcessRevocation
{
    private static readonly ConditionalWeakTable<Process, Binding> Bindings = new();

    internal static void Attach(Process started, CancellationToken epoch)
    {
        if (!epoch.CanBeCanceled) return;
        var binding = new Binding(started, epoch);
        Bindings.Add(started, binding);
        try { binding.Subscribe(); }
        catch
        {
            binding.StopListening();
            throw;
        }
    }

    internal static void StopListening(Process process)
    {
        if (Bindings.TryGetValue(process, out Binding? binding)) binding.StopListening();
    }

    internal static bool IsRevoked(Process process) =>
        Bindings.TryGetValue(process, out Binding? binding) && binding.Epoch.IsCancellationRequested;

    internal static void ThrowIfRevoked(Process process)
    {
        if (IsRevoked(process))
            throw new InvalidOperationException("Internet access was switched off; the network-capable speech worker stopped.");
    }

    private sealed class Binding(Process process, CancellationToken epoch)
    {
        private readonly object _gate = new();
        private CancellationTokenRegistration _registration;
        private bool _finished;
        internal CancellationToken Epoch { get; } = epoch;

        internal void Subscribe()
        {
            lock (_gate)
            {
                if (_finished) return;
                process.Exited += OnExit;
                CancellationTokenRegistration registration = Epoch.UnsafeRegister(static value =>
                {
                    var child = (Process)value!;
                    try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                        or NotSupportedException or UnauthorizedAccessException) { }
                }, process);
                if (_finished) registration.Unregister();
                else _registration = registration;
            }
            if (process.HasExited) StopListening();
        }

        private void OnExit(object? sender, EventArgs args) => StopListening();

        internal void StopListening()
        {
            lock (_gate)
            {
                if (_finished) return;
                _finished = true;
                process.Exited -= OnExit;
                _registration.Unregister();
            }
        }
    }
}
