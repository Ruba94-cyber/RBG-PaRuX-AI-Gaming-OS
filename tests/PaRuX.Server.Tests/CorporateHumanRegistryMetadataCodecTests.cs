using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateHumanRegistryMetadataCodecTests
{
    private const string Installation = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string First = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Second = "cccccccccccccccccccccccccccccccc";
    private const string Row = """{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","displayName":"Fixture Alpha","role":"viewer","enabled":true,"sessionGeneration":1}""";

    private static string Document(string rows = Row, string version = "1", string revision = "0") =>
        $$"""{"schemaVersion":{{version}},"installationId":"{{Installation}}","revision":{{revision}},"accounts":[{{rows}}]}""";

    private static CorporateHumanAccountRegistry? Read(string text, string? expected = Installation) =>
        CorporateHumanRegistryMetadataCodec.TryDecode(Encoding.UTF8.GetBytes(text), expected);

    [Fact]
    public void Deterministic_roundtrip_retains_exact_scope_and_revocation_generation()
    {
        var user = new CorporateHumanAccount(First, "Fixture Café", CorporateHumanRole.Viewer, false, 9);
        var other = new CorporateHumanAccount(Second, "Fixture Beta", CorporateHumanRole.Operator, true, 3);
        var original = CorporateHumanAccountRegistry.TryCreate(Installation, 5, [other, user])!;
        var bytes = CorporateHumanRegistryMetadataCodec.Encode(original);
        var decoded = Assert.IsType<CorporateHumanAccountRegistry>(
            CorporateHumanRegistryMetadataCodec.TryDecode(bytes, Installation));
        Assert.Equal(5, decoded.Revision);
        Assert.Equal(user, decoded.Accounts[First]);
        Assert.Equal(other, decoded.Accounts[Second]);
        Assert.Equal(bytes, CorporateHumanRegistryMetadataCodec.Encode(decoded));
        Assert.Null(decoded.RevokeSessions(Installation, 5, First, 8));
        Assert.Equal(10, decoded.RevokeSessions(Installation, 5, First, 9)!.Value.Receipt.SessionGeneration);
        Assert.Null(CorporateHumanRegistryMetadataCodec.TryDecode(bytes, Second));
        Assert.Null(CorporateHumanRegistryMetadataCodec.TryDecode(bytes, null));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("\"1\"")]
    [InlineData("1.0")]
    [InlineData("1e0")]
    public void Requires_exact_version_number(string text) => Assert.Null(Read(Document(version: text)));

    [Fact]
    public void Contradictory_or_foreign_envelope_members_never_yield_a_registry()
    {
        Assert.Null(Read(Document().Replace("\"revision\":0", "\"revision\":0,\"revision\":1")));
        Assert.Null(Read(Document().Replace("\"revision\":0", "\"Revision\":0")));
        Assert.Null(Read(Document(revision: "9223372036854775808")));
        Assert.Null(Read(Document(revision: "-1")));
        Assert.Null(Read(Document() + "{}"));
        Assert.Null(Read(Document().Replace("\"accounts\"", "\"extension\":{},\"accounts\"")));
    }

    [Theory]
    [InlineData("\"role\":\"viewer\"", "\"role\":\"viewer\",\"role\":\"operator\"")]
    [InlineData("\"role\":\"viewer\"", "\"role\":\"desktop\"")]
    [InlineData("\"role\":\"viewer\"", "\"role\":\"Viewer\"")]
    [InlineData("\"enabled\":true", "\"enabled\":\"true\"")]
    [InlineData("\"enabled\":true", "\"enabled\":true,\"sessionSecret\":null")]
    [InlineData("\"sessionGeneration\":1", "\"sessionGeneration\":0")]
    [InlineData("\"displayName\":\"Fixture Alpha\"", "\"displayName\":\"\\ud800\"")]
    public void Malformed_account_rows_do_not_get_partially_loaded(string from, string to) =>
        Assert.Null(Read(Document(Row.Replace(from, to))));

    [Fact]
    public void Invalid_duplicates_and_limits_refuse_but_valid_empty_and_maximum_snapshots_roundtrip()
    {
        Assert.NotNull(Read(Document(rows: "")));
        Assert.Null(Read(Document(Row + "," + Row)));
        Assert.Null(Read(Document(string.Join(",", Enumerable.Repeat(Row, 129)))));
        Assert.Null(Read(Document() + new string(' ', CorporateHumanRegistryMetadataCodec.MaximumBytes)));
        byte[] invalidUtf8 = Encoding.UTF8.GetBytes(Document());
        invalidUtf8[Encoding.UTF8.GetByteCount(Document().Split("Fixture Alpha")[0])] = 0xff;
        Assert.Null(CorporateHumanRegistryMetadataCodec.TryDecode(invalidUtf8, Installation));
        var accounts = Enumerable.Range(1, CorporateHumanAccountRegistry.MaximumAccounts)
            .Select(i => new CorporateHumanAccount(new Guid(i, 0, 0, new byte[8]).ToString("N"),
                new string('界', 76) + i.ToString("D3"), CorporateHumanRole.Operator, true, long.MaxValue)).ToArray();
        var max = CorporateHumanAccountRegistry.TryCreate(Installation, long.MaxValue, accounts)!;
        var bytes = CorporateHumanRegistryMetadataCodec.Encode(max);
        Assert.True(bytes.Length <= CorporateHumanRegistryMetadataCodec.MaximumBytes);
        Assert.Equal(accounts.Length,
            CorporateHumanRegistryMetadataCodec.TryDecode(bytes, Installation)!.Accounts.Count);
    }
}
