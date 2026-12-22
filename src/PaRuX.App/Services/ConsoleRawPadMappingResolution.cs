using System;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Services;

internal static class ConsoleRawPadMappingResolution
{
    internal static (PadMapping? Mapping, string Source) Resolve(string deviceId, ushort vendorId, ushort productId,
        int buttonCount, int axisCount, int switchCount, Func<RawPadMappingStore> openStore)
    {
        try
        {
            PadMapping? saved = openStore().Load(deviceId, out string? error);
            if (error is not null) return (null, "saved device mapping is unavailable");
            if (saved is not null) return (saved, "saved device mapping");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, "saved device mapping is unavailable");
        }

        // Only a missing saved profile may use the built-in or generic layout.
        PadMappingPreset? preset = PadMappingPresets.Find(vendorId, productId);
        if (preset is not null)
            return (preset.Mapping.Clone(), $"built-in preset '{preset.Id}' ({(preset.Verified ? "verified" : "UNVERIFIED on hardware")})");
        // Last resort: a conservative generic HID layout (UNVERIFIED), only for devices that look like a gamepad.
        if (GenericRawPadMapping.TryBuild(buttonCount, axisCount, switchCount, out PadMapping? generic, out string why) && generic is not null)
            return (generic, "generic fallback (UNVERIFIED for this model)");
        return (null, $"no saved mapping, no preset, and the generic fallback refused it: {why}");
    }
}
