using System;
using System.IO;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services;

/// <summary>Review the locally selected GGUF header/metadata and later typed acknowledgements.
/// Does not hash the file, check inference/fit, or establish publisher integrity.</summary>
internal static class CorporateLocalImportEvidence
{
    internal sealed record SourceObservation(string FullPath, string FileName, long SizeBytes, DateTime WriteUtc);
    internal sealed record ImportedFile(string FileName, string ManagedPath);
    internal enum ChatAssignment { Unconfirmed, Explicit, MatchesDefault }

    internal static SourceObservation? ObserveSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CorporateModelImportPolicy.IsMaterializedLocalSource(path)) return null;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || !CorporateModelImportPolicy.IsAcceptableModel(file.Name, file.Length)) return null;
            var observed = new SourceObservation(file.FullName, file.Name, file.Length, file.LastWriteTimeUtc);
            if (!CorporateModelImportPolicy.IsMaterializedLocalSource(observed.FullPath)
                || !CorporateModelImportPolicy.HasGgufHeader(observed.FullPath)) return null;
            file.Refresh();
            return file.Exists && file.Length == observed.SizeBytes && file.LastWriteTimeUtc == observed.WriteUtc ? observed : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // A numeric prefix preserves the original GGUF name (including case,
    // quantization and lane markers) without allowing arbitrary relabeling.
    internal static string? ChooseLibraryName(SourceObservation source, string copyNumber)
    {
        string original = source.FileName;
        if (!CorporateModelImportPolicy.IsAcceptableModel(original, source.SizeBytes)
            || original != original.Trim()
            || original.Any(c => c is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*' || char.IsControl(c)))
            return null;
        if (copyNumber.Length == 0) return original;

        if (copyNumber.Length > 3 || copyNumber[0] == '0' || copyNumber.Any(c => c is < '0' or > '9')
            || copyNumber == "1"
            || CorporateModelImportPolicy.IsFallbackOnlyModelPath(original)
            || GgufFileNaming.TryParseSplitPart(original, out _)
            || GgufFileNaming.IsAuxiliaryHead(source.FullPath))
            return null;

        string separate = "local-copy-" + copyNumber + "-" + original;
        return CorporateModelImportPolicy.IsAcceptableModel(separate, source.SizeBytes) ? separate : null;
    }

    internal static ImportedFile? MatchImport(string selectedName, long selectedBytes,
        string? managedDirectory, ManagedModelInfo? reported)
    {
        if (reported is null || reported.SplitSet is not null
            || !CorporateModelImportPolicy.IsAcceptableModel(selectedName, selectedBytes)
            || selectedName != selectedName.Trim()
            || selectedName.Any(c => c is '/' or '\\' or ':' || char.IsControl(c))
            || !string.Equals(reported.FileName, selectedName, StringComparison.Ordinal)
            || reported.SizeBytes != selectedBytes || string.IsNullOrWhiteSpace(managedDirectory)
            || !Path.IsPathFullyQualified(managedDirectory))
            return null;

        try
        {
            string expected = Path.GetFullPath(Path.Combine(managedDirectory, selectedName));
            return string.Equals(reported.FilePath, expected, StringComparison.Ordinal)
                ? new ImportedFile(selectedName, expected) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static ChatAssignment CheckChatAssignment(ImportedFile imported, ModelRoleStatus? reported)
    {
        if (reported is not { Role: "standard", Kind: "text", FileExists: true, IsSubstituted: false }
            || !string.Equals(imported.ManagedPath, reported.ModelPath, StringComparison.Ordinal))
            return ChatAssignment.Unconfirmed;

        if (reported.IsOverridden && reported.OverrideOrigin == "user") return ChatAssignment.Explicit;
        if (!reported.IsOverridden && reported.OverrideOrigin is null) return ChatAssignment.MatchesDefault;
        return ChatAssignment.Unconfirmed;
    }

    internal static string DescribeAssignment(ImportedFile imported, ChatAssignment match, bool italian) =>
        match switch
        {
            ChatAssignment.Explicit => italian
                ? "Importato e assegnato alla Chat: " + imported.FileName + ". Il caricamento non è stato verificato."
                : "Imported and assigned to Chat: " + imported.FileName + ". Model loading was not verified.",
            ChatAssignment.MatchesDefault => italian
                ? "Importato: " + imported.FileName + ". Core lo indica come predefinito per la Chat. Il caricamento non è stato verificato."
                : "Imported: " + imported.FileName + ". Core reports it as the Chat default. Model loading was not verified.",
            _ => italian
                ? "Modello importato, ma assegnazione alla Chat non confermata. Controlla il modello selezionato prima di riprovare."
                : "Model imported, but Chat assignment is unconfirmed. Check the current selection before retrying."
        };
}
