using System.Net;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PairedModelGrantResponsePolicyTests
{
    [Theory]
    [InlineData(204, "Acknowledged")]
    [InlineData(403, "Refused")]
    [InlineData(404, "Unsupported")]
    [InlineData(405, "Unsupported")]
    [InlineData(501, "Unsupported")]
    [InlineData(200, "Unconfirmed")]
    [InlineData(202, "Unconfirmed")]
    [InlineData(307, "Unconfirmed")]
    [InlineData(409, "Unconfirmed")]
    [InlineData(429, "Unconfirmed")]
    [InlineData(503, "Unconfirmed")]
    public void Only_the_exact_owner_route_acknowledgement_is_success(int status, string outcome) =>
        Assert.Equal(outcome, PairedModelGrantResponsePolicy.Classify((HttpStatusCode)status).ToString());
}
