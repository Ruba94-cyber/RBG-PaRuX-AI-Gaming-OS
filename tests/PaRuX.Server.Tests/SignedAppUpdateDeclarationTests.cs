using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

// Shape fixtures only. No private keys, signed release payloads or packages.
public sealed class SignedAppUpdateDeclarationTests
{
    private static readonly JsonSerializerOptions Legacy = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Canonical_declarations_and_unused_extensions_preserve_the_established_update_format()
    {
        string payload = Canonical();
        var validated = ReadManifest(payload[..^1] + ""","futureMetadata":{"testOnly":1},"FUTUREMETADATA":{} }""");
        Assert.Equal(2, validated.SchemaVersion);
        Assert.Equal("win-x64", validated.Architecture);
        Assert.Null(validated.ReleaseNotesUrl);
        Assert.Equal("1.5.0", validated.Version);

        var envelope = ReadEnvelope("""{"payloadBase64":"YWJj","signatureBase64":"ZGVm","fixtureMetadata":{}}""");
        Assert.Equal("YWJj", envelope.PayloadBase64);
        Assert.Equal("ZGVm", envelope.SignatureBase64);
    }

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("architecture")]
    [InlineData("packageSizeBytes")]
    [InlineData("issuedUtc")]
    public void Required_manifest_evidence_must_be_declared_not_inferred_from_object_defaults(string field)
    {
        JsonObject payload = JsonNode.Parse(Canonical())!.AsObject();
        Assert.True(payload.Remove(field));
        Assert.ThrowsAny<JsonException>(() => ParseManifest(payload.ToJsonString()));
    }

    [Theory]
    [InlineData(",\"schemaVersion\":2")]
    [InlineData(",\"SchemaVersion\":2")]
    [InlineData(",\"architecture\":\"win-x64\"")]
    [InlineData(",\"ARCHITECTURE\":\"win-x64\"")]
    [InlineData(",\"packageSizeBytes\":8192")]
    [InlineData(",\"ISSUEDUTC\":\"2000-01-01T00:00:00Z\"")]
    [InlineData(",\"ReleaseNotesUrl\":null")]
    [InlineData(",\"source\\u0043ommit\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"")]
    public void Repeated_or_noncanonical_evidence_is_rejected_even_if_the_last_value_would_be_usable(string addition)
    {
        string payload = Canonical();
        Assert.ThrowsAny<JsonException>(() => ParseManifest(payload[..^1] + addition + "}"));
    }

    [Theory]
    [InlineData("SchemaVersion", "schemaVersion")]
    [InlineData("Architecture", "architecture")]
    public void A_noncanonical_spelling_is_not_a_declaration_when_the_canonical_field_is_absent(string alias, string field)
    {
        string payload = Canonical();
        Assert.ThrowsAny<JsonException>(() => ParseManifest(payload.Replace($"\"{field}\"", $"\"{alias}\"", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("""{"payloadBase64":"YWJj"}""")]
    [InlineData("""{"payloadBase64":"YWJj","signatureBase64":"ZGVm","signatureBase64":"ZGVm"}""")]
    [InlineData("""{"payloadBase64":"YWJj","signatureBase64":"ZGVm","PAYLOADBASE64":"YWJj"}""")]
    [InlineData("""{"PayloadBase64":"YWJj","signatureBase64":"ZGVm"}""")]
    public void Envelope_ambiguity_is_refused_before_decoding_either_value(string shape) =>
        Assert.ThrowsAny<JsonException>(() => ReadEnvelope(shape));

    [Fact]
    public void Both_authentication_and_offline_package_receipts_use_the_exact_payload_parser()
    {
        const string relative = "src/PaRuX.App/Services/SignedAppUpdateChannel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("public static SignedAppUpdateVerification Verify(", StringComparison.Ordinal);
        string verify = source[start..source.IndexOf("internal static SignedAppUpdateManifest RequireReviewedManifest", start, StringComparison.Ordinal)];
        int envelope = verify.IndexOf("ParseEnvelope(envelopeJson)", StringComparison.Ordinal);
        int signature = verify.IndexOf("rsa.VerifyData(payload, signature", StringComparison.Ordinal);
        int manifest = verify.IndexOf("ParseManifestPayload(payload)", StringComparison.Ordinal);
        int validated = verify.IndexOf("ValidateManifest(manifest)", StringComparison.Ordinal);
        Assert.True(envelope >= 0 && envelope < signature && signature < manifest && manifest < validated);
        const string shared = @"PaRuX.App\Services\SignedAppUpdateChannel.cs";
        foreach (string consumer in new[] { "tools/PaRuX.ReleaseVerifier", "src/PaRuX.UpdateHelper" })
        {
            string project = Path.GetFileName(consumer);
            Assert.Contains(shared, File.ReadAllText(Path.Combine(root.FullName, consumer, project + ".csproj")));
            Assert.Contains("SignedAppUpdateVerifier.Verify(",
                File.ReadAllText(Path.Combine(root.FullName, consumer, "Program.cs")));
        }
    }

    private static SignedAppUpdateManifest ReadManifest(string json)
    {
        var manifest = ParseManifest(json);
        Assert.Null(SignedAppUpdateVerifier.ValidateManifest(manifest));
        return Assert.IsType<SignedAppUpdateManifest>(manifest);
    }

    private static SignedAppUpdateManifest? ParseManifest(string json) => Parse(
        "ParseManifestPayload", Encoding.UTF8.GetBytes(json), () => JsonSerializer.Deserialize<SignedAppUpdateManifest>(json, Legacy));

    private static SignedAppUpdateEnvelope ReadEnvelope(string json) => Assert.IsType<SignedAppUpdateEnvelope>(Parse(
        "ParseEnvelope", json, () => JsonSerializer.Deserialize<SignedAppUpdateEnvelope>(json, Legacy)));

    // Allows the same fixture to demonstrate the exact previous implementation.
    private static T? Parse<T>(string method, object arg, Func<T?> previous) where T : class
    {
        var parser = typeof(SignedAppUpdateVerifier).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic);
        if (parser is null) return previous();
        try { return (T?)parser.Invoke(null, [arg]); }
        catch (TargetInvocationException e) when (e.InnerException is JsonException malformed) { throw malformed; }
    }

    private static string Canonical() => JsonSerializer.Serialize(new SignedAppUpdateManifest
    {
        Version = "1.5.0", SourceCommit = new string('b', 40), PackageSha256 = new string('a', 64),
        PackageSizeBytes = 8192, IssuedUtc = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        PackageUrl = "https://github.com/" + SignedAppUpdateVerifier.Repository + "/releases/download/v1.5.0/PaRuX-1.5.0-win-x64.msi"
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
}
