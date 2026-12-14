using Microsoft.ML.OnnxRuntime;

namespace PaRuX.Server;

/// <summary>Process-local telemetry policy for the four Core ONNX retrieval loaders.
/// This does not control Windows, provider libraries, downloads or OS network access.</summary>
internal sealed class OnnxRuntimeTelemetryGuard
{
    // Do not load native ORT at Core startup. An opt-out failure is sticky in
    // this process: no candidate or fallback ONNX session may bypass it.
    internal static OnnxRuntimeTelemetryGuard Process { get; } =
        new(OperatingSystem.IsWindows() ? DisableWindowsTelemetry : null);

    private readonly Lazy<bool>? _disabled;

    internal OnnxRuntimeTelemetryGuard(Action? disable)
    {
        if (disable is not null)
            _disabled = new(() =>
            {
                disable();
                return true;
            }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal void EnsureDisabled(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disabled is not null) _ = _disabled.Value;
        cancellationToken.ThrowIfCancellationRequested();
    }

    // The pinned official Windows ORT build collects telemetry by default.
    // The documented environment opt-out does not require opening a session.
    private static void DisableWindowsTelemetry() => OrtEnv.Instance().DisableTelemetryEvents();
}
