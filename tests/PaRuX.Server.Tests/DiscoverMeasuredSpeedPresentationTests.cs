using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverMeasuredSpeedPresentationTests
{
    [Theory]
    [InlineData(false, 0.0007, "0.0007 tokens/s", "Decode speed")]
    [InlineData(true, 0.023, "0,023 token/s", "Velocità di generazione")]
    [InlineData(false, 19.25, "19.25 tokens/s", "Decode speed")]
    [InlineData(true, 19.25, "19,25 token/s", "Velocità di generazione")]
    public void Speed_is_explained_as_decode_and_positive_values_do_not_round_to_zero(
        bool italian, double rate, string value, string label)
    {
        string text = ModelDiscoverPolicy.SpeedText(rate, true, italian);
        Assert.Contains(value, text);
        Assert.Contains(label, text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fixed_workload_dates_distinguish_measurement_from_verification(bool italian)
    {
        DateTime recorded = new(2026, 12, 1, 10, 4, 0, DateTimeKind.Utc);
        DateTime verified = new(2026, 12, 2, 11, 5, 0, DateTimeKind.Utc);
        string text = ModelDiscoverPolicy.SpeedEvidenceDatesText(recorded, verified, italian);
        Assert.Equal(2, text.Split("UTC", StringSplitOptions.None).Length - 1);
        Assert.Contains("10:04", text);
        Assert.Contains("11:05", text);
        Assert.Contains(italian ? "Test chat fisso" : "Fixed chat test", text);
        Assert.Contains(italian ? "; verificato il" : "; checked", text);
    }

    [Fact]
    public void Only_scope_verified_measured_and_capped_results_include_proof_dates()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int measured = source.IndexOf("if (ModelDiscoverPolicy.IsVerifiedSpeedFor", StringComparison.Ordinal);
        int capped = source.IndexOf("else if (ModelDiscoverPolicy.IsCensoredSpeedFor", StringComparison.Ordinal);
        int other = source.IndexOf("card.SpeedStatus = response.Status switch", StringComparison.Ordinal);
        Assert.True(measured >= 0 && measured < capped && capped < other);
        Assert.Contains("ModelDiscoverPolicy.SpeedEvidenceDatesText", source[measured..capped]);
        Assert.Contains("ModelDiscoverPolicy.SpeedEvidenceDatesText", source[capped..other]);
    }
}
