using Xunit;

namespace PaRuX.Server.Tests;

// Use discovery-time skip instead of a green early return: receipts must distinguish
// ordinary managed tests from a deliberately omitted performance/corpus exercise.
internal sealed class BenchmarkOptInFactAttribute : FactAttribute
{
    public BenchmarkOptInFactAttribute(string variable, bool requireValueOne = true)
    {
        string? configured = Environment.GetEnvironmentVariable(variable);
        bool enabled = requireValueOne ? configured == "1" : !string.IsNullOrWhiteSpace(configured);
        if (!enabled)
            Skip = requireValueOne ? $"Opt-in benchmark requires {variable}=1."
                : $"Opt-in repository corpus requires {variable}.";
    }
}

