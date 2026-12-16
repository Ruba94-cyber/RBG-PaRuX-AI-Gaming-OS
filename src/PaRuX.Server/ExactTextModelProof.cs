namespace PaRuX.Server;

/// <summary>In-memory association between explicitly verified model bytes and one
/// actual Core-owned launch. A metadata manifest, PID file or equal replacement
/// descriptor is not a source of this proof.</summary>
internal sealed class ExactTextModelProof
{
    private readonly TextLaunchBinding _launch;
    private readonly string _fullPath;
    private readonly string _sha256;

    private ExactTextModelProof(TextLaunchBinding launch, string fullPath, string sha256)
    {
        _launch = launch;
        _fullPath = fullPath;
        _sha256 = sha256;
    }

    internal static ExactTextModelProof? Create(TextLaunchBinding? launch, string modelPath, string activePath,
        string sha256)
    {
        string? normalized = ModelDiscoveryIdentity.NormalizeSha256(sha256);
        if (normalized is null || launch?.Descriptor is not { } descriptor
            || !SameAbsolutePath(modelPath, activePath) || !SameAbsolutePath(modelPath, descriptor.ModelPath))
            return null;
        return new ExactTextModelProof(launch, Path.GetFullPath(modelPath), normalized);
    }

    // Compare the captured launch object inside the caller's publication gate.
    // Equal argv, PID or model paths cannot transfer the earlier read to a new launch.
    internal static ExactTextModelProof? CreateForCurrentLaunch(TextLaunchBinding expected, TextLaunchBinding? current,
        string modelPath, string activePath, string sha256) =>
        ReferenceEquals(expected, current) ? Create(expected, modelPath, activePath, sha256) : null;

    internal string? DigestFor(TextLaunchBinding current) => ReferenceEquals(_launch, current) ? _sha256 : null;

    internal bool Matches(TextLaunchBinding? current, string? requestedPath, string? activePath, string? expectedSha256) =>
        ReferenceEquals(_launch, current)
        && _sha256 == ModelDiscoveryIdentity.NormalizeSha256(expectedSha256)
        && SameAbsolutePath(_fullPath, requestedPath) && SameAbsolutePath(_fullPath, activePath);

    internal static bool SameAbsolutePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)
            || !Path.IsPathFullyQualified(left) || !Path.IsPathFullyQualified(right))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
