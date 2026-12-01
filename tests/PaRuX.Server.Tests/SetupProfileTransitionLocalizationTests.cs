using System.Globalization;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>The failure text shown when a setup-profile switch is rolled back is localized (English default, Italian for it-IT).</summary>
public sealed class SetupProfileTransitionLocalizationTests
{
    private static SetupTransitionPlan AiOnlyFromNothing() =>
        SetupProfileTransition.Plan(new SetupRunningServices(false, false, false), SetupProfile.AiOnly, false, false);

    private static async Task<SetupTransitionResult> RunWithCulture(string culture, Func<SetupTransitionStep, CancellationToken, Task<bool>> run)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            return await SetupProfileTransition.ApplyAsync(AiOnlyFromNothing(), SetupProfile.Both, run, CancellationToken.None);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task Reported_step_failure_is_English_under_the_English_culture()
    {
        SetupTransitionResult result = await RunWithCulture("en-US", (_, _) => Task.FromResult(false));

        Assert.False(result.Success);
        Assert.StartsWith("Could not switch (LocalAi start: the step reported a failure). ", result.Message, StringComparison.Ordinal);
        Assert.Contains("Everything was put back as it was.", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reported_step_failure_is_Italian_under_the_Italian_culture()
    {
        SetupTransitionResult result = await RunWithCulture("it-IT", (_, _) => Task.FromResult(false));

        Assert.False(result.Success);
        Assert.StartsWith("Impossibile cambiare (IA locale avvio: il passaggio ha segnalato un errore). ", result.Message, StringComparison.Ordinal);
        Assert.Contains("Tutto è stato ripristinato com'era.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not switch", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Thrown_exception_keeps_only_the_type_name_in_both_languages()
    {
        SetupTransitionResult english = await RunWithCulture("en-US", (_, _) => throw new InvalidOperationException("boom"));
        SetupTransitionResult italian = await RunWithCulture("it-IT", (_, _) => throw new InvalidOperationException("boom"));

        Assert.Contains("InvalidOperationException", english.Message, StringComparison.Ordinal);
        Assert.Contains("eccezione InvalidOperationException", italian.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", english.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", italian.Message, StringComparison.Ordinal);
    }
}
