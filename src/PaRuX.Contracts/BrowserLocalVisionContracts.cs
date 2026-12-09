namespace PaRuX.Contracts;

public sealed record BrowserLocalVisionRequest(string? PngBase64, string? Goal);
public sealed record BrowserLocalVisionResponse(string Observation);

public static class BrowserLocalVisionLimits
{
    public const int MaximumPngBytes = 12 * 1024 * 1024;
    public const int MaximumEncodedCharacters = 4 * ((MaximumPngBytes + 2) / 3);
    public const int MaximumGoalCharacters = 600;
    public const int MaximumObservationCharacters = 6_000;
}
