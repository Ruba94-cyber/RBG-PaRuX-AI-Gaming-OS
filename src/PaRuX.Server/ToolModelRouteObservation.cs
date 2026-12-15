using System.Runtime.CompilerServices;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One turn's local file observation, not a byte hash or live model attestation.</summary>
internal sealed record ToolModelRouteObservation(string Role, string Path, long SizeBytes, DateTime WriteUtc, DateTime CreatedUtc)
{
    private static readonly ConditionalWeakTable<RouteRequest, ToolModelRouteObservation> Pins = new();
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static ToolModelRouteObservation? Capture(string role, CandidateEvidenceDto candidate)
    {
        try
        {
            if (!PathIsSafe(candidate, out var file)) return null;
            return new(role, file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private static bool PathIsSafe(CandidateEvidenceDto candidate, out FileInfo file)
    {
        file = new FileInfo(candidate.FilePath);
        return System.IO.Path.IsPathFullyQualified(candidate.FilePath) && file.Exists && file.Length > 0
            && file.Length == candidate.SizeBytes && string.Equals(file.Name, candidate.FileName, StringComparison.Ordinal)
            && (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0;
    }

    internal static IReadOnlyList<ToolModelFact> Review(
        IEnumerable<(string Role, CandidateEvidenceDto Candidate)> candidates,
        Func<string, IReadOnlyDictionary<string, double>?> readSavedProbeRates)
    {
        var result = new List<ToolModelFact>();
        foreach (var group in candidates.GroupBy(item => item.Candidate.FileName, StringComparer.OrdinalIgnoreCase))
        {
            // Multiple aliases for one role are harmless only when they identify
            // the same path. A second path may not borrow another file's evidence.
            if (group.Select(item => item.Candidate.FilePath).Distinct(PathComparer).Take(2).Count() != 1
                || group.Select(item => item.Candidate.FileName).Distinct(StringComparer.Ordinal).Take(2).Count() != 1)
                continue;
            // Keep the existing first registered role; a later role must not
            // promote this file on a different fit assessment or saved probe.
            var model = group.First();
            if (model.Candidate.HardwareCompatible != true || Capture(model.Role, model.Candidate) is not { } observation
                || !ModalityRouter.HasPassingSavedToolProbe(readSavedProbeRates(model.Candidate.FilePath))
                || !observation.Matches(model.Role, model.Candidate))
                continue;
            result.Add(new ToolModelFact(group.Key, true, true, model.Candidate.IntelligenceScore ?? 0)
            { ToolObservation = observation });
        }
        return result;
    }

    private bool Matches(string? role, CandidateEvidenceDto candidate) =>
        role == Role && candidate.HardwareCompatible == true && PathComparer.Equals(Path, candidate.FilePath)
        && Capture(Role, candidate) is { } current && current == this;

    internal static RouteRequest? CreatePin(string modelId, ModalityRouteFacts facts)
    {
        ToolModelFact[] matches = facts.TextModels.Where(item => item.ModelId == modelId).Take(2).ToArray();
        if (matches is not [var item] || item.ToolObservation is not { } observation) return null;
        var route = new RouteRequest { Mode = RouteMode.Manual, Role = observation.Role, ExactCandidateFileName = item.ModelId };
        Pins.Add(route, observation);
        return route;
    }

    internal static RouteRequest CopyTo(RouteRequest source, RouteRequest destination)
    {
        if (Pins.TryGetValue(source, out var observation)) Pins.Add(destination, observation);
        return destination;
    }

    // Called before the existing asynchronous runtime admission. This narrows
    // the file request; it makes no claim about bytes loaded after that call.
    internal static bool MatchesPreloadObservation(RouteRequest request, string? role, CandidateEvidenceDto? candidate) =>
        !Pins.TryGetValue(request, out var observation)
        || (candidate is not null && observation.Matches(role, candidate));
}
