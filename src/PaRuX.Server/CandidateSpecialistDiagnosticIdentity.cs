using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server;

/// <summary>Shared bounded request and answer contract for quality-only specialist diagnostics.</summary>
internal static class CandidateSpecialistDiagnosticIdentity
{
    private const string SystemPrompt = "Solve the problem using only the supplied facts. Return only the short answer requested.";
    private const int AnswerTokens = 48;

    internal static CandidateTextQualitySuite.Case Case(string id, string prompt, string expected, string category) =>
        new(id, prompt, expected, Critical: true, Json: false, SystemPrompt: SystemPrompt,
            MaxTokensOverride: AnswerTokens, Category: category, ProductionRequestParity: true);

    internal static string Profile(string role, IEnumerable<CandidateTextQualitySuite.Case> cases) =>
        Hash(string.Join("\n", SystemPrompt, "max-answer-tokens=48", "sampling=launch-defaults",
            "validation=ordinal-trim-v1", role, CandidateRequestParity.Version,
            CandidateRequestParity.Describe(cases.Select(item => item.Prompt))));

    internal static string Suite(string capability, string suiteId, string profileSha256,
        IEnumerable<CandidateTextQualitySuite.Case> cases) =>
        Hash(string.Join("\n", new[] { capability, suiteId, profileSha256 }
            .Concat(cases.Select(item => string.Join("|", item.Id, item.Category, item.Prompt, item.Expected)))));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
