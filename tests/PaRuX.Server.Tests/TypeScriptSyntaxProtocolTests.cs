using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TypeScriptSyntaxProtocolTests
{
    private const string Source = "// fixture\r\nexport type Résumé = string;\n";
    private static string SourceSha256 => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Source)));
    private const string Declaration =
        """{"name":"Résumé","signature":"type Résumé","lineNumber":2,"column":13}""";

    private static byte[] Frame(string members) => Encoding.UTF8.GetBytes("{" + members + "}");

    private static byte[] Success(string rows = Declaration, int id = 7, string? sha = null) =>
        Frame($$""" "schema":2,"id":{{id}},"status":"ok","sourceSha256":"{{sha ?? SourceSha256}}","declarations":[{{rows}}] """);

    [Fact]
    public void Request_contains_only_framed_source_and_the_declared_extension()
    {
        byte[] request = TypeScriptSyntaxProtocol.BuildRequest(7, ".mts", Source);
        Assert.Equal((byte)'\n', request[^1]);
        using JsonDocument document = JsonDocument.Parse(request);
        JsonElement wire = document.RootElement;
        Assert.Equal(4, wire.EnumerateObject().Count());
        Assert.Equal(2, wire.GetProperty("schema").GetInt32());
        Assert.Equal(7, wire.GetProperty("id").GetInt32());
        Assert.Equal(".mts", wire.GetProperty("extension").GetString());
        Assert.Equal(Source, wire.GetProperty("source").GetString());
        Assert.False(wire.TryGetProperty("path", out _));
    }

    [Theory]
    [InlineData(".js")]
    [InlineData("../input.ts")]
    [InlineData(".TS")]
    public void Request_does_not_accept_a_file_path_or_an_unrecognized_extension(string extension) =>
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.BuildRequest(7, extension, Source));

    [Fact]
    public void Request_refuses_unrepresentable_text_and_excess_bytes_before_writing()
    {
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.BuildRequest(7, ".ts", "\uD800"));
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.BuildRequest(7, ".ts", new string(' ', 256 * 1024 + 1)));
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.BuildRequest(0, ".ts", Source));
    }

    [Fact]
    public void A_successful_reply_is_bound_to_the_source_bytes_and_the_request_id()
    {
        var actual = TypeScriptSyntaxProtocol.ReadReply(7, Source, Success());
        Assert.Equal("ok", actual.Status);
        Assert.Equal(new TypeScriptSyntaxProtocol.Declaration("Résumé", "type Résumé", 2, 13), Assert.Single(actual.Declarations));
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source, Success(id: 8)));
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source, Success(sha: new string('0', 64))));
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source.Replace("\r\n", "\n"), Success()));
    }

    [Theory]
    [InlineData("getter")]
    [InlineData("setter")]
    public void Accessor_kinds_reach_the_bound_reply_without_loosening_name_checks(string kind)
    {
        string accessor = Declaration.Replace("type Résumé", kind + " Résumé", StringComparison.Ordinal);
        var result = TypeScriptSyntaxProtocol.ReadReply(7, Source, Success(rows: accessor));
        Assert.Equal(kind + " Résumé", Assert.Single(result.Declarations).Signature);
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source,
            Success(rows: accessor.Replace(kind + " Résumé", kind + " Wrong", StringComparison.Ordinal))));
    }

    [Theory]
    [InlineData("""{"name":"Résumé","signature":"type wrong","lineNumber":2,"column":13}""")]
    [InlineData("""{"name":"Résumé","signature":"cmd Résumé","lineNumber":2,"column":13}""")]
    [InlineData("""{"name":"Résumé","signature":"type Résumé","lineNumber":12,"column":13}""")]
    [InlineData("""{"name":"Résumé","signature":"type Résumé","lineNumber":2,"column":99}""")]
    [InlineData("""{"name":"Résumé","signature":"type Résumé","lineNumber":2,"column":13,"path":"elsewhere"}""")]
    [InlineData("""{"name":"Résumé","name":"Résumé","signature":"type Résumé","lineNumber":2,"column":13}""")]
    public void Malformed_declarations_never_reach_the_index(string row) =>
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source, Success(rows: row)));

    [Fact]
    public void Duplicate_rows_oversized_frames_and_legacy_unbound_success_fail_closed()
    {
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source, Success(rows: Declaration + "," + Declaration)));
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source, new byte[2 * 1024 * 1024 + 1]));
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source,
            Frame(""" "schema":1,"id":7,"status":"ok","declarations":[] """)));
    }

    [Fact]
    public void A_known_failure_can_never_claim_declarations()
    {
        var actual = TypeScriptSyntaxProtocol.ReadReply(7, Source,
            Frame(""" "schema":2,"id":7,"status":"invalid_syntax" """));
        Assert.Equal("invalid_syntax", actual.Status);
        Assert.Empty(actual.Declarations);
        Assert.Throws<InvalidDataException>(() => TypeScriptSyntaxProtocol.ReadReply(7, Source,
            Frame(""" "schema":2,"id":7,"status":"invalid_syntax","declarations":[] """)));
    }
}
