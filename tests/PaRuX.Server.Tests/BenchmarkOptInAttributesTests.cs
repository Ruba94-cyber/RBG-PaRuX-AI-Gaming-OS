using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BenchmarkOptInAttributesTests
{
    [Fact]
    public void Discovery_requires_the_exact_opt_in_or_a_configured_corpus()
    {
        string variable = "PARUX_TEST_BENCH_ATTRIBUTE_" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Contains(variable, new BenchmarkOptInFactAttribute(variable).Skip);
            Assert.Contains(variable, new BenchmarkOptInFactAttribute(variable, false).Skip);
            Environment.SetEnvironmentVariable(variable, "true");
            Assert.NotNull(new BenchmarkOptInFactAttribute(variable).Skip);
            Environment.SetEnvironmentVariable(variable, "1");
            Assert.Null(new BenchmarkOptInFactAttribute(variable).Skip);
            Environment.SetEnvironmentVariable(variable, "configured-corpus");
            Assert.Null(new BenchmarkOptInFactAttribute(variable, false).Skip);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }
}
