using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>One complete single-adapter NVIDIA snapshot. Not a per-process allocation.</summary>
public readonly record struct GamingVramSample(Guid Adapter, int UsedMib)
{
    internal bool IsValid => Adapter != Guid.Empty && UsedMib >= 0;
    public override string ToString() => "Single NVIDIA memory observation";
}

internal readonly record struct GamingVramBinding(bool CanObserve, Guid? RequiredAdapter)
{
    internal bool Admits(GamingVramSample sample) =>
        CanObserve && sample.IsValid && (RequiredAdapter is null || RequiredAdapter == sample.Adapter);

    internal static GamingVramBinding FromCurrentTextLaunch(TextLaunchBinding? launch) =>
        launch is null ? new(true, null)
        : launch.Descriptor is { } descriptor && launch.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding)
            ? FromSelection(descriptor.Backend, descriptor.Arguments, descriptor.Environment)
            : default;

    internal static GamingVramBinding FromSelection(string backend, IEnumerable<string> arguments, IEnumerable<string> variables)
    {
        if (backend != "text-cuda") return new(true, null);
        Guid? pin = null;
        const string visibleDevices = "CUDA_VISIBLE_DEVICES=";
        foreach (string variable in variables)
        {
            if (!variable.StartsWith(visibleDevices, StringComparison.OrdinalIgnoreCase)) continue;
            if (pin.HasValue || !ComfyCalibrationVramObservation.TryReadNvidiaUuid(variable.AsSpan(visibleDevices.Length), out Guid selected))
                return default; // CUDA ordinals, lists and partial GPU/MIG identifiers are not whole-adapter IDs.
            pin = selected;
        }
        foreach (string argument in arguments)
        {
            if (argument.StartsWith("--main-gpu=", StringComparison.Ordinal)
                || argument.StartsWith("--device=", StringComparison.Ordinal))
            {
                // With one exact visible UUID CUDA0 / main 0 can name only
                // that device; without it we never equate runtime and nvidia-smi ordinals.
                if (!pin.HasValue || argument is not ("--main-gpu=0" or "--device=CUDA0"))
                    return default;
            }
            if (argument.StartsWith("--tensor-split=", StringComparison.Ordinal)
                || argument.StartsWith("--spec-draft-device=", StringComparison.Ordinal))
                return default;
        }
        return new(true, pin);
    }

    internal static async Task<GamingVramSample?> ReadBaselineAsync(
        Func<CancellationToken, Task<GamingVramSample?>> sample, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var launch = LocalAiProcessManager.ReadTextLaunchBinding();
        GamingVramBinding binding = FromCurrentTextLaunch(launch);
        if (!binding.CanObserve) return null;
        var observed = await GamingVramReleaseVerifier.ReadBaselineAsync(sample, ct).ConfigureAwait(false);
        return ReferenceEquals(launch, LocalAiProcessManager.ReadTextLaunchBinding())
            && observed is { } value && binding.Admits(value) ? value : null;
    }
}
