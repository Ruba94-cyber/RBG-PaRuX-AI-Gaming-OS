using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Report an unavailable Windows pilot as not run at test discovery, not as a successful return.</summary>
internal sealed class OptInWindowsAcceptanceFactAttribute : FactAttribute
{
    public OptInWindowsAcceptanceFactAttribute(string variable, bool requiresOne = false)
    {
        if (!OperatingSystem.IsWindows())
            Skip = "NOT RUN: this pilot requires native Windows.";
        else
        {
            string? configured = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(configured) || (requiresOne && configured != "1"))
                Skip = "NOT RUN: no explicit pilot input is configured.";
        }
    }
}
