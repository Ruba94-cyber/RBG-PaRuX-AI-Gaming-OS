using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// Pure decisions for backup and restore dialogs shown in SettingsView.
    /// Maps each backup/restore Core outcome to a title, body, button labels, and destructive flag.
    /// Free of WinUI dependencies and fully testable in isolation.
    /// </summary>
    public static class BackupRestoreDecisionPresenter
    {
        public const string DialogTitleAutomationId = "Settings_Backup_Dialog_Title_Text";
        public const string DialogBodyAutomationId = "Settings_Backup_Dialog_Body_Text";

        /// <summary>
        /// Represents the presentation details of a confirmation or outcome dialog.
        /// </summary>
        public sealed record BackupDialogDecision(
            string Title,
            string Body,
            string PrimaryButtonText,
            string? SecondaryButtonText,
            bool IsPrimaryDestructive)
        {
            public string PrimaryButtonLabel => PrimaryButtonText;
            public string? SecondaryButtonLabel => SecondaryButtonText;
            public bool IsDestructive => IsPrimaryDestructive;
        }

        /// <summary>
        /// Explicit initial confirmation before starting an archive restore.
        /// </summary>
        public static BackupDialogDecision ConfirmRestore(string? archiveName = null)
        {
            string target = string.IsNullOrWhiteSpace(archiveName) ? "this backup" : $"\"{archiveName}\"";
            string body = "This replaces your current conversation history, Memory, indexed-folder configuration, "
                + "app settings, agent tasks, Context Graph, Artifact Workspace, Automations, Autopilot runs, "
                + $"and Eval Lab data with what's in {target}. This cannot be undone. "
                + "If the archive is invalid or from an unsupported PaRuX version, nothing will be changed.";

            return new BackupDialogDecision(
                Title: "Restore this backup?",
                Body: body,
                PrimaryButtonText: "Restore",
                SecondaryButtonText: "Cancel",
                IsPrimaryDestructive: true);
        }

        internal static BackupDialogDecision ConfirmRestoreWithArchiveReview(string? archiveName,
            BackupArchiveReview.Summary? review, bool italian)
        {
            var decision = ConfirmRestore(archiveName);
            string metadata = review is null
                ? (italian ? "Riepilogo locale non disponibile." : "Local archive summary unavailable.")
                : review.Counts.Count == 0
                    ? (italian ? "Nessun archivio dati dichiarato." : "No data stores declared.")
                    : (italian ? "Archivi dati dichiarati e presenti nella directory ZIP: " : "Data stores declared and listed in the ZIP: ")
                        + string.Join("; ", review.Counts.Select(item => Label(item.Category, italian) + " ("
                            + item.Stores.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")")) + ".";
            string caution = italian
                ? "Il riepilogo non verifica i dati, la privacy o la possibilità di ripristino."
                : "This summary does not verify data, privacy, or restorability.";
            string target = string.IsNullOrWhiteSpace(archiveName) ? (italian ? "questo backup" : "this backup") : $"\"{archiveName}\"";
            string warning = italian
                ? $"Il ripristino da {target} può sostituire i dati e le impostazioni correnti. L’operazione è distruttiva. Core verificherà tutto l’archivio prima del ripristino."
                : $"Restoring from {target} can replace current data and settings. This is destructive. Core will validate the full archive before restoring.";
            return decision with { Body = metadata + "\n\n" + caution + "\n\n" + warning };

            static string Label(BackupArchiveReview.Category category, bool it) => category switch
            {
                BackupArchiveReview.Category.Conversations => it ? "Conversazioni" : "Conversations",
                BackupArchiveReview.Category.MemoryAndDocuments => it ? "Memoria e configurazione documenti" : "Memory and document configuration",
                BackupArchiveReview.Category.Settings => it ? "Impostazioni" : "Settings",
                BackupArchiveReview.Category.AgentAndAutomation => it ? "Agenti e automazioni" : "Agents and automation",
                BackupArchiveReview.Category.Workspace => it ? "Workspace e valutazioni" : "Workspace and evaluations",
                BackupArchiveReview.Category.ModelSettings => it ? "Configurazione e metadati modelli" : "Model configuration and metadata",
                BackupArchiveReview.Category.SkillsAndMedia => it ? "Competenze e workflow multimediali" : "Skills and media workflows",
                BackupArchiveReview.Category.SecuritySettingsNotApplied => it ? "Impostazioni di sicurezza non applicate" : "Security settings not applied",
                _ => it ? "Altri archivi dati" : "Other data stores"
            };
        }

        /// <summary>
        /// Explicit confirmation before deleting all safety snapshot archives.
        /// </summary>
        public static BackupDialogDecision ConfirmClearSafetySnapshots()
        {
            string body = "Before every restore PaRuX keeps an automatic copy of your current data so a failed restore can be undone. "
                + "Deleting them frees space and removes those copies; a restore that is running right now is not affected.";

            return new BackupDialogDecision(
                Title: "Delete safety snapshots?",
                Body: body,
                PrimaryButtonText: "Delete",
                SecondaryButtonText: "Cancel",
                IsPrimaryDestructive: true);
        }

        /// <summary>
        /// Outcome dialog when a restore operation has succeeded.
        /// </summary>
        public static BackupDialogDecision RestoreSucceeded(BackupContents? restored = null)
        {
            string body = restored == null
                ? "Backup restored successfully. Restart PaRuX to see everything reflected."
                : "Restored: " + restored.ConversationCount + " conversations, "
                  + restored.MemoryCount + " memory entries, " + restored.RagSourceCount + " RAG folders, "
                  + restored.TaskCount + " agent tasks, " + restored.ContextGraphEntityCount + " Context Graph entities, "
                  + restored.ArtifactCount + " artifacts, " + restored.AutomationCount + " automations, "
                  + restored.AutopilotRunCount + " Autopilot runs, " + restored.EvalDatasetCount + " Eval Lab datasets"
                  + (restored.SettingsIncluded ? ", and settings" : "") + ". Restart PaRuX to see everything reflected.";

            return new BackupDialogDecision(
                Title: "Restore completed",
                Body: body,
                PrimaryButtonText: "OK",
                SecondaryButtonText: null,
                IsPrimaryDestructive: false);
        }

        public static BackupDialogDecision RestoreSucceeded(BackupImportResult? result)
        {
            BackupDialogDecision decision = RestoreSucceeded(result?.Restored);
            if (result?.IgnoredSecuritySensitive is not { Count: > 0 } ignored) return decision;
            return decision with
            {
                Body = decision.Body + " For safety, this PC kept its current " + string.Join(", ", ignored)
                    + " - they are never restored from a backup. Re-pair devices or change those settings manually if needed."
            };
        }

        internal static BackupDialogDecision PresentConfirmedRestore(BackupImportResponsePolicy.RestoreSuccessEvidence evidence)
        {
            BackupDialogDecision decision = RestoreSucceeded(evidence.Result);
            if (evidence.Snapshot is not { } snapshot)
                return decision with
                {
                    Body = decision.Body + " A pre-restore safety archive was not identified in Core's response."
                };

            string coverage = snapshot.MissingStores switch
            {
                null => " Core did not confirm the snapshot's coverage.",
                { Count: 0 } => " Core reported no missing stores.",
                _ => " This snapshot is partial. These prior stores could not be saved: "
                    + string.Join(", ", snapshot.MissingStores) + "."
            };
            return decision with
            {
                Body = decision.Body + $"\n\nReported pre-restore safety archive: \"{snapshot.ArchiveName}\"."
                    + coverage + " For manual recovery, look in the backups folder inside the PaRuX data folder."
                    + " Check that the archive is still available before relying on it."
            };
        }

        // Do not re-enter the import failure path once Core has returned an exact success receipt.
        // Each existing refresh is tried at most once, and a retired view receives no further refreshes.
        internal static async Task<BackupDialogDecision> RefreshAfterConfirmedRestoreAsync(
            BackupDialogDecision confirmed, Func<bool> isCurrent, Func<Task> settings, Func<Task> memory,
            Func<Task> folders, bool italian)
        {
            bool stale = false;
            foreach (Func<Task> refresh in new[] { settings, memory, folders })
            {
                if (!isCurrent()) { stale = true; break; }
                try { await refresh(); }
                catch (OperationCanceledException) { stale = true; break; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { stale = true; }
            }
            if (!isCurrent()) stale = true;
            return !stale ? confirmed : confirmed with
            {
                Body = confirmed.Body + "\n\n" + (italian
                    ? "Il ripristino è riuscito, ma i dati visualizzati potrebbero non essere aggiornati. Riavvia PaRuX senza reimportare il backup."
                    : "Restore succeeded, but the displayed data may be stale. Restart PaRuX without re-importing the backup.")
            };
        }

        internal static BackupDialogDecision RestoreUnconfirmed(bool italian) => new(
            Title: italian ? "Ripristino non confermato" : "Restore unconfirmed",
            Body: italian
                ? "PaRuX non ha ricevuto conferma del ripristino. I dati potrebbero essere già cambiati. Non reimportare il backup prima di aver controllato i dati attuali e le copie di sicurezza."
                : "PaRuX did not receive confirmation of the restore. Your data may already have changed. Do not re-import the backup before checking the current data and safety snapshots.",
            PrimaryButtonText: "OK",
            SecondaryButtonText: null,
            IsPrimaryDestructive: false);

        internal static BackupDialogDecision PresentServerFailure(BackupRestoreServerFailureException failure, bool italian)
        {
            if (failure.ErrorEnvelope is not { } envelope) return RestoreUnconfirmed(italian);
            // Reuse the legacy Core JSON rollback grammar. An HTTP 5xx alone
            // neither proves rollback nor grants authority to resend.
            string message = "Backup import failed (500): " + envelope;
            RollbackOutcome outcome = ClassifyRollback(message, out string? archive);
            return (outcome is RollbackOutcome.Complete or RollbackOutcome.Partial or RollbackOutcome.Failed)
                && BackupImportResponsePolicy.IsCanonicalSnapshotArchiveName(archive)
                ? PresentRollbackOutcome(outcome, archive)
                : RestoreUnconfirmed(italian);
        }

        public static BackupDialogDecision ForRestoreSucceeded(BackupContents? restored = null) =>
            RestoreSucceeded(restored);

        public static BackupDialogDecision ForRestoreSucceeded(BackupImportResult? result) =>
            RestoreSucceeded(result);

        /// <summary>
        /// Outcome dialog when Core refuses restore because some live stores could not be snapshotted.
        /// Explicitly warns that the rollback copy is incomplete and restore may not be undoable.
        /// </summary>
        public static BackupDialogDecision RestoreRefusedIncompleteSnapshot(IReadOnlyList<string>? unsnapshottableStores)
        {
            string body = "These current stores could not be backed up automatically before restoring (missing or corrupt):\n\n"
                + (unsnapshottableStores != null && unsnapshottableStores.Count > 0
                    ? "  - " + string.Join("\n  - ", unsnapshottableStores)
                    : "  - unknown live stores")
                + "\n\nThe rollback copy is incomplete and the restore may not be undoable if a problem occurs. "
                + "Nothing has been changed yet. Do you want to proceed anyway?";

            return new BackupDialogDecision(
                Title: "Restore without a full safety snapshot?",
                Body: body,
                PrimaryButtonText: "Restore anyway",
                SecondaryButtonText: "Cancel",
                IsPrimaryDestructive: true);
        }

        public static BackupDialogDecision ForIncompleteRollbackSnapshot(IReadOnlyList<string>? unsnapshottableStores) =>
            RestoreRefusedIncompleteSnapshot(unsnapshottableStores);

        /// <summary>
        /// Outcome dialog when restore failed part-way and changes were rolled back automatically.
        /// Reports the safety archive name only as a file name or short label, never a full path.
        /// </summary>
        public static BackupDialogDecision RestoreFailedWithRollback(string? rollbackSnapshotPath, string? message = null)
        {
            string label = ExtractArchiveLabel(!string.IsNullOrWhiteSpace(rollbackSnapshotPath) ? rollbackSnapshotPath : message);

            string body = "The restore failed part-way through, but your data was rolled back automatically to its previous state. "
                + $"The pre-restore safety archive was kept as \"{label}\".";

            return new BackupDialogDecision(
                Title: "Restore rolled back",
                Body: body,
                PrimaryButtonText: "OK",
                SecondaryButtonText: null,
                IsPrimaryDestructive: false);
        }

        public static BackupDialogDecision ForRestoreRolledBack(string? rollbackSnapshotPath, string? message = null) =>
            RestoreFailedWithRollback(rollbackSnapshotPath, message);

        /// <summary>
        /// Outcome dialog when restore failed with no automatic rollback.
        /// </summary>
        public static BackupDialogDecision RestoreFailed(string? errorMessage = null)
        {
            string body = string.IsNullOrWhiteSpace(errorMessage)
                ? "The restore failed. Nothing was changed."
                : "Restore failed: " + errorMessage.Trim();

            return new BackupDialogDecision(
                Title: "Restore failed",
                Body: body,
                PrimaryButtonText: "OK",
                SecondaryButtonText: null,
                IsPrimaryDestructive: false);
        }

        /// <summary>
        /// Detects if an error outcome message indicates an automatic rollback took place.
        /// </summary>
        public static bool IsRollbackOutcome(string? message) =>
            ClassifyRollback(message, out _) == RollbackOutcome.Complete;

        private enum RollbackOutcome { None, Complete, Partial, Failed, Unconfirmed }

        private static RollbackOutcome ClassifyRollback(string? message, out string? archive)
        {
            archive = null;
            if (string.IsNullOrWhiteSpace(message)) return RollbackOutcome.None;

            // The import client prefixes the HTTP status to Core's JSON error body.
            if (message.StartsWith("Backup import failed (", StringComparison.Ordinal))
            {
                int separator = message.IndexOf("): ", StringComparison.Ordinal);
                if (separator < 0 || !TryReadImportError(message.AsMemory(separator + 3), out message))
                    return RollbackOutcome.Unconfirmed;
            }

            const string archiveMarker = "Pre-restore archive:";
            int marker = message!.LastIndexOf(archiveMarker, StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                string path = message[(marker + archiveMarker.Length)..].Trim();
                string label = path[(path.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
                if (label.Length is > 4 and <= 255 && !label.Any(char.IsControl)
                    && label.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    archive = label;
            }
            string outcome = (marker >= 0 ? message[..marker] : message).TrimEnd();

            if (archive is null)
                return marker >= 0 ? RollbackOutcome.Unconfirmed : RollbackOutcome.None;

            if (outcome.EndsWith("Rolled back automatically using the pre-restore snapshot.", StringComparison.Ordinal))
                return RollbackOutcome.Complete;

            const string failedStart = "AUTOMATIC ROLLBACK ALSO FAILED (";
            const string legacyFailedEnd = "). Some parts may hold restored content; restore the pre-restore archive manually.";
            const string failedEnd = "). Some parts may hold restored content; use only a known-good backup for manual recovery.";
            int failed = outcome.LastIndexOf(failedStart, StringComparison.Ordinal);
            if (failed >= 0 && (EndsWithFailure(failedEnd) || EndsWithFailure(legacyFailedEnd)))
                return RollbackOutcome.Failed;

            bool EndsWithFailure(string ending) => outcome.Length >= failed + failedStart.Length + ending.Length
                && outcome.EndsWith(ending, StringComparison.Ordinal);

            const string partialStart = "Rolled back automatically from a PARTIAL snapshot. These stores could not be snapshotted and CANNOT be rolled back: ";
            int partial = outcome.LastIndexOf(partialStart, StringComparison.Ordinal);
            if (partial >= 0 && outcome.Length > partial + partialStart.Length + 1
                && outcome.EndsWith(".", StringComparison.Ordinal))
            {
                string stores = outcome[(partial + partialStart.Length)..^1];
                if (stores.Split(", ", StringSplitOptions.None).All(IsStoreLabel))
                    return RollbackOutcome.Partial;
            }
            return RollbackOutcome.Unconfirmed;
        }

        // Core joins simple store labels and .db names. A sentence, path or multiline
        // exception detail after the marker is not a reported partial rollback.
        private static bool IsStoreLabel(string value) =>
            value.Length is > 0 and <= 128 && char.IsAsciiLetterOrDigit(value[0])
            && value.Replace(".db", "", StringComparison.Ordinal)
                .All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '(' or ')');

        private static bool TryReadImportError(ReadOnlyMemory<char> json, out string? message)
        {
            message = null;
            if (json.Length > 32_768) return false;
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
                bool sawSuccess = false, sawRestored = false;
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    // A well-formed rollback sentence is not proof when the
                    // same envelope also claims completion or restored stores.
                    if (string.Equals(property.Name, "success", StringComparison.OrdinalIgnoreCase))
                    {
                        if (sawSuccess || !property.NameEquals("success")
                            || property.Value.ValueKind != JsonValueKind.False) return false;
                        sawSuccess = true;
                        continue;
                    }
                    if (string.Equals(property.Name, "restored", StringComparison.OrdinalIgnoreCase))
                    {
                        if (sawRestored || !property.NameEquals("restored")
                            || property.Value.ValueKind != JsonValueKind.Null) return false;
                        sawRestored = true;
                        continue;
                    }
                    if (!string.Equals(property.Name, "error", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!property.NameEquals("error") || message is not null
                        || property.Value.ValueKind != JsonValueKind.String) return false;
                    message = property.Value.GetString();
                }
                return !string.IsNullOrWhiteSpace(message);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // A syntactically readable envelope can still contain an
                // undecodable JSON string. It cannot establish restore evidence.
                message = null;
                return false;
            }
        }

        /// <summary>
        /// Maps a restore failure to its reported rollback state without treating an archive name as proof.
        /// </summary>
        public static BackupDialogDecision ForRestoreFailure(string? errorMessage)
        {
            RollbackOutcome outcome = ClassifyRollback(errorMessage, out string? archive);
            return outcome == RollbackOutcome.None ? RestoreFailed(errorMessage) : PresentRollbackOutcome(outcome, archive);
        }

        private static BackupDialogDecision PresentRollbackOutcome(RollbackOutcome outcome, string? archive)
        {
            if (outcome == RollbackOutcome.Complete) return RestoreFailedWithRollback(archive);

            BackupDialogDecision decision = outcome switch
            {
                RollbackOutcome.Partial => RestoreFailed("Automatic rollback was partial. Stores missing from the safety snapshot could not be rolled back."),
                RollbackOutcome.Failed => RestoreFailed("Automatic rollback also failed. Some data may still contain restored changes. Use only a known-good backup for manual recovery."),
                _ => RestoreFailed("Automatic rollback was not confirmed. The archive reference alone does not confirm that your data was reverted.")
            };
            return string.IsNullOrWhiteSpace(archive) ? decision : decision with
            {
                Body = decision.Body + $" Reported pre-restore archive: \"{archive}\"."
            };
        }

        /// <summary>
        /// Outcome dialog when safety snapshot archives are successfully cleared.
        /// </summary>
        public static BackupDialogDecision SafetySnapshotDeletionSucceeded(int removedCount)
        {
            string body = removedCount == 1
                ? "Deleted 1 safety snapshot."
                : $"Deleted {removedCount} safety snapshots.";

            return new BackupDialogDecision(
                Title: "Safety snapshots deleted",
                Body: body,
                PrimaryButtonText: "OK",
                SecondaryButtonText: null,
                IsPrimaryDestructive: false);
        }

        public static BackupDialogDecision ClearSafetySnapshotsSucceeded(int count) =>
            SafetySnapshotDeletionSucceeded(count);

        public static BackupDialogDecision ForSafetySnapshotDeletionSucceeded(int count) =>
            SafetySnapshotDeletionSucceeded(count);

        /// <summary>
        /// Outcome dialog when safety snapshot deletion encounters an error.
        /// </summary>
        public static BackupDialogDecision SafetySnapshotDeletionFailed(string? errorMessage)
        {
            string body = string.IsNullOrWhiteSpace(errorMessage)
                ? "Could not delete safety snapshots due to an unexpected error."
                : "Could not delete safety snapshots: " + errorMessage.Trim();

            return new BackupDialogDecision(
                Title: "Could not delete safety snapshots",
                Body: body,
                PrimaryButtonText: "OK",
                SecondaryButtonText: null,
                IsPrimaryDestructive: false);
        }

        internal static BackupDialogDecision SafetySnapshotDeletionUnconfirmed() => new(
            Title: "Safety snapshot deletion unconfirmed",
            Body: "PaRuX did not receive confirmation. Some safety snapshots may already be gone. Check the backups folder before trying again.",
            PrimaryButtonText: "OK",
            SecondaryButtonText: null,
            IsPrimaryDestructive: false);

        public static BackupDialogDecision ClearSafetySnapshotsFailed(string? errorMessage) =>
            SafetySnapshotDeletionFailed(errorMessage);

        public static BackupDialogDecision ClearSafetySnapshotsFailed(Exception? ex) =>
            SafetySnapshotDeletionFailed(ex?.Message);

        public static BackupDialogDecision ForSafetySnapshotDeletionFailed(string? errorMessage) =>
            SafetySnapshotDeletionFailed(errorMessage);

        /// <summary>
        /// Extracts only the file name or trailing short folder label from a path or message,
        /// ensuring full absolute paths are never surfaced.
        /// </summary>
        public static string ExtractArchiveLabel(string? rawPathOrMessage)
        {
            if (string.IsNullOrWhiteSpace(rawPathOrMessage))
            {
                return "safety-snapshot.zip";
            }

            string candidate = rawPathOrMessage.Trim();

            const string archiveMarker = "Pre-restore archive:";
            int markerIndex = candidate.IndexOf(archiveMarker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex >= 0)
            {
                candidate = candidate.Substring(markerIndex + archiveMarker.Length).Trim();
            }

            // A path may legitimately contain spaces (C:\Users\Jane Doe\...). When the text is, or ends in, a
            // path to a .zip, keep it whole: tokenizing on spaces would surface a directory fragment as the label.
            int zipEnd = candidate.IndexOf(".zip", StringComparison.OrdinalIgnoreCase);
            int firstSeparator = candidate.IndexOfAny(new[] { '/', '\\' });
            if (zipEnd >= 0 && firstSeparator >= 0 && firstSeparator < zipEnd
                && (markerIndex >= 0 || candidate.TrimEnd().EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            {
                string head = candidate.Substring(0, zipEnd + 4);
                int cut = head.LastIndexOfAny(new[] { '/', '\\' });
                string fileName = cut >= 0 ? head.Substring(cut + 1) : head;
                if (!string.IsNullOrWhiteSpace(fileName)) return fileName.Trim('"', '\'');
            }

            if (candidate.Contains(' ') || candidate.Contains('\t') || candidate.Contains('\n'))
            {
                string[] parts = candidate.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                string? pathToken = null;
                foreach (string part in parts)
                {
                    if (part.Contains('\\') || part.Contains('/') || part.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        pathToken = part;
                        break;
                    }
                }
                candidate = pathToken ?? parts[0];
            }

            candidate = candidate.Trim().TrimEnd('.', ';', ',', ':', '"', '\'');
            candidate = candidate.TrimEnd('/', '\\');

            int lastSeparator = candidate.LastIndexOfAny(new[] { '/', '\\' });
            string label = lastSeparator >= 0 ? candidate.Substring(lastSeparator + 1) : candidate;
            label = label.Trim('"', '\'');

            return string.IsNullOrWhiteSpace(label) ? "safety-snapshot.zip" : label;
        }
    }
}
