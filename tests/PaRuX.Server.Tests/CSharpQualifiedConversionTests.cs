using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedConversionTests
{
    internal const string Fixture = """
        namespace Scale;
        public readonly struct Reading
        {
        #line 500
            public static implicit operator
                @Celsius(Reading source) => default;
            public static explicit operator checked
                Fahrenheit(Reading source) => default;
        }
        public readonly struct Sensor
        {
            public static implicit operator Celsius(Sensor source) => default;
            public static explicit operator checked Fahrenheit(Sensor source) => default;
        }
        """;

    [Fact]
    public void Shared_target_spelling_is_disambiguated_by_owner_and_physical_token_line()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        var reading = Assert.Single(rows, row => row.Name == "implicit operator Scale.Reading -> Celsius");
        Assert.Equal(6, reading.LineNumber);
        Assert.Equal("implicit operator Scale.Reading -> @Celsius", reading.Signature);
        Assert.Equal(8, Assert.Single(rows, row => row.Name == "explicit operator checked Scale.Reading -> Fahrenheit").LineNumber);
        Assert.Equal(12, Assert.Single(rows, row => row.Name == "implicit operator Scale.Sensor -> Celsius").LineNumber);
        Assert.Equal(13, Assert.Single(rows, row => row.Name == "explicit operator checked Scale.Sensor -> Fahrenheit").LineNumber);
        int start = rows.FindIndex(row => row.Name.Contains(" -> ", StringComparison.Ordinal));
        Assert.True(start > rows.FindLastIndex(row => row.Name == "explicit operator checked Fahrenheit"));
        Assert.All(rows.Skip(start), row => Assert.Contains(" -> ", row.Name));
    }

    [Fact]
    public void Same_owner_type_spelling_and_case_collisions_remain_ambiguous_without_suppressing_another_owner()
    {
        const string fixture = """
            namespace Scale;
            partial struct Reading
            {
                public static implicit operator Celsius(Reading source) => default;
            }
            partial struct @Reading
            {
                public static implicit operator @Celsius(int source) => default;
            }
            struct reading
            {
                public static implicit operator Celsius(reading source) => default;
            }
            struct Sensor
            {
                public static implicit operator Celsius(Sensor source) => default;
                public static explicit operator checked Fahrenheit(Sensor source) => default;
            }
            """;
        var rows = CSharpDeclarationIndex.TryRead(fixture.Split('\n'), default)!;
        var alias = Assert.Single(rows, row => row.Name.Contains(" -> ", StringComparison.Ordinal));
        Assert.Equal("implicit operator Scale.Sensor -> Celsius", alias.Name);
        Assert.Equal(16, alias.LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.Contains("Reading ->", StringComparison.OrdinalIgnoreCase));
    }
}
