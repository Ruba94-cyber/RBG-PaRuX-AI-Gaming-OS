using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingRecipeSaveEndpointTests(ApiSecurityTests.PaRuXFactory factory)
    : IClassFixture<ApiSecurityTests.PaRuXFactory>
{
    [Theory]
    [InlineData("/api/v1/datasets/training-recipe")]
    [InlineData("/api/v1/datasets/document-recipe")]
    public async Task A_save_without_a_digest_is_refused_before_reading_input_or_writing_recipe(string route)
    {
        using HttpClient desktop = factory.CreateClient();
        desktop.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
        string managed = Path.Combine(PaRuXDataRoot.Path, "datasets", "training-recipes");
        var state = Directory.Exists(managed) ? Directory.GetFileSystemEntries(managed) : Array.Empty<string>();
        using HttpResponseMessage response = await desktop.PostAsJsonAsync(route, new
        {
            previewOnly = false,
            sourcePath = string.Empty
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("valid preview SHA-256", await response.Content.ReadAsStringAsync());
        Assert.Equal(state.Order(), (Directory.Exists(managed) ? Directory.GetFileSystemEntries(managed) : Array.Empty<string>()).Order());
    }

    [Fact]
    public async Task Tabular_owner_preview_then_save_preserves_the_exact_reviewed_bytes()
    {
        DirectoryInfo input = Directory.CreateTempSubdirectory("training-recipe-endpoint-fixture-");
        try
        {
            string path = Path.Combine(input.FullName, "sample.csv");
            const string original = "q,a\n1,one\n2,two\n";
            await File.WriteAllTextAsync(path, original);
            using HttpClient desktop = factory.CreateClient();
            desktop.DefaultRequestHeaders.Add("X-PaRuX-Token", factory.Services.GetRequiredService<ServerState>().Token);
            const string route = "/api/v1/datasets/training-recipe";
            var request = new TrainingDatasetRecipeRequest
            {
                SourcePath = path, PromptColumn = "q", ResponseColumn = "a", PreviewOnly = true
            };
            using HttpResponseMessage previewResponse = await desktop.PostAsJsonAsync(route, request);
            previewResponse.EnsureSuccessStatusCode();
            TrainingDatasetRecipeResult? preview = await previewResponse.Content.ReadFromJsonAsync<TrainingDatasetRecipeResult>();
            Assert.NotNull(preview);
            Assert.Empty(preview.TrainJsonlPath);

            request.PreviewOnly = false;
            request.ExpectedPreviewSha256 = preview.PreviewSha256;
            await File.WriteAllTextAsync(path, original.Replace("two", "another", StringComparison.Ordinal));
            using HttpResponseMessage changed = await desktop.PostAsJsonAsync(route, request);
            Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
            Assert.Contains("changed after preview", await changed.Content.ReadAsStringAsync());

            await File.WriteAllTextAsync(path, original);
            using HttpResponseMessage savedResponse = await desktop.PostAsJsonAsync(route, request);
            savedResponse.EnsureSuccessStatusCode();
            TrainingDatasetRecipeResult? result = await savedResponse.Content.ReadFromJsonAsync<TrainingDatasetRecipeResult>();
            Assert.NotNull(result);
            Assert.StartsWith(Path.Combine(PaRuXDataRoot.Path, "datasets", "training-recipes") + Path.DirectorySeparatorChar,
                result.TrainJsonlPath, StringComparison.OrdinalIgnoreCase);
            byte[] written = await File.ReadAllBytesAsync(result.TrainJsonlPath);
            Assert.Equal(preview.PreviewSha256, Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(written)).ToLowerInvariant());
            Assert.Equal(preview.PreviewSha256, result.Sha256);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally { input.Delete(recursive: true); }
    }
}
