using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>A stable literal name accepted by PaRuX on every supported host and after relocation.</summary>
internal static class PortableLeafName
{
    internal static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255 ||
            name.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*']) >= 0 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Any(char.IsControl) ||
            name.EndsWith(' ') || name.EndsWith('.')) return false;

        int extension = name.IndexOf('.');
        string stem = extension >= 0 ? name[..extension].TrimEnd(' ') : name;
        return !AgentRepositoryAliasValidation.IsWindowsReservedDeviceName(stem);
    }
}
