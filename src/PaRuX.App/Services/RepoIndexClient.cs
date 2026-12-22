using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services
{
    /// <summary>
    /// Talks to the server-owned Repository Intelligence index (RepoIndexService, roadmap P2/C2).
    /// Same client shape as AgentOrchestratorClient - one thin wrapper per server feature, going
    /// through PaRuXServerController for the bootstrap token/endpoint.
    /// </summary>
    public sealed class RepoIndexClient
    {
        public static RepoIndexClient Current { get; } = new RepoIndexClient();

        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(2));
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        private RepoIndexClient() { }

        public Task<RepoIndexResult> IndexRepositoryAsync(string repositoryPath, CancellationToken ct) =>
            SendAsync<RepoIndexResult>(HttpMethod.Post, "/api/v1/repo-index", new IndexRepositoryRequest { RepositoryPath = repositoryPath }, ct);

        public Task<RepoContextPack> SearchContextAsync(string repositoryPath, string goalText, CancellationToken ct) =>
            SendAsync<RepoContextPack>(HttpMethod.Post, "/api/v1/repo-index/search",
                new RepoContextSearchRequest { RepositoryPath = repositoryPath, GoalText = goalText }, ct);

        internal async Task<(SavedRepoSymbolSearchResult? Result, bool Unsupported)> BrowseSavedSymbolsAsync(
            string repositoryPath, string query, CancellationToken ct)
        {
            // Legacy whole-repository browsing only. Exact-file actions never
            // inherit a new bootstrap or fall back from the reviewed peer.
            if (SavedRepoSymbolSearchPolicy.NormalizeQuery(query) != query) return (null, false);
            ServerBootstrap core = PaRuXServerController.Current.GetCurrentBootstrap();
            using var request = new HttpRequestMessage(HttpMethod.Post,
                core.Endpoint.TrimEnd('/') + "/api/v1/repo-index/saved-symbols");
            request.Headers.Add("X-PaRuX-Token", core.Token);
            request.Content = JsonContent.Create(new SavedRepoSymbolSearchRequest(repositoryPath, query));
            using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return (null, true);
            const int bodyLimit = 192 * 1024;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > bodyLimit)
                return (null, false);
            await response.Content.LoadIntoBufferAsync(bodyLimit, ct).ConfigureAwait(false);
            SavedRepoSymbolSearchResult? result = await response.Content.ReadFromJsonAsync<SavedRepoSymbolSearchResult>(JsonOptions, ct)
                .ConfigureAwait(false);
            ServerBootstrap current = PaRuXServerController.Current.GetCurrentBootstrap();
            if (current.ProcessId != core.ProcessId || current.StartedUtc != core.StartedUtc ||
                current.Endpoint != core.Endpoint || current.Token != core.Token)
                return (null, false);
            return (result, false);
        }

        internal Task<(SavedRepoSymbolSearchResult? Result, bool Unsupported)> BrowseAttestedSavedMatchesAsync(
            string repositoryPath, string query, WorkflowQueueIdentity core, CancellationToken ct) =>
            SavedRepoSymbolSearchPolicy.NormalizeQuery(query) == query
                ? BrowseAttestedSavedIndexAsync("/api/v1/repo-index/saved-symbols",
                    new SavedRepoSymbolSearchRequest(repositoryPath, query), 192 * 1024, core, ct)
                : Task.FromResult<(SavedRepoSymbolSearchResult?, bool)>((null, false));

        internal Task<(SavedRepoSymbolSearchResult? Result, bool Unsupported)> BrowseAttestedSavedFileAsync(
            string repositoryPath, string query, string exactRelativePath, bool filterFile,
            WorkflowQueueIdentity core, CancellationToken ct) =>
            (filterFile ? SavedRepoSymbolSearchPolicy.IsExactFileSearch(query, exactRelativePath)
                : SavedRepoSymbolSearchPolicy.IsExactFileOutline(query, exactRelativePath))
                ? BrowseAttestedSavedIndexAsync(filterFile
                    ? "/api/v1/repo-index/saved-symbols/file-search" : "/api/v1/repo-index/saved-symbols",
                    new SavedRepoSymbolSearchRequest(repositoryPath, query, exactRelativePath), 256 * 1024, core, ct,
                    badRequestIsUnsupported: !filterFile)
                : Task.FromResult<(SavedRepoSymbolSearchResult?, bool)>((null, false));

        internal Task<(SavedRepoSymbolSearchResult? Result, bool Unsupported)> BrowseSavedLineWindowAsync(
            string repositoryPath, string exactRelativePath, int startLine, WorkflowQueueIdentity core, CancellationToken ct,
            SavedRepoSymbolLineCursor? cursor = null) =>
            SavedRepoSymbolSearchPolicy.IsSafeRelativePath(exactRelativePath)
                && SavedRepoSymbolSearchPolicy.WindowForStart(startLine) is { } window
                && (cursor is null || SavedRepoSymbolSearchPolicy.IsValidLineCursor(window, cursor))
                ? BrowseAttestedSavedIndexAsync("/api/v1/repo-index/saved-symbols/line-window",
                    new SavedRepoSymbolLineWindowRequest(repositoryPath, exactRelativePath, startLine, cursor), 256 * 1024, core, ct)
                : Task.FromResult<(SavedRepoSymbolSearchResult?, bool)>((null, false));

        private static async Task<(SavedRepoSymbolSearchResult? Result, bool Unsupported)> BrowseAttestedSavedIndexAsync<T>(
            string route, T body, int limit, WorkflowQueueIdentity core, CancellationToken ct,
            bool badRequestIsUnsupported = false)
        {
            if (ct.IsCancellationRequested || core != PaRuXServerController.TryReadReviewedCoreIdentity()) return (null, false);
            var expected = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
            using var local = new HttpClient(AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == core.Endpoint.Port ? new[] { expected } : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false)) { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(core.Endpoint, route));
            request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await local.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (ct.IsCancellationRequested || core != PaRuXServerController.TryReadReviewedCoreIdentity()) return (null, false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound
                || (badRequestIsUnsupported && response.StatusCode == System.Net.HttpStatusCode.BadRequest))
                return (null, true);
            if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentLength > limit)
                return (null, false);
            await response.Content.LoadIntoBufferAsync(limit, ct).ConfigureAwait(false);
            var strictJson = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false };
            SavedRepoSymbolSearchResult? result = await response.Content.ReadFromJsonAsync<SavedRepoSymbolSearchResult>(strictJson, ct)
                .ConfigureAwait(false);
            return !ct.IsCancellationRequested && core == PaRuXServerController.TryReadReviewedCoreIdentity()
                ? (result, false) : (null, false);
        }

        public Task<ContextPackDto> BuildContextAsync(string repositoryPath, string goalText, CancellationToken ct) =>
            SendAsync<ContextPackDto>(HttpMethod.Post, "/api/v1/context/build", new ContextBuildRequest
            {
                Query = goalText.Length <= ContextBuildRequest.MaximumQueryCharacters
                    ? goalText
                    : goalText.Substring(0, ContextBuildRequest.MaximumQueryCharacters),
                MaxCharacters = 6_000,
                IncludeMemory = false,
                IncludeRag = false,
                IncludeGraph = false,
                // Coding context must be scoped to the repository selected for this task. Global
                // verified artifacts can describe an unrelated project and previously injected
                // stale Syntima/config.txt instructions into a Test App run.
                IncludeArtifacts = false,
                IncludeWeb = false,
                IncludeRepository = true,
                RepositoryPath = repositoryPath
            }, ct);

        private static async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            ServerBootstrap bootstrap = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, bootstrap.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", bootstrap.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Repository index request failed (" + (int)response.StatusCode + "): " + detail);
            }
            T? value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty repository index response.");
            return value;
        }
    }
}
