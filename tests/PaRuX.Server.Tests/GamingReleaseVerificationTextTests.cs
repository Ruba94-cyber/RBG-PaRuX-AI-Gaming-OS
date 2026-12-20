using System.Collections.Generic;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GamingReleaseVerificationTextTests
{
    [Fact]
    public void Verified_ShowsMeasuredMibInBothLanguages()
    {
        var status = new GamingStatusDto { AiReleaseVerification = "verified", AiVramUsedChangeMib = -3299 };
        Assert.Equal("PaRuX AI stopped · same NVIDIA card: 3299 MiB less used (whole card)", GamingReleaseVerificationText.English(status));
        Assert.Equal("IA PaRuX arrestata · stessa scheda NVIDIA: 3299 MiB in meno (intera scheda)", GamingReleaseVerificationText.Italian(status));
    }

    [Fact]
    public void Verified_WithoutMeasuredMib_NeverInventsANumber()
    {
        var status = new GamingStatusDto { AiReleaseVerification = "verified", AiVramReleasedMib = 99 };
        Assert.DoesNotContain("MiB", GamingReleaseVerificationText.English(status));
        Assert.DoesNotContain("MiB", GamingReleaseVerificationText.Italian(status));
    }

    [Theory]
    [InlineData("unverified", "unverified", "non verificata")]
    [InlineData("not_released", "NOT confirmed", "NON confermato")]
    public void DegradedOutcomes_AreDescribedHonestly(string outcome, string english, string italian)
    {
        var status = new GamingStatusDto { AiReleaseVerification = outcome, AiVramReleasedMib = 12 };
        Assert.Contains(english, GamingReleaseVerificationText.English(status));
        Assert.Contains(italian, GamingReleaseVerificationText.Italian(status));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("something-else")]
    public void NoCheckOrUnknownOutcome_IsEmpty(string? outcome)
    {
        var status = new GamingStatusDto { AiReleaseVerification = outcome };
        Assert.Equal(string.Empty, GamingReleaseVerificationText.English(status));
        Assert.Equal(string.Empty, GamingReleaseVerificationText.Italian(status));
    }

    [Theory]
    [InlineData(0, "unchanged", "invariata")]
    [InlineData(52, "52 MiB more used (whole card)", "52 MiB in più (intera scheda)")]
    [InlineData(long.MinValue, "no comparable", "nessuna misura")]
    public void Verified_increase_zero_or_impossible_value_does_not_claim_freed_memory(long delta, string en, string it)
    {
        var status = new GamingStatusDto { AiReleaseVerification = "verified", AiVramUsedChangeMib = delta };
        Assert.Contains(en, GamingReleaseVerificationText.English(status));
        Assert.Contains(it, GamingReleaseVerificationText.Italian(status));
    }

    [Fact]
    public void EnsureLoadLogVerbosity_AddsLv4_WhenNoVerbosityIsSet()
    {
        var args = new List<string> { "--model", "m.gguf" };
        LlamaLoadLogParser.EnsureLoadLogVerbosity(args);
        Assert.Equal(new[] { "--model", "m.gguf", "-lv", "4" }, args);
    }

    [Theory]
    [InlineData("-lv")]
    [InlineData("--log-verbosity")]
    [InlineData("-v")]
    [InlineData("--verbose")]
    public void EnsureLoadLogVerbosity_KeepsAnExistingChoice(string flag)
    {
        var args = new List<string> { "--model", "m.gguf", flag };
        if (flag is "-lv" or "--log-verbosity") args.Add("2");
        List<string> before = new(args);
        LlamaLoadLogParser.EnsureLoadLogVerbosity(args);
        Assert.Equal(before, args);
    }
}
