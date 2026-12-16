using System;
using System.Linq;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// A stale chat card or a Completed status alone is never authority to
    /// integrate autonomous code into a user repository. A fresh, Core-owned
    /// task must have an independent PASS and accepted deterministic command
    /// evidence tied to its task identity. This does not replace a same-diff
    /// review or the explicit user confirmation.
    /// </summary>
    public static class CodingTaskApplyAdmissionPolicy
    {
        public static bool CanApply(AgentTaskDto? task, string? expectedTaskId)
        {
            if (task == null || string.IsNullOrWhiteSpace(expectedTaskId)
                || !string.Equals(task.Id, expectedTaskId, StringComparison.Ordinal)
                || !string.Equals(task.Role, "coding", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(task.Status, AgentTaskStatus.Completed, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(task.VerificationStatus, "pass", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(task.ResultJson)
                || task.ResultJson.Length > 1_000_000)
                return false;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(task.ResultJson);
                JsonElement root = doc.RootElement;
                return root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("goalReported", out JsonElement goal)
                    && goal.ValueKind == JsonValueKind.True
                    && root.TryGetProperty("verifiedByCommand", out JsonElement verified)
                    && verified.ValueKind == JsonValueKind.True
                    && root.TryGetProperty("verificationPending", out JsonElement pending)
                    && pending.ValueKind == JsonValueKind.False
                    && root.TryGetProperty("browserPostconditionPending", out JsonElement browserPending)
                    && browserPending.ValueKind == JsonValueKind.False
                    && root.TryGetProperty("checkpointSessionId", out JsonElement checkpoint)
                    && checkpoint.ValueKind == JsonValueKind.String
                    && string.Equals(checkpoint.GetString(), expectedTaskId, StringComparison.Ordinal)
                    && root.TryGetProperty("verifiedWorkspaceFingerprint", out JsonElement fingerprint)
                    && fingerprint.ValueKind == JsonValueKind.String
                    && IsValidDigest(fingerprint.GetString());
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// The Git-state fingerprint that the verifier accepted for an admissible task. Apply must reproduce exactly
        /// this state, so the verified receipt is bound to the reviewed diff instead of merely being present.
        /// </summary>
        public static string? TryGetVerifiedWorkspaceFingerprint(AgentTaskDto? task, string? expectedTaskId)
        {
            if (!CanApply(task, expectedTaskId)) return null;
            using JsonDocument document = JsonDocument.Parse(task!.ResultJson!);
            return document.RootElement.GetProperty("verifiedWorkspaceFingerprint").GetString();
        }

        // This reader never consults the live worktree. A completed task's
        // historical diff must rederive the exact fingerprint Core accepted.
        internal static string? TryGetSavedInlineDiff(AgentTaskDto? task, string? expectedTaskId)
        {
            try
            {
                if (!CanApply(task, expectedTaskId)) return null;
                using var document = JsonDocument.Parse(task!.ResultJson!,
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = document.RootElement;
                if (!ExactFields(root, "workspaceMode", "verifiedInlineDiff", "verifiedWorkspaceFingerprint", "diff",
                    "goalReported", "verifiedByCommand", "verificationPending", "browserPostconditionPending", "checkpointSessionId")
                    || !TryText(root, "workspaceMode", out var mode) || mode != "single-repository"
                    || !TryText(root, "diff", out var diff) || !TryText(root, "verifiedWorkspaceFingerprint", out var fingerprint)
                    || !root.TryGetProperty("verifiedInlineDiff", out var proof) || proof.ValueKind != JsonValueKind.Object
                    || !ExactFields(proof, "version", "head", "diffSha256") || !proof.TryGetProperty("version", out var version)
                    || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1
                    || !TryText(proof, "head", out var head) || !TryText(proof, "diffSha256", out var digest))
                    return null;

                const int Bound = CodingWorkspaceVerificationFingerprint.MaximumInlineReviewCharacters;
                if (diff.Length > Bound || diff.Any(ch => (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
                    || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format))
                    return null;

                var reconstructed = new CodingWorkspaceVerificationFingerprint.Snapshot(fingerprint, head, diff);
                return CodingWorkspaceVerificationFingerprint.ProveInlineDiff(reconstructed, diff, Bound) is { } exact
                    && string.Equals(exact.DiffSha256, digest, StringComparison.Ordinal) ? diff : null;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
            { return null; }

            static bool TryText(JsonElement obj, string key, out string text)
            {
                text = string.Empty;
                if (!obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return false;
                text = value.GetString() ?? string.Empty;
                return text.Length > 0;
            }

            static bool ExactFields(JsonElement obj, params string[] names) => obj.EnumerateObject().All(property =>
                !names.Any(name => !property.NameEquals(name)
                    && string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)));
        }

        internal static bool MatchesVerifiedWorkspace(string? coreFingerprint, string? observedFingerprint) =>
            IsValidDigest(coreFingerprint)
            && string.Equals(coreFingerprint, observedFingerprint, StringComparison.Ordinal);

        private static bool IsValidDigest(string? fingerprint)
        {
            if (fingerprint == null || fingerprint.Length != 64) return false;
            foreach (char ch in fingerprint)
                if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
                    return false;
            return true;
        }
    }
}
