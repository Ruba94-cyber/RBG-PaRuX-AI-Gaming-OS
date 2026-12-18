using System.Security.Cryptography;

namespace PaRuX.Server;

/// <summary>
/// Download of one PaRuX-managed artifact whose identity PaRuX pins (SEC-F02/F12/F13): the SHA-256 and byte count are
/// mandatory, the bytes are written to a sibling partial file and published only after both match. A missing or
/// malformed digest fails closed before any request is sent.
/// </summary>
internal static class VerifiedDownload
{
    internal static bool IsValidSha256(string? value) =>
        value is { Length: 64 } && value.All(c => Uri.IsHexDigit(c));

    /// <summary>File extensions that are Python pickle containers and can execute code when loaded.</summary>
    internal static bool IsPickleFormat(string? fileName) =>
        fileName != null && new[] { ".pt", ".pth", ".ckpt", ".pkl", ".pickle", ".bin" }
            .Any(ext => fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    internal static async Task DownloadAsync(
        HttpClient http, string url, string destination, string? expectedSha256, long expectedBytes, CancellationToken ct,
        bool replaceExistingManagedFile = false)
    {
        if (!IsValidSha256(expectedSha256))
            throw new InvalidDataException("A managed download needs a pinned SHA-256; refusing to fetch " + Path.GetFileName(destination) + ".");
        if (expectedBytes <= 0)
            throw new InvalidDataException("A managed download needs a pinned size; refusing to fetch " + Path.GetFileName(destination) + ".");
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("A managed download must use HTTPS.");

        ct.ThrowIfCancellationRequested();
        string fullDestination = Path.GetFullPath(destination);
        bool alreadyExists = File.Exists(fullDestination);
        if (alreadyExists && !replaceExistingManagedFile)
            throw new IOException("The managed destination is already occupied.");
        string directory = Path.GetDirectoryName(fullDestination)!;
        Directory.CreateDirectory(directory);
        string partial = Path.Combine(directory, ".parux-" + Guid.NewGuid().ToString("N") + ".partial");
        bool ownsPartial = false;
        try
        {
            using HttpResponseMessage response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            // This request does not ask for a byte range. Even matching bytes
            // cannot turn a partial or nonfinal HTTP response into a whole download.
            if (response.StatusCode != System.Net.HttpStatusCode.OK
                || response.Content.Headers.Contains("Content-Range"))
                throw new InvalidDataException("The repository did not return a whole HTTP 200 response.");
            if (response.Content.Headers.ContentLength is long declared && declared != expectedBytes)
                throw new InvalidDataException("The download size does not match the pinned size.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsPartial = true;
                byte[] buffer = new byte[1024 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > expectedBytes)
                        throw new InvalidDataException("The download is larger than its pinned size.");
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            if (total != expectedBytes)
                throw new InvalidDataException("The download is smaller than its pinned size.");
            string actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actual), System.Text.Encoding.ASCII.GetBytes(expectedSha256!.ToLowerInvariant())))
                throw new InvalidDataException("The download does not match its pinned SHA-256.");
            ct.ThrowIfCancellationRequested();
            // The replacement opt-in is for an existing managed file, not any file that
            // happens to occupy an empty destination while the transfer is running.
            File.Move(partial, fullDestination, overwrite: replaceExistingManagedFile && alreadyExists);
            ownsPartial = false;
        }
        finally
        {
            if (ownsPartial)
                try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
