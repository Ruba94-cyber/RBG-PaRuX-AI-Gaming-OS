using PaRuX.Contracts;
using PaRuX.Server;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateQualityInvocationIdentityTests : IDisposable
{
    private const string Invocation = "abcdef0123456789abcdef0123456789";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-quality-invocations-" + Guid.NewGuid().ToString("N"));
    private CandidateEvidenceStore Store => new(_directory);
    private string LedgerPath => Path.Combine(_directory, CandidateEvidenceStore.FileName);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Stored_case_aliases_cannot_count_as_two_runs()
    {
        Write(new CandidateEvidenceLedger { Quality = [Evidence(Invocation), Evidence(Invocation.ToUpperInvariant(), 1)] });
        Assert.Throws<InvalidDataException>(() => Store.Load());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Replay_is_rejected_without_writing_even_if_the_old_row_would_be_trimmed(bool atCap, bool useOriginalCase)
    {
        List<CandidateQualityEvidence> rows = [Evidence(Invocation)];
        if (atCap)
            for (int i = 1; i < CandidateEvidenceStore.MaximumRecordsPerKind; i++)
            {
                CandidateQualityEvidence old = Evidence(Guid.NewGuid().ToString("N"), i);
                // Compact readable legacy rows make the retention boundary independent of the byte cap.
                old.RecordVersion = 1;
                old.ExpectedCaseCount = 1;
                old.Cases = [old.Cases[0]];
                old.PassCount = 1;
                rows.Add(old);
            }
        Write(new CandidateEvidenceLedger { Quality = rows });
        string before = File.ReadAllText(LedgerPath);
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(Evidence(
            useOriginalCase ? Invocation : Invocation.ToUpperInvariant(), CandidateEvidenceStore.MaximumRecordsPerKind + 1)));
        Assert.Equal(before, File.ReadAllText(LedgerPath));
    }

    [Fact]
    public void Empty_invocation_is_neither_a_readable_nor_publishable_v3_run()
    {
        var empty = Evidence(Guid.Empty.ToString("N"));
        Assert.Throws<InvalidDataException>(() => Store.AddQuality(empty));
        Assert.False(File.Exists(LedgerPath));
        Write(new CandidateEvidenceLedger { Quality = [empty] });
        Assert.Throws<InvalidDataException>(() => Store.Load());
    }

    [Fact]
    public void Isolated_uppercase_id_and_distinct_run_remain_readable()
    {
        string uppercase = Invocation.ToUpperInvariant();
        Store.AddQuality(Evidence(uppercase));
        Store.AddQuality(Evidence("abcdef0123456789abcdef0123456781", 1));
        var quality = Store.Load().Quality;
        Assert.Equal(2, quality.Count);
        Assert.Contains(quality, row => row.InvocationId == uppercase);
    }

    private void Write(CandidateEvidenceLedger ledger)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(LedgerPath, JsonSerializer.Serialize(ledger, Json));
    }

    private static CandidateQualityEvidence Evidence(string invocation, int offset = 0)
    {
        var profile = CandidateEvaluationProfileCatalog.GeneralChat;
        const string repository = "sample/candidate", file = "sample.gguf";
        string revision = new('a', 40);
        return new()
        {
            RecordVersion = 3, InvocationId = invocation,
            Identity = new CandidateEvidenceIdentity
            {
                Provider = "huggingface", RepoId = repository, RepoFilePath = file,
                CandidateKey = ModelDiscoveryIdentity.Key(repository, revision, file), Revision = revision,
                ManagedFileName = file, PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repository, revision, file),
                LocalSha256 = new string('b', 64), SizeBytes = 10
            },
            Capability = profile.Capability, SuiteId = profile.QualitySuiteId,
            SuiteVersion = profile.QualitySuiteVersion, SuiteSha256 = profile.QualitySuiteSha256,
            QualityProfileId = profile.QualityProfileId, QualityProfileVersion = profile.QualityProfileVersion,
            QualityProfileSha256 = profile.QualityProfileSha256,
            Environment = new CandidateEvaluationEnvironment
            {
                HardwareFingerprint = "fixture-host", RuntimeFingerprint = "fixture-runtime",
                BinaryFingerprint = "fixture-binary", ConfigurationFingerprint = "fixture-config",
                WorkloadFingerprint = profile.QualityWorkloadFingerprint
            },
            ExecutionStatus = "Completed", Completed = true,
            ExpectedCaseCount = profile.QualityExpectedCaseCount, PassCount = profile.QualityExpectedCaseCount,
            Cases = profile.QualityCases.Select(item => new CandidateQualityCaseResult
                { CaseId = item.Id, Outcome = "pass", Critical = item.Critical, FinishReason = "stop" }).ToList(),
            RecordedUtc = new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc).AddSeconds(offset)
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
