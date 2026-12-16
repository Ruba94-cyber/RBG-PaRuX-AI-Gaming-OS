using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server;

/// <summary>
/// Supplies the build-embedded resident image worker through the owned child's
/// inherited stdin. No writable script path is handed to the interpreter.
/// This is not an attestation of the Python executable, packages or model.
/// </summary>
internal static class DiffusersResidentBootstrap
{
    internal const int MaximumSourceBytes = 12_288;
    internal const int MaximumFrameCharacters = 16_384;

    internal const string Loader = """
import base64
import hashlib
import sys

if len(sys.argv) != 3:
    raise SystemExit("invalid resident bootstrap arguments")
line = sys.stdin.readline(16387)
if not line.endswith("\n"):
    raise SystemExit("incomplete resident bootstrap frame")
encoded = line.rstrip("\r\n")
if not 0 < len(encoded) <= 16384:
    raise SystemExit("invalid resident bootstrap frame size")
worker = base64.b64decode(encoded, validate=True)
if not 0 < len(worker) <= 12288 or hashlib.sha256(worker).hexdigest() != sys.argv.pop():
    raise SystemExit("resident bootstrap source mismatch")
sys.argv[0] = "<parux-resident-image-worker>"
exec(compile(worker, sys.argv[0], "exec"))
""";

    internal sealed class Prepared
    {
        internal string Frame { get; }
        internal string Sha256 { get; }

        internal Prepared(string frame, string sha256) => (Frame, Sha256) = (frame, sha256);
    }

    internal static Prepared Prepare(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaximumSourceBytes)
            throw new InvalidDataException("The embedded resident bootstrap exceeds its byte budget.");
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        byte[] bytes = utf8.GetBytes(source);
        if (bytes.Length > MaximumSourceBytes || bytes.Contains((byte)0))
            throw new InvalidDataException("The embedded resident bootstrap is not bounded source text.");
        return new(Convert.ToBase64String(bytes), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    internal static void AddArguments(ProcessStartInfo start, string modelRoot, Prepared prepared)
    {
        // Python isolated mode excludes current-directory and per-user imports.
        // The managed venv still supplies its existing packages.
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(Loader);
        start.ArgumentList.Add(modelRoot);
        start.ArgumentList.Add(prepared.Sha256);
    }

    internal static async Task WriteAsync(TextWriter input, Prepared prepared, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await input.WriteLineAsync(prepared.Frame.AsMemory(), token).ConfigureAwait(false);
        await input.FlushAsync(token).ConfigureAwait(false);
    }
}
