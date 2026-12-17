namespace PaRuX.Server;

/// <summary>Plugin identifiers and versions are literal storage leaves, not arbitrary path components.</summary>
internal static class PluginBundlePathLeaves
{
    internal static string NormalizeId(string raw, string label)
    {
        string value = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length is < 3 or > 96 || value.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
            || !PortableLeafName.IsValid(value))
            throw new InvalidDataException(label + " must be a portable folder name of 3-96 characters using letters, digits, -, _ or .");
        return value;
    }

    internal static string NormalizeVersion(string raw)
    {
        string value = (raw ?? string.Empty).Trim();
        if (value.Length is < 1 or > 64 || value.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '+'))
            || !PortableLeafName.IsValid(value))
            throw new InvalidDataException("Plugin version must be a portable folder name.");
        return value;
    }
}
