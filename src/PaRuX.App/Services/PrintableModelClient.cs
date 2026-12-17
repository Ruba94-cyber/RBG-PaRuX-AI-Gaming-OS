using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>Asks PaRuX Core to design a printable object with a local model and saves the STL with its preview.</summary>
    public sealed class PrintableModelClient
    {
        public static PrintableModelClient Current { get; } = new PrintableModelClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(Timeout.InfiniteTimeSpan);
        private PrintableModelClient() { }

        public async Task<PrintableModelResponse> DesignAsync(string prompt, CancellationToken ct, string? previousRecipeJson = null, string? previousStlSha256 = null)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var message = new HttpRequestMessage(HttpMethod.Post, server.Endpoint.TrimEnd('/') + "/api/v1/threed/printable")
            {
                Content = JsonContent.Create(new PrintableModelRequest
                {
                    Prompt = prompt, PreviousRecipeJson = previousRecipeJson, PreviousStlSha256 = previousStlSha256
                })
            };
            message.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(message, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new LocalAiException("3D design failed (" + (int)response.StatusCode + ").");
            return await response.Content.ReadFromJsonAsync<PrintableModelResponse>(cancellationToken: ct).ConfigureAwait(false)
                ?? throw new LocalAiException("PaRuX Core returned no 3D design.");
        }

        public static Task<(string Stl, string Preview, string StlSha256)> SaveAsync(PrintableModelResponse model, CancellationToken ct) =>
            SaveAsync(model, ct, null, null);

        internal sealed class RevisionStageRetiredException(bool leftUnlinked) : Exception
        {
            internal bool LeftUnlinked { get; } = leftUnlinked;
        }

        internal static async Task<(string Stl, string Preview, string StlSha256)> SaveAsync(PrintableModelResponse model,
            CancellationToken ct, Func<bool>? isCurrent, Func<Task<bool>>? verifySourceBeforeCommit)
        {
            if (isCurrent?.Invoke() == false) throw new RevisionStageRetiredException(leftUnlinked: false);
            byte[] stl = Convert.FromBase64String(model.StlBase64), png = Convert.FromBase64String(model.PreviewPngBase64);
            AppPaths.EnsureCreated();
            StorageQuotaService.EnsureCapacity(stl.LongLength + png.LongLength);
            // The title comes from the model, so only letters and digits reach the file name.
            string name = new string((model.Title ?? string.Empty).ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) ? c : '-').Take(40).ToArray()).Trim('-');
            string stem = Path.Combine(AppPaths.GeneratedModelsDir,
                (name.Length == 0 ? "object" : name) + "-" + Guid.NewGuid().ToString("N"));
            string stlPath = stem + ".stl", pngPath = stem + ".png";
            bool ownStl = false, ownPreview = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                CheckRevision();
                await using (var stream = new FileStream(stlPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
                {
                    ownStl = true;
                    await stream.WriteAsync(stl, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                CheckRevision();
                await using (var stream = new FileStream(pngPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
                {
                    ownPreview = true;
                    await stream.WriteAsync(png, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                CheckRevision();
                if (verifySourceBeforeCommit is not null && !await verifySourceBeforeCommit().ConfigureAwait(false))
                    throw new RevisionStageRetiredException(ownStl || ownPreview);
                CheckRevision();
                ct.ThrowIfCancellationRequested();
                return (stlPath, pngPath, Convert.ToHexString(SHA256.HashData(stl)));
            }
            catch (RevisionStageRetiredException)
            {
                // CreateNew proves original staging, not current ownership
                // of the paths after I/O. Do not delete them on a retired revision.
                throw;
            }
            catch
            {
                if (ownPreview) TryDelete(pngPath);
                if (ownStl) TryDelete(stlPath);
                throw;
            }

            void CheckRevision()
            {
                if (isCurrent?.Invoke() == false) throw new RevisionStageRetiredException(ownStl || ownPreview);
            }

            static void TryDelete(string path)
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
