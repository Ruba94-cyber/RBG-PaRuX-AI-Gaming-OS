using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditReadDenialWiringTests
{
    [Fact]
    public void Audit_denials_clear_only_the_current_review_without_reading_the_denial_body()
    {
        string client = Source("Services", "OwnerRecordsClient.cs");
        string view = Source("Views", "SettingsView.OwnerRecords.cs");
        int begin = client.IndexOf("private static async Task<T> ReadAuditAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string read = client[begin..client.IndexOf("public Task<List<WebhookDto>>", begin, StringComparison.Ordinal)];
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead", read);
        Assert.Contains("HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden", read);
        Assert.Contains("deadline.CancelAfter(Http.Timeout)", read);
        Assert.DoesNotContain("ReadError(", read);
        Assert.True(read.IndexOf("throw new AuditReadDeniedException()", StringComparison.Ordinal) <
            read.IndexOf("ReadFromJsonAsync", StringComparison.Ordinal));
        Assert.Contains("if (IsCurrent()) ClearDeniedAuditReview();", view);
        Assert.Equal(2, view.Split("if (revision == Interlocked.Read(ref _auditViewRevision)) ClearDeniedAuditReview();",
            StringSplitOptions.None).Length - 1);
        Assert.Contains("ResetEarlierAudit();\n            _auditList?.Children.Clear();", view.Replace("\r\n", "\n"));
    }

    private static string Source(string folder, string file)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PaRuX.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir, "src", "PaRuX.App", folder, file));
    }
}
