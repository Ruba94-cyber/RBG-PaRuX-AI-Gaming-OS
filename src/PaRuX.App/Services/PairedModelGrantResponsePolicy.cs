using System.Net;

namespace PaRuX.Services;

internal enum PairedModelGrantOutcome { Acknowledged, Unsupported, Refused, Unconfirmed }

internal static class PairedModelGrantResponsePolicy
{
    // Do not infer success from a generic 2xx, a redirect, or a reply body.
    internal static PairedModelGrantOutcome Classify(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NoContent => PairedModelGrantOutcome.Acknowledged,
        HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented =>
            PairedModelGrantOutcome.Unsupported,
        HttpStatusCode.Forbidden => PairedModelGrantOutcome.Refused,
        _ => PairedModelGrantOutcome.Unconfirmed
    };
}
