namespace PaRuX.Contracts;

/// <summary>Negative publisher evidence only. A compatible declaration (or its absence)
/// does not establish that the exact file can run Chat or pass an evaluation.</summary>
public static class GeneralChatPublisherPipeline
{
    public const string EvaluationRefusal = "candidate_evaluation_pipeline_conflict";

    public static bool IsCanonical(string value) =>
        value.Length is > 0 and <= 128 && value[0] != '-' && value[^1] != '-'
        && !value.Contains("--", StringComparison.Ordinal)
        && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    public static bool AllowsGeneralChat(string? declaration) =>
        declaration is null || IsCanonical(declaration)
        && declaration is not ("feature-extraction" or "sentence-similarity" or "text-ranking");
}
