namespace PaRuX.Contracts;

public sealed record PlayniteImportRequest(string? Folder, IReadOnlyList<string>? GameIds, bool Consent);

public sealed record PlayniteGamePreviewDto(
    string Id, string Name, string Platform, string Kind, bool Importable, string SkipReason, bool HasCover, long PlaySeconds, bool Favorite);

/// <summary>Owner-local readback; the receipt binds eligible translated rows, not executable or cover bytes.</summary>
public sealed record PlayniteReviewedLibraryPreview(IReadOnlyList<PlayniteGamePreviewDto> Games, string? Receipt)
{
    public const int MaximumGames = 10_000;
}

public sealed record PlayniteReviewedImportRequest(string? Receipt, bool Consent)
{
    public static bool IsCanonicalReceipt(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public sealed record PlayniteImportedGameDto(string Id, string Name, string CoverPath, string TitleKey);

public sealed record PlayniteImportResultDto(
    int Imported, int AlreadyInLibrary, int Skipped, IReadOnlyList<PlayniteImportedGameDto> Games, IReadOnlyList<string> Problems);
