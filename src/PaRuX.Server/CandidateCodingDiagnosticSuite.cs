using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Objective code reading and review only. Model responses are never executed.</summary>
internal static class CandidateCodingDiagnosticSuite
{
    internal const string RouteRole = "coding";
    internal static readonly IReadOnlyList<CandidateTextQualitySuite.Case> Cases = Array.AsReadOnly(new[]
    {
        Case("csharp-linq", "Review this C# code: var xs = new List<int> { 2, 4, 6 }; var q = xs.Where(x => x > 3); xs.Add(8); Console.WriteLine(q.Sum()); What integer is printed? Return only the integer.", "18", "trace"),
        Case("python-alias", "Review this Python code: a = [1, 2]; b = a; a = a + [3]; b.append(4); print(sum(b)). What integer is printed? Return only the integer.", "7", "trace"),
        Case("js-microtask", "Review this JavaScript in a normal event loop: console.log('A'); Promise.resolve().then(() => console.log('C')); console.log('B'); Join the printed letters in order without spaces or punctuation.", "ABC", "semantics"),
        Case("sql-left-join", "Review SQL data: P(id) holds 1, 2, 3. C(pid) holds 1, 1, 3. In SELECT COUNT(*) FROM P LEFT JOIN C ON C.pid = P.id, what integer is returned? Return only the integer.", "4", "semantics"),
        Case("half-open-loop", "Review this C# loop over every item in an array exactly once: for (int i = 0; i <= items.Length; i++) Read(items[i]); Which condition is correct? A: i < items.Length. B: i < items.Length - 1. C: i > items.Length. Return A, B or C only.", "A", "review"),
        Case("non-mutating-sort", "Review Python choices for returning a sorted copy of xs without mutating xs, including when xs is empty. A: return xs.sort(). B: return sorted(xs). C: return reversed(xs). Return A, B or C only.", "B", "review"),
        Case("boundary-test", "A C# helper returns true for x in the inclusive interval from 2 through 5. Existing tests already check x=1,2,4,6. What smallest additional integer distinguishes this from accidentally excluding 5? Return only the integer.", "5", "test-design"),
        Case("stable-order-test", "A Python routine must preserve the order of records with equal numeric keys. Which input directly checks this? A: [(2,'x'),(2,'y'),(1,'z')]. B: [(3,'x'),(2,'y'),(1,'z')]. C: []. Return A, B or C only.", "A", "test-design")
    });

    internal static string ProfileSha256 { get; } = CandidateSpecialistDiagnosticIdentity.Profile(RouteRole, Cases);
    internal static string SuiteSha256 { get; } = CandidateSpecialistDiagnosticIdentity.Suite(
        CandidateEvaluationScope.CodingDiagnosticCapability, CandidateEvaluationScope.CodingDiagnosticSuiteId,
        ProfileSha256, Cases);
    internal static string WorkloadFingerprint => "quality-workload-sha256:" + SuiteSha256;

    private static CandidateTextQualitySuite.Case Case(string id, string prompt, string expected, string category) =>
        CandidateSpecialistDiagnosticIdentity.Case(id, prompt, expected, category);
}
