using System.Net;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PublicAddress192RangeTests
{
    [Theory]
    [InlineData("192.0.66.96", true)]    // hackaday.com (WordPress.com): was refused as unsafe
    [InlineData("192.0.78.9", true)]
    [InlineData("192.0.0.1", false)]
    [InlineData("192.0.0.170", false)]
    [InlineData("192.0.2.10", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("::ffff:192.0.2.10", false)]
    public void Only_the_reserved_blocks_of_192_0_are_refused(string address, bool allowed) =>
        Assert.Equal(allowed, ExplicitApiInferenceTransport.IsPublicAddress(IPAddress.Parse(address)));
}
