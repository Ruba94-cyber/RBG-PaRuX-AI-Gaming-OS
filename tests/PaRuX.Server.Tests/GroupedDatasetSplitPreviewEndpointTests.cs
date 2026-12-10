using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GroupedDatasetSplitPreviewEndpointTests
{
    [Fact]
    public async Task Only_loopback_desktop_owner_gets_redacted_no_store_preview_from_synthetic_snapshot()
    {
        const string path = @"C:\OnlySynthetic\private-dataset-name.jsonl";
        var request = new GroupedDatasetSplitRequest { SourcePath = path, GroupColumn = "origin" };
        int calls = 0;
        using var factory = new ApiSecurityTests.PaRuXFactory();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<GroupedDatasetSplitPreviewService>();
            services.AddSingleton(new GroupedDatasetSplitPreviewService((admitted, _) =>
            {
                Assert.Equal(path, admitted);
                Interlocked.Increment(ref calls);
                return Task.FromResult(Encoding.UTF8.GetBytes(
                    "{\"origin\":\"private synthetic group1\"}\n{\"origin\":\"g2\"}\n{\"origin\":\"g3\"}\n"));
            }));
        }));
        using var client = host.CreateClient();
        var denied = await client.PostAsJsonAsync(GroupedDatasetSplitPreviewEndpoints.PreviewRoute, request);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(0, calls);
        client.DefaultRequestHeaders.Add(PaRuXHeaders.Token, host.Services.GetRequiredService<ServerState>().Token);
        var result = await client.PostAsJsonAsync(GroupedDatasetSplitPreviewEndpoints.PreviewRoute, request);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore);
        string body = await result.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-dataset-name", body);
        Assert.DoesNotContain("private synthetic group", body);
        Assert.DoesNotContain("trainPath", body);
        Assert.Equal(1, calls);
        var evidence = await result.Content.ReadFromJsonAsync<GroupedDatasetSplitPreview>();
        Assert.NotNull(evidence);
        Assert.Equal(3, evidence.SourceRows);
        Assert.Equal(3, evidence.TotalGroups);
        Assert.Equal(1, evidence.Train.Rows);
        Assert.Equal(1, evidence.Validation.Rows);
        Assert.Equal(1, evidence.Test.Rows);
    }
}
