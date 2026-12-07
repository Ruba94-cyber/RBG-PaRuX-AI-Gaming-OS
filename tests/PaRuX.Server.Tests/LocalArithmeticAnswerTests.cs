using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalArithmeticAnswerTests
{
    [Theory]
    [InlineData("2+2", "4")]
    [InlineData("Quanto fa (47 + 3) * 2?", "100")]
    [InlineData("what is 12 × 8?", "96")]
    [InlineData("calcola 7,5 / 2", "3.75")]
    [InlineData("-3 + 10", "7")]
    [InlineData("Quanto fa 17 per 23? Rispondi solo con il numero.", "391")]
    [InlineData("quanto fa 17 per 23?", "391")]
    [InlineData("Quant'è 100 diviso 8?", "12.5")]
    [InlineData("calcola 9 diviso per 3 più 2 meno 1", "4")]
    [InlineData("Quanto fa 6 volte 7?", "42")]
    [InlineData("what is 6 times 7? Answer with just the number.", "42")]
    [InlineData("what's 20 divided by 4 plus 1", "6")]
    [InlineData("12 x 3", "36")]
    public void Explicit_bounded_arithmetic_is_answered_locally(string prompt, string expected)
    {
        Assert.True(LocalArithmeticAnswer.TryCreate(prompt, out string answer));
        Assert.Equal(expected, answer);
    }

    [Fact]
    public void Division_by_zero_is_a_clear_result_not_a_false_success()
    {
        Assert.True(LocalArithmeticAnswer.TryCreate("calcola 1/0", out string answer));
        Assert.Equal("Impossibile dividere per zero.", answer);
    }

    [Theory]
    [InlineData("2026-08-29")]
    [InlineData("La versione 2+2 non funziona")]
    [InlineData("2^8")]
    [InlineData("123")]
    [InlineData("Quanto fa 47 volte 89? Ragiona passo passo")]
    [InlineData("(2+3")]
    [InlineData("what is 17 per 23?")]
    [InlineData("100 km per 2 ore")]
    [InlineData("Quanto fa 17 per 23? Spiegami il procedimento.")]
    [InlineData("Quanto fa 17 per 23 euro?")]
    public void Ambiguous_or_unsupported_text_falls_through_to_normal_routing(string prompt)
    {
        Assert.False(LocalArithmeticAnswer.TryCreate(prompt, out _));
    }
}
