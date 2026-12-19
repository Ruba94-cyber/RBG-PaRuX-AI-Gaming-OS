using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupSnapshotDeletionReceiptTests
{
    [Theory]
    [InlineData(200, "{\"removed\":0}", 0)]
    [InlineData(200, "{\"removed\":2,\"future\":true}", 2)]
    [InlineData(200, "{\"removed\":1,\"error\":null}", 1)]
    [InlineData(200, "{}", -1)]
    [InlineData(200, "{\"Removed\":0}", -1)]
    [InlineData(200, "{\"removed\":-1}", -1)]
    [InlineData(200, "{\"removed\":0,\"REMOVED\":1}", -1)]
    [InlineData(200, "{\"removed\":0,\"removed\":1}", -1)]
    [InlineData(200, "{\"removed\":3,\"error\":\"private reply\"}", -1)]
    [InlineData(200, "{\"removed\":2147483648}", -1)]
    [InlineData(200, "{\"removed\":\"3\"}", -1)]
    [InlineData(200, "{\"removed\":3,\"success\":false}", -1)]
    [InlineData(204, "", -1)]
    [InlineData(202, "{\"removed\":3}", -1)]
    [InlineData(206, "{\"removed\":3}", -1)]
    [InlineData(500, "private reply", -1)]
    [InlineData(200, "not json", -1)]
    public async Task OnlyExactReceiptConfirmsDeletion(int status, string body, int expected)
    {
        using var handler = new InertHandler(() => Reply(status, body));
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        var task = BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, CancellationToken.None);
        if (expected >= 0) Assert.Equal(expected, await task);
        else
        {
            var ex = await Assert.ThrowsAsync<BackupSnapshotDeletionUnconfirmedException>(() => task);
            Assert.DoesNotContain("private reply", ex.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("media")]
    [InlineData("range")]
    [InlineData("oversized")]
    [InlineData("undeclared-oversized")]
    [InlineData("length")]
    [InlineData("transport")]
    public async Task InvalidOrUnavailableReceiptDoesNotReplay(string defect)
    {
        using var handler = new InertHandler(() =>
        {
            if (defect == "transport") throw new HttpRequestException("private reply");
            var response = Reply(200, "{\"removed\":2}");
            switch (defect)
            {
                case "media": response.Content.Headers.ContentType = new("text/plain"); break;
                case "range": response.Content.Headers.ContentRange = new(0, 7, 9); break;
                case "oversized": response.Content.Headers.ContentLength = 4097; break;
                case "undeclared-oversized":
                    response.Content.Dispose();
                    response.Content = new UndeclaredReceipt("{\"removed\":2}" + new string(' ', 4096));
                    response.Content.Headers.ContentType = new("application/json");
                    break;
                case "length": response.Content.Headers.ContentLength = 1; break;
            }
            return response;
        });
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        var ex = await Assert.ThrowsAsync<BackupSnapshotDeletionUnconfirmedException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, CancellationToken.None));
        Assert.DoesNotContain("private reply", ex.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PreCanceledRequestIsNotDispatched()
    {
        using var handler = new InertHandler(() => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, new CancellationToken(true)));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CancellationAfterDispatchLeavesResultUnconfirmed()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new InertHandler(() =>
        {
            cts.Cancel();
            return Reply(200, "{\"removed\":2}");
        });
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        await Assert.ThrowsAsync<BackupSnapshotDeletionUnconfirmedException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, cts.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task KnownRefusalNeverReadsRawBody()
    {
        using var handler = new InertHandler(() => Reply(403, "private reply"));
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        var ex = await Assert.ThrowsAsync<LocalAiException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, CancellationToken.None));
        Assert.DoesNotContain("private reply", ex.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("current", 1)]
    [InlineData("changed Core", 0)]
    [InlineData("retired visit", 0)]
    [InlineData("retired during observation", 0)]
    public async Task OnlyTheReviewedCoreAndVisitMayDispatchSnapshotDeletion(string state, int expected)
    {
        WorkflowQueueIdentity reviewed = new(new Uri("http://localhost:1040/"), "inert-owner-token", 5, 6, 7, "inert-image", "inert-bootstrap");
        using var handler = new InertHandler(() => Reply(200, "{\"removed\":2}"));
        using var client = new HttpClient(handler);
        bool owns = state != "retired visit";
        WorkflowQueueIdentity? Observe()
        {
            if (state == "retired during observation") owns = false;
            return state == "changed Core" ? reviewed with { ProcessStartUtcTicks = 99 } : reviewed;
        }
        var result = BackupClient.SendReviewedSnapshotDeletionAsync(reviewed, Observe, () => owns, client, default);
        if (expected == 0) await Assert.ThrowsAsync<BackupRestoreReviewRetiredException>(() => result);
        else Assert.Equal(2, await result);
        Assert.Equal(expected, handler.Calls);
    }

    [Fact]
    public void SettingsBindsTheDialogToAnAlreadyRunningCoreAndRetiresTheVisit()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int from = view.IndexOf("private async void ClearSafetySnapshots_Click", StringComparison.Ordinal);
        int to = view.IndexOf("private async void ExportBackup_Click", from, StringComparison.Ordinal);
        string handler = view[from..to];
        int core = handler.IndexOf("TryReadReviewedCoreIdentity()", StringComparison.Ordinal);
        int dialog = handler.IndexOf("await ShowBackupDialogAsync(confirm)", StringComparison.Ordinal);
        int dispatch = handler.IndexOf("ClearSafetySnapshotsReviewedAsync(core, IsCurrent", StringComparison.Ordinal);
        Assert.True(core >= 0 && dialog > core && dispatch > dialog);
        Assert.Contains("revision == _backupRestoreViewRevision", handler);
        Assert.Contains("_selectedSettingsCategory == \"Data\" && categoryVisit == _backupSnapshotDeletionCategoryVisit", handler);
        Assert.Contains("CorporateMode.IsActive == corporate", handler);
        int picker = view.IndexOf("private void SelectSettingsCategory", StringComparison.Ordinal);
        int pickerAssign = view.IndexOf("_selectedSettingsCategory = category;", picker, StringComparison.Ordinal);
        Assert.Contains("_selectedSettingsCategory == \"Data\" && category != \"Data\"", view[picker..pickerAssign]);
        Assert.Contains("_backupSnapshotDeletionCategoryVisit++;", view[picker..pickerAssign]);
        int rail = view.IndexOf("private void BuildSettingsCategoryRail", StringComparison.Ordinal);
        int railAssign = view.IndexOf("_selectedSettingsCategory = categories.FirstOrDefault()", rail, StringComparison.Ordinal);
        Assert.Contains("if (_selectedSettingsCategory == \"Data\") _backupSnapshotDeletionCategoryVisit++;", view[rail..railAssign]);
        Assert.DoesNotContain("ClearSafetySnapshotsAsync(", handler);
    }

    private static HttpResponseMessage Reply(int status, string body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class InertHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond());
        }
    }

    private sealed class UndeclaredReceipt(string body) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(body)).AsTask();

    }
}
