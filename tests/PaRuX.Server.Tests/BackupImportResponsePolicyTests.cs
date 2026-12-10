using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupImportResponsePolicyTests
{
    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"success":false,"restored":{}}""", false)]
    [InlineData("""{"success":true,"restored":null}""", false)]
    [InlineData("""{"success":true,"Success":false,"restored":{}}""", false)]
    [InlineData("""{"success":true,"restored":{}}""", false)]
    [InlineData("""{"success":true,"restored":{"conversationCount":2}}""", false)]
    public void Restore_success_requires_unambiguous_explicit_result(string json, bool accepted) =>
        Assert.Equal(accepted, BackupImportResponsePolicy.ReadSuccess(json) is not null);

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void Core_serialized_restore_summary_accepts_real_zero_counts_but_not_explicit_error(
        int conversations, bool explicitError)
    {
        string json = JsonSerializer.Serialize(new BackupImportResult
        {
            Success = true,
            Restored = new BackupContents { ConversationCount = conversations }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (explicitError) json = json.Insert(1, "\"ERROR\":\"synthetic contradiction\",");
        BackupImportResult? result = BackupImportResponsePolicy.ReadSuccess(json);
        if (explicitError) Assert.Null(result);
        else Assert.Equal(conversations, Assert.IsType<BackupImportResult>(result).Restored!.ConversationCount);
    }

    [Fact]
    public void Recognized_conflict_keeps_valid_labels_and_does_not_retain_raw_refusal_error()
    {
        var refusal = Assert.IsType<BackupImportRefusal>(BackupImportResponsePolicy.ReadIncompleteSnapshot(
            """{"code":"incomplete-rollback-snapshot","unsnapshottableStores":["memory.db"],"error":"synthetic/private provider details"}"""));
        Assert.Equal("memory.db", Assert.Single(refusal.UnsnapshottableStores));
        Assert.Equal("Core refused to restore without a complete safety snapshot.", refusal.Error);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"unsnapshottableStores":["memory.db"]}""", false)]
    [InlineData("""{"code":"incomplete-rollback-snapshot","unsnapshottableStores":[]}""", false)]
    [InlineData("""{"code":"incomplete-rollback-snapshot","unsnapshottableStores":["synthetic/private"]}""", false)]
    [InlineData("""{"code":"incomplete-rollback-snapshot","unsnapshottableStores":["memory:private"]}""", false)]
    [InlineData("""{"code":"incomplete-rollback-snapshot","Code":"different","unsnapshottableStores":["memory.db"]}""", false)]
    [InlineData("""{"code":"incomplete-rollback-snapshot","unsnapshottableStores":["memory.db"]}""", true)]
    public void Retry_warning_requires_exact_refusal_and_safe_store_labels(string json, bool accepted) =>
        Assert.Equal(accepted, BackupImportResponsePolicy.ReadIncompleteSnapshot(json) is not null);
}
