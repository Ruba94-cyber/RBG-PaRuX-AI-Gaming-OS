using System.Globalization;

namespace PaRuX.Contracts;

/// <summary>
/// Wording and form rules for the save-restore confirmation and the per-game launch helpers. Pure, so the exact claims the UI
/// makes ("nothing is deleted", "a backup of the current files is made first") sit next to tests instead of inside XAML code.
/// </summary>
public static class GameSaveHookPresenter
{
    public const int PreviewNames = 8;

    /// <summary>Admit one complete local preview before displaying match or write counts. This does not authorize a restore.</summary>
    public static GameSaveRestorePlanDto? CaptureRestoreReview(GameSaveRestorePlanDto plan, string expectedId)
    {
        // Bounds mirror the local GameSaveBackupService manifest.
        const int maximumItems = 512;
        const int maximumNameLength = 512;
        long remainingBytes = 512L * 1024 * 1024;
        if (!plan.Ok || string.IsNullOrEmpty(expectedId) || !string.Equals(plan.Id, expectedId, StringComparison.Ordinal)
            || plan.ReviewedFingerprint is not { Length: 64 } fingerprint
            || fingerprint.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            || plan.Items is not { Count: > 0 and <= maximumItems } items) return null;

        var rows = new GameSaveRestoreItemDto[items.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Length; i++)
        {
            if (items[i] is not { Bytes: >= 0 } item || item.Bytes > remainingBytes
                || item.Action is not ("create" or "overwrite" or "unchanged")
                || item.Name is not { Length: > 0 and <= maximumNameLength } name
                || name.Contains('\\') || name.Contains(':')
                || name.Any(ch => char.IsControl(ch) || ch is '\u2028' or '\u2029'
                    || char.GetUnicodeCategory(ch) == UnicodeCategory.Format)
                || name.Split('/').Any(part => part.Length == 0 || part is "." or "..")
                || !seen.Add(name)) return null;
            rows[i] = item;
            remainingBytes -= item.Bytes;
        }
        // Freeze what will be counted and displayed separately from the reply object.
        return plan with { Items = Array.AsReadOnly(rows) };
    }

    /// <summary>Counts by action plus a short list of the first affected file names. Names are file names inside the target only.</summary>
    public static (int Create, int Overwrite, int Unchanged, IReadOnlyList<string> Preview) Summarize(GameSaveRestorePlanDto plan)
    {
        int create = plan.Items.Count(i => i.Action == "create");
        int overwrite = plan.Items.Count(i => i.Action == "overwrite");
        int unchanged = plan.Items.Count(i => i.Action == "unchanged");
        var preview = plan.Items.Where(i => i.Action is "create" or "overwrite").Take(PreviewNames)
            .Select(i => (i.Action == "overwrite" ? "~ " : "+ ") + i.Name).ToList();
        return (create, overwrite, unchanged, preview);
    }

    /// <summary>Body of the confirmation dialog. Only called for a plan the Core accepted (<see cref="GameSaveRestorePlanDto.Ok"/>).</summary>
    public static string ConfirmationText(GameSaveRestorePlanDto plan, bool italian)
    {
        var (create, overwrite, unchanged, preview) = Summarize(plan);
        string counts = italian
            ? $"{create} file nuovi, {overwrite} sostituiti, {unchanged} già identici."
            : $"{create} new files, {overwrite} replaced, {unchanged} already identical.";
        string safety = italian
            ? "Prima di scrivere, PaRuX salva automaticamente una copia dei file attuali nella cartella di destinazione. I file che non sono nel backup non vengono mai eliminati. Dopo il ripristino ogni file viene ricontrollato con SHA-256."
            : "Before writing, PaRuX automatically saves a copy of the files currently in the target folder. Files that are not in the backup are never deleted. After the restore every file is checked again with SHA-256.";
        string list = preview.Count == 0 ? string.Empty : "\n\n" + string.Join("\n", preview) + (create + overwrite > preview.Count ? "\n…" : string.Empty);
        return counts + "\n\n" + safety + list;
    }

    public static string RestoreOutcome(GameSaveRestoreResultDto result, bool italian)
    {
        string backupAvailable = italian
            ? " La copia preventiva è disponibile tra i backup."
            : " The pre-restore backup is available among your backups.";
        if (!result.Success)
        {
            string failure = (italian ? "Ripristino non riuscito: " : "Restore failed: ") + result.Message;
            string detail = result.FilesWritten switch
            {
                > 1 => italian ? $" Scritti {result.FilesWritten} file prima dell'interruzione."
                               : $" {result.FilesWritten} files were written before the restore stopped.",
                1 => italian ? " Scritto 1 file prima dell'interruzione."
                             : " 1 file was written before the restore stopped.",
                0 => italian ? " Nessun file di salvataggio è stato scritto."
                             : " No save files were written.",
                _ => string.Empty,
            };
            string review = result.FilesWritten != 0
                ? italian ? " Controlla la cartella di destinazione prima di riprovare."
                          : " Check the target folder before trying again."
                : string.Empty;
            return failure + detail + (result.PreRestoreBackupId is not null ? backupAvailable : string.Empty) + review;
        }
        if (result.FilesWritten == 0)
            return italian ? "Nessun file di salvataggio è stato scritto: la cartella coincide già con il backup."
                           : "No save files were written: the folder already matched the backup.";
        string safety = result.PreRestoreBackupId is null
            ? italian ? "Non è stata necessaria una copia preventiva." : "No pre-restore copy was needed."
            : italian ? "Copia dei file precedenti salvata tra i backup." : "A copy of the previous files was saved among the backups.";
        return (italian ? $"Ripristinati {result.FilesWritten} file e verificati. " : $"Restored {result.FilesWritten} files and verified them. ") + safety;
    }

    /// <summary>Without a Core receipt an admitted restore must not be reported as stopped or rolled back.</summary>
    public static string RestoreUnconfirmedOutcome(bool requestStarted, bool italian)
    {
        if (!requestStarted)
            return italian ? "Il ripristino non è stato richiesto. Nessun file di salvataggio è stato scritto."
                           : "Restore was not requested. No save files were written.";
        return italian
            ? "Esito del ripristino non confermato. Controlla la cartella di destinazione e l'eventuale copia preventiva prima di riprovare."
            : "Restore outcome unconfirmed. Check the target folder and any pre-restore backup before trying again.";
    }

    /// <summary>The label a per-game backup carries, so one game's list shows only its own copies.</summary>
    public static string BackupLabel(string gameName)
    {
        string clean = new string((gameName ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) clean = "Game";
        return clean.Length > 100 ? clean[..100] : clean;
    }

    public static bool BelongsToGame(GameSaveBackupDto backup, string gameName) =>
        string.Equals(backup.Label, BackupLabel(gameName), StringComparison.CurrentCultureIgnoreCase);

    /// <summary>
    /// Builds one hook phase from the form. Empty path = phase unset (null, no error). Returns an error text, or null when valid.
    /// The Core validates the executable again (existence, link/network/safety policy); this only rejects what can be told from the form.
    /// </summary>
    public static (GameHookSpec? Spec, string? Error) ParseHookForm(string? path, string? arguments, string? timeoutText, bool italian)
    {
        string p = (path ?? string.Empty).Trim().Trim('"');
        if (p.Length == 0) return (null, null);
        if (!p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return (null, italian ? "Un helper deve essere un file .exe (niente script o collegamenti)." : "A helper must be an .exe file (no scripts or shortcuts).");
        string args = arguments ?? string.Empty;
        if (args.Length > 1024 || args.Any(char.IsControl))
            return (null, italian ? "Gli argomenti possono avere al massimo 1024 caratteri, senza caratteri di controllo." : "Arguments can have at most 1024 characters, without control characters.");
        int timeout = 15;
        if (!string.IsNullOrWhiteSpace(timeoutText) && !int.TryParse(timeoutText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out timeout))
            return (null, italian ? "Il timeout deve essere un numero di secondi da 1 a 60." : "The timeout must be a number of seconds from 1 to 60.");
        if (timeout is < 1 or > 60)
            return (null, italian ? "Il timeout deve essere da 1 a 60 secondi." : "The timeout must be 1 to 60 seconds.");
        return (new GameHookSpec(p, args, timeout), null);
    }

    public static string HookConfirmationText(GameHooksDto hooks, bool italian)
    {
        var lines = new List<string>();
        if (hooks.Pre is { } pre)
            lines.Add((italian ? "Prima dell'avvio: " : "Before launch: ") + pre.Path + (pre.Arguments.Length > 0 ? " " + pre.Arguments : "") + $" ({pre.TimeoutSeconds} s)");
        if (hooks.Post is { } post)
            lines.Add((italian ? "Dopo la chiusura: " : "After the game closes: ") + post.Path + (post.Arguments.Length > 0 ? " " + post.Arguments : "") + $" ({post.TimeoutSeconds} s)");
        string rule = italian
            ? "Il programma gira con i tuoi permessi normali (mai come amministratore), viene interrotto allo scadere del timeout e non parte mai mentre è attiva la modalità Gaming. Un errore dell'helper non blocca l'avvio del gioco."
            : "The program runs with your normal rights (never as administrator), is stopped when the timeout ends, and never starts while Gaming is active. A helper failure never blocks the game from launching.";
        return string.Join("\n", lines) + "\n\n" + rule;
    }
}
