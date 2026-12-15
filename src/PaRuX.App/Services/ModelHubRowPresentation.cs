using System;
using System.Globalization;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services;

public static class ModelHubRowPresentation
{
    public sealed record SavedDecodeDisplay(string Detail, string? Scope);

    public static SavedDecodeDisplay InstalledSavedDecode(ManagedModelInfo model, DateTime utcNow, bool italian)
    {
        string? speed = SavedDecodeRate(model, italian);
        if (speed is null)
            return new(italian ? "Nessuna velocità salvata verificabile." : "No confirmable saved speed.", null);
        if (model.SavedDecodeEvidence is not { } evidence
            || !evidence.CanPresent(utcNow, model.LastWriteTimeUtc, model.LastBenchmarkUtc))
            return new(speed + (italian
                ? " (misura storica; dettagli del carico non disponibili). Non è un test Chat attuale."
                : " (historical measurement; workload details unavailable). Not a current Chat test."), null);

        string recorded = evidence.RecordedUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        string counts = italian
            ? $"{evidence.DecodeTokens} token di decodifica sintetica, {evidence.Repetitions} ripetizioni, {evidence.SampleCount} misure salvate."
            : $"{evidence.DecodeTokens} synthetic decode tokens, {evidence.Repetitions} repetitions, {evidence.SampleCount} saved samples.";
        string scope = italian
            ? $"llama-bench · {recorded} · Backend riportato: {evidence.Backend} · Dispositivo riportato: {evidence.ReportedDevice}. {counts} Non verifica GPU fisica, driver o runtime attuali."
            : $"llama-bench · {recorded} · Reported backend: {evidence.Backend} · Reported device: {evidence.ReportedDevice}. {counts} Does not verify current physical GPU, driver or runtime.";
        return new(speed + (italian ? " (storica; non è un test Chat attuale)." : " (historical; not a current Chat test)."), scope);
    }

    public static string? InstalledSavedDecodeBadge(ManagedModelInfo model, bool italian) =>
        SavedDecodeRate(model, italian) is { } speed ? speed + (italian ? " salvati" : " saved") : null;

    private static string? SavedDecodeRate(ManagedModelInfo model, bool italian) =>
        model.SplitSet is null && model.LastBenchmarkTokensPerSecond is double rate && double.IsFinite(rate) && rate > 0
            ? rate.ToString("G4", CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US")) + " tok/s" : null;

    public static string HardwareFit(ModelFitVerdict verdict, string summary) =>
        ModelFitVerdictWords.Of(verdict) + " · " + summary;

    public static string Quantization(string fileName, string? metadataQuantization) =>
        metadataQuantization ?? GgufFileNaming.QuantizationOrUnknown(fileName);

    /// <summary>
    /// Short label for the chat model selector. Identity stays in the selector's Tag,
    /// and the full file/quantization stays in its tooltip and accessible name.
    /// </summary>
    public static string CompactManualLabel(string? alias, string fileName)
    {
        string? name = string.IsNullOrWhiteSpace(alias)
            ? System.IO.Path.GetFileNameWithoutExtension(fileName)
            : alias.Trim();
        return CompactDescription(string.IsNullOrWhiteSpace(name) ? "Unnamed model" : name, 48);
    }

    /// <summary>Catalogue preview only. The full description remains available in Details.</summary>
    public static string CompactDescription(string? description, int maxLength = 108)
    {
        if (string.IsNullOrWhiteSpace(description)) return "Open Details to learn more.";
        string text = string.Join(" ", description.Split((char[]?)null,
            System.StringSplitOptions.RemoveEmptyEntries));
        if (maxLength < 8) maxLength = 8;
        if (text.Length <= maxLength) return text;
        int boundary = text.LastIndexOf(' ', maxLength - 1);
        if (boundary < maxLength / 2) boundary = maxLength - 1;
        return text[..boundary].TrimEnd(' ', ',', ';', ':') + "…";
    }
}
