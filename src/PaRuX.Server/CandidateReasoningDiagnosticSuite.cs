using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Frozen, bounded reasoning diagnostics. These objective checks do not authorize a promotion.</summary>
internal static class CandidateReasoningDiagnosticSuite
{
    internal const string RouteRole = "reasoning";
    private const string SystemPrompt = "Solve the problem using only the supplied facts. Return only the short answer requested.";
    private const int AnswerTokens = 48;
    internal static readonly IReadOnlyList<CandidateTextQualitySuite.Case> Cases = Array.AsReadOnly(new[]
    {
        Case("dependency-path", "Analyze this schedule. A takes 3 minutes, then B (5 minutes) and C (8 minutes) start together. D takes 4 minutes and must wait for both. When all work is complete, how many minutes have elapsed? Return only the integer.", "15", "planning"),
        Case("deadline-order", "Analyze a single machine with no idle time starting at minute 0. J takes 4 minutes and must finish by minute 5; K takes 3 minutes and must run after L; L takes 2 minutes and has no separate deadline. Return the only valid order as three uppercase letters.", "JLK", "planning"),
        Case("basket-rebate", "Analyze this bill. Three boxes cost 14 each. Two packs cost 9 each. The 10 percent discount applies to boxes only and shipping is 5. All amounts are in the same currency. Return the total with exactly two decimal places and no currency symbol.", "60.80", "arithmetic"),
        Case("combined-reservations", "Analyze the capacity. A shelf holds 48 parts. One third of the slots are reserved. A customer needs 5 trays of 7 parts, and none may go in reserved slots. Return only the number of unreserved slots still needed.", "3", "arithmetic"),
        Case("missing-premise", "Analyze these facts: A badge opens a cabinet only if it is enabled. Badge Q belongs to Mira. The record never states whether Q is enabled. Can the facts establish that Q opens the cabinet? Answer YES or NO only.", "NO", "deduction"),
        Case("contrapositive", "Analyze the rule: every approved sample passed the pressure test. Sample T failed the pressure test. Can T have been an approved sample under this rule? Answer YES or NO only.", "NO", "deduction"),
        Case("inventory-join", "Analyze these tables. Bin P contains lots F and G; bin Q contains H and J. F and H passed inspection; G and J did not. The order can use bin Q only. Return the usable lot as one uppercase letter.", "H", "grounding"),
        Case("date-window", "Analyze ages measured in whole days at the same instant: alpha=29, beta=30, gamma=31. The policy includes observations no more than 30 days old. Return the two eligible labels in alphabetical order, joined by a single comma without spaces.", "alpha,beta", "grounding")
    });

    internal static string ProfileSha256 { get; } = Hash(string.Join("\n", SystemPrompt,
        "max-answer-tokens=48", "sampling=launch-defaults", "validation=ordinal-trim-v1", RouteRole,
        CandidateRequestParity.Version, CandidateRequestParity.Describe(Cases.Select(item => item.Prompt))));

    internal static string SuiteSha256 { get; } = Hash(string.Join("\n",
        new[] { CandidateEvaluationScope.ReasoningDiagnosticCapability, CandidateEvaluationScope.ReasoningDiagnosticSuiteId, ProfileSha256 }
            .Concat(Cases.Select(item => string.Join("|", item.Id, item.Category, item.Prompt, item.Expected)))));

    internal static string WorkloadFingerprint => "quality-workload-sha256:" + SuiteSha256;

    private static CandidateTextQualitySuite.Case Case(string id, string prompt, string expected, string category) =>
        new(id, prompt, expected, Critical: true, Json: false, SystemPrompt: SystemPrompt,
            MaxTokensOverride: AnswerTokens, Category: category, ProductionRequestParity: true);

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
