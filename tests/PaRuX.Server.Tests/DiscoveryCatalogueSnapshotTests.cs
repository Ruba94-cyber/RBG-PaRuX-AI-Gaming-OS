using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoveryCatalogueSnapshotTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void Strict_snapshot_retains_the_supported_encodings_and_literal_replacement_character(int id, bool bom)
    {
        const string input = """{"license":"Licenza à � 🚀"}""";
        byte[] text = Codec(id).GetBytes(input);
        byte[] bytes = bom ? [.. Codec(id).GetPreamble(), .. text] : text;
        Assert.Equal(input, Read(bytes, bytes.Length));
    }

    [Theory]
    [InlineData(0, false, "C328")]
    [InlineData(0, true, "EDA080")]
    [InlineData(1, true, "00D8")]
    [InlineData(2, true, "D800")]
    [InlineData(3, true, "00001100")]
    [InlineData(4, true, "00110000")]
    public void Malformed_code_units_cannot_be_substituted_inside_json_strings(int id, bool bom, string invalidHex)
    {
        Encoding encoding = Codec(id);
        byte[] bytes = [.. (bom ? encoding.GetPreamble() : []), .. encoding.GetBytes("{\"license\":\""),
            .. Convert.FromHexString(invalidHex), .. encoding.GetBytes("\"}")];
        Assert.Throws<InvalidDataException>(() => Read(bytes, bytes.Length));
    }

    [Fact]
    public void Snapshot_keeps_byte_bounds_independent_of_character_count()
    {
        byte[] bytes = [.. Codec(3).GetPreamble(), .. Codec(3).GetBytes("{}")];
        Assert.Throws<InvalidDataException>(() => Read(bytes, bytes.Length - 1));
        Assert.Throws<InvalidDataException>(() => Read([], 100));
    }

    private static Encoding Codec(int id) => id switch
    {
        0 => new UTF8Encoding(true),
        1 => Encoding.Unicode,
        2 => Encoding.BigEndianUnicode,
        3 => Encoding.UTF32,
        4 => new UTF32Encoding(true, true),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    private static string Read(byte[] bytes, int limit)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            return DiscoveryCatalogueSnapshot.ReadText(path, limit);
        }
        finally { File.Delete(path); }
    }
}
