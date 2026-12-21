using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>The whole read-only status envelope for one already-confirmed workflow task.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record WorkflowStepStatusProjection(string Id, string Status)
{
    internal const string HeaderName = "X-PaRuX-Workflow-Step-Status";
    internal const string HeaderValue = "1";
    internal const int MaximumResponseBytes = 512;

    internal static bool IsCanonicalId(string? id) =>
        Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && id == value.ToString("N");

    internal bool IsDisplayable(string expectedId) => Id == expectedId
        && IsCanonicalId(Id) && AgentTaskStatus.All.Contains(Status);
}
