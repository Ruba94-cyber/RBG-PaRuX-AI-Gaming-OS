using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Services;

namespace PaRuX.ReleaseVerifier;

internal static class Program
{
    public static int Main(string[] args)
    {
        bool json = false;
        string stage = "arguments";
        try
        {
            Dictionary<string, string> options = Parse(args);
            if (options.TryGetValue("format", out string? format))
            {
                if (format is not ("text" or "json"))
                    throw new ArgumentException("--format must be text or json.");
                json = format == "json";
            }
            string msi = Path.GetFullPath(Require(options, "msi"));
            string envelope = Path.GetFullPath(Require(options, "envelope"));
            if (!SignedAppUpdateVerifier.TryNormalizeMsiVersion(Require(options, "version"), out string? version))
                throw new ArgumentException("--version must be a Windows Installer major.minor.patch.");
            string sourceCommit = Require(options, "source-commit").Trim().ToLowerInvariant();
            if (!SignedAppUpdateVerifier.IsCanonicalSourceCommit(sourceCommit))
                throw new ArgumentException("--source-commit must identify a full Git commit.");

            stage = "read-envelope";
            byte[] envelopeBytes = ReadEnvelope(envelope);
            int bomLength = envelopeBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            string envelopeJson = new UTF8Encoding(false, true).GetString(envelopeBytes, bomLength, envelopeBytes.Length - bomLength);

            stage = "verify-envelope";
            SignedAppUpdateVerification verification = SignedAppUpdateVerifier.Verify(
                envelopeJson, ReleaseTrustAnchor.PublicKeyPem);
            if (!verification.Valid || verification.Manifest == null)
                throw new InvalidDataException("Signed update envelope rejected: " + verification.Message);

            stage = "match-release";
            SignedAppUpdateManifest manifest = verification.Manifest;
            if (!string.Equals(manifest.Version, version, StringComparison.Ordinal))
                throw new InvalidDataException($"Envelope version {manifest.Version} does not match requested release {version}.");
            if (!string.Equals(manifest.SourceCommit, sourceCommit, StringComparison.Ordinal))
                throw new InvalidDataException($"Envelope source commit {manifest.SourceCommit} does not match requested source {sourceCommit}.");

            stage = "verify-msi-bytes";
            MsiAppUpdatePackage.VerifyPackageAsync(msi, manifest, CancellationToken.None)
                .GetAwaiter().GetResult();

            if (json)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    scope = "signed update envelope and MSI byte identity only",
                    status = "PASS",
                    version = manifest.Version,
                    sourceCommit = manifest.SourceCommit,
                    envelopeSha256 = Convert.ToHexStringLower(SHA256.HashData(envelopeBytes)),
                    msiSha256 = manifest.PackageSha256,
                    msiSizeBytes = manifest.PackageSizeBytes
                }));
                return 0;
            }
            Console.WriteLine("PaRuX signed release verification: PASS");
            Console.WriteLine("Version:       " + manifest.Version);
            Console.WriteLine("Source commit: " + manifest.SourceCommit);
            Console.WriteLine("MSI SHA-256:   " + manifest.PackageSha256);
            Console.WriteLine("MSI size:      " + manifest.PackageSizeBytes);
            return 0;
        }
        catch (Exception ex)
        {
            if (json)
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    scope = "signed update envelope and MSI byte identity only",
                    status = "FAIL",
                    stage
                }));
            else
                Console.Error.WriteLine("PaRuX signed release verification: FAIL - " + ex.Message);
            return 1;
        }
    }

    private static byte[] ReadEnvelope(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length <= 0 || length > SignedAppUpdateVerifier.MaximumEnvelopeBytes)
            throw new InvalidDataException("Signed update envelope size is outside the allowed bound.");
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("Signed update envelope changed while it was read.");
        return bytes;
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length == 2)
                throw new ArgumentException("Options must use --name value syntax.");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException(token + " requires a value.");
            string name = token[2..].ToLowerInvariant();
            if (name is not ("msi" or "envelope" or "version" or "source-commit" or "format"))
                throw new ArgumentException("Unrecognized release-verifier option.");
            if (!options.TryAdd(name, args[++i]))
                throw new ArgumentException("Duplicate release-verifier option --" + name + ".");
        }
        return options;
    }

    private static string Require(Dictionary<string, string> options, string name) =>
        options.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException("Missing required option --" + name + ".");
}