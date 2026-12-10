using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Inert text exchange for template fields only. Parsing cannot save or schedule a workflow.</summary>
internal static class WorkflowTemplateExchange
{
    internal const int MaximumTextCharacters = 2 * 1024 * 1024;
    private const string FormatId = "parux-workflow-template-v1";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 8,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record Payload([property: JsonRequired] string Format, [property: JsonRequired] string Name,
        [property: JsonRequired] string? Description, [property: JsonRequired] List<Step> Steps);

    private sealed record Step([property: JsonRequired] string Name, [property: JsonRequired] string Goal,
        [property: JsonRequired] string? Role, [property: JsonRequired] List<int> DependsOnStepIndexes);

    internal static string? Format(WorkflowDto source)
    {
        if (WorkflowStepEditor.CopySavedStepsAsNewDraft(source) is not { } steps
            || !Eligible(source.Name, source.Description, steps)) return null;
        string text = JsonSerializer.Serialize(new Payload(FormatId, source.Name, source.Description,
            steps.Select(step => new Step(step.Name, step.Goal, step.Role, step.DependsOnStepIndexes)).ToList()), Options);
        return text.Length <= MaximumTextCharacters ? text : null;
    }

    internal static CreateWorkflowRequest? Parse(string? text)
    {
        if (text is null || text.Length is < 2 or > MaximumTextCharacters) return null;
        try
        {
            // Validate the input itself before the JSON parser can replace unmatched
            // surrogates. Decoded strings are checked once more before review.
            _ = new UTF8Encoding(false, true).GetByteCount(text);
            var payload = JsonSerializer.Deserialize<Payload>(text, Options);
            if (payload?.Format != FormatId || payload.Steps is not { Count: > 0 and <= WorkflowStepEditor.MaximumSteps } rows
                || rows.Any(row => row is null)) return null;
            var steps = rows.Select(row => new WorkflowStepTemplate
            {
                Name = row.Name, Goal = row.Goal, Role = row.Role, DependsOnStepIndexes = row.DependsOnStepIndexes
            }).ToList();
            return Eligible(payload.Name, payload.Description, steps)
                ? new CreateWorkflowRequest { Name = payload.Name, Description = payload.Description, Steps = steps } : null;
        }
        catch (Exception ex) when (ex is JsonException or EncoderFallbackException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool Eligible(string? name, string? description, IReadOnlyList<WorkflowStepTemplate> steps) =>
        !string.IsNullOrWhiteSpace(name) && SafeText(name, 4096) && (description is null || SafeText(description, 16_000))
        && WorkflowStepEditor.HasBoundedSavedSteps(steps)
        && steps.All(step => SafeText(step.Name, 4096) && SafeText(step.Goal, WorkflowStepEditor.MaximumGoalCharacters)
            && step.Role is null or "planner" or "research" or "documentation" or "review" or "coding" or "testing" or "security");

    private static bool SafeText(string value, int limit)
    {
        if (value.Length > limit) return false;
        try { _ = new UTF8Encoding(false, true).GetByteCount(value); }
        catch (EncoderFallbackException) { return false; }
        return !value.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format
            || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control && rune.Value is not ('\r' or '\n' or '\t'));
    }
}
