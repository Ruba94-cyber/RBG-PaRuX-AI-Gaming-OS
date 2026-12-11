using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Bind the returned audio to the same local attempt as its completion.</summary>
internal static class SpeechSynthesisAttempt
{
    internal const string WarmOutputName = "warm.wav";
    internal const string FallbackOutputName = "fallback.wav";

    internal static async Task<(JsonElement Result, byte[] Audio)> ExecuteAsync(string workDirectory,
        Func<string, CancellationToken, Task<JsonElement>> warm,
        Func<string, CancellationToken, Task<JsonElement>> oneShot, CancellationToken ct)
    {
        string outputPath = Path.Combine(workDirectory, WarmOutputName);
        ct.ThrowIfCancellationRequested();
        JsonElement result;
        try
        {
            result = await warm(outputPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (LocalSpeechAssetsUnavailableException)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch
        {
            ct.ThrowIfCancellationRequested();
            // The failed worker may already have written a file, or still be draining.
            // A successful retry must provide its own audio, not consume that file.
            outputPath = Path.Combine(workDirectory, FallbackOutputName);
            result = await oneShot(outputPath, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (!File.Exists(outputPath)) throw new InvalidOperationException("The speech engine produced no output file.");
        byte[] bytes = await File.ReadAllBytesAsync(outputPath, ct).ConfigureAwait(false);
        if (bytes.Length == 0) throw new InvalidOperationException("The speech engine produced no audio.");
        return (result, bytes);
    }
}
