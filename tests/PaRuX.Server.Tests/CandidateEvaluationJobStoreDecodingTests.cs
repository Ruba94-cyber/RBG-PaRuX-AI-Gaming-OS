using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateEvaluationJobStoreDecodingTests
{
    private static void WithCanonicalReceipt(Action<CandidateEvaluationJobStore, string, string> check)
    {
        string directory = Directory.CreateTempSubdirectory("parux-job-receipt-").FullName;
        try
        {
            var store = new CandidateEvaluationJobStore(directory);
            DateTime started = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            store.Save([new CandidateEvaluationJobStatus
            {
                JobId = "0123456789abcdef0123456789abcdef",
                CandidateKey = new string('a', 64),
                Status = "Completed",
                Phase = "Done",
                StartedUtc = started,
                CompletedUtc = started.AddMinutes(1),
                QualityInvocationId = "9abcdef0123456789abcdef012345678",
                QualityPassCount = 29,
                DecodeTokensPerSecond = 41
            }]);
            string file = Path.Combine(directory, CandidateEvaluationJobStore.FileName);
            check(store, file, File.ReadAllText(file));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Reads_the_canonical_writer_receipt_without_altering_it()
    {
        WithCanonicalReceipt((store, file, canonical) =>
        {
            var result = Assert.Single(store.Load());
            Assert.Equal("0123456789abcdef0123456789abcdef", result.JobId);
            Assert.Equal("Completed", result.Status);
            Assert.Equal("9abcdef0123456789abcdef012345678", result.QualityInvocationId);
            Assert.Equal(new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), result.StartedUtc);
            Assert.Equal(new DateTime(2026, 1, 1, 10, 1, 0, DateTimeKind.Utc), result.CompletedUtc);
            Assert.Equal(29, result.QualityPassCount);
            Assert.Equal(41d, result.DecodeTokensPerSecond);
            Assert.Equal(canonical, File.ReadAllText(file));
        });
    }

    [Theory]
    [InlineData("\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"schemaVersion\": 1,")]
    [InlineData("\"jobs\": [", "\"Jobs\": [], \"jobs\": [")]
    [InlineData("\"status\": \"Completed\",", "\"status\": \"Failed\", \"status\": \"Completed\",")]
    [InlineData("\"status\": \"Completed\",", "\"Status\": \"Failed\", \"status\": \"Completed\",")]
    [InlineData("0123456789abcdef0123456789abcdef", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef", "00000000000000000000000000000000")]
    [InlineData("\"jobId\":", "\"JobId\":")]
    [InlineData("\"qualityPassCount\": 29", "\"qualityPassCount\": \"29\"")]
    [InlineData("\"decodeTokensPerSecond\": 41", "\"decodeTokensPerSecond\": \"41\"")]
    public void Ambiguous_or_nontyped_receipts_fail_without_rewriting_history(string original, string replacement)
    {
        WithCanonicalReceipt((store, file, canonical) =>
        {
            Assert.Contains(original, canonical);
            string invalid = canonical.Replace(original, replacement, StringComparison.Ordinal);
            File.WriteAllText(file, invalid);
            Assert.Throws<InvalidDataException>(() => store.Load());
            Assert.Equal(invalid, File.ReadAllText(file));
        });
    }
}
