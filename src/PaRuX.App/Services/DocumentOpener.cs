using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Win32;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// Opens a search result's original file at the best position the installed software supports (PDF page via Acrobat, SumatraPDF or
    /// Edge; Excel sheet and range and PowerPoint slide through their COM automation, opened read-only), otherwise just the file.
    /// The returned text says exactly what happened; documents are never modified.
    /// </summary>
    public static class DocumentOpener
    {
        public static async Task<string> OpenAsync(string path, int? page, string? sheet, string? cellRange, int? slide, string? heading)
        {
            if (CorporateMode.IsActive)
                return "Corporate requires a reviewed original-file handoff.";
            if (!File.Exists(path)) return "The file is no longer there: " + Path.GetFileName(path);
            OpenPlan plan = DocumentOpenPlanner.Plan(path, page, sheet, cellRange, slide, heading, FindExecutable,
                ComClassRegistered("Excel.Application"), ComClassRegistered("PowerPoint.Application"));
            return await DocumentOpenPlanner.OpenPlannedAsync(plan, DocumentOpenPlanner.Describe(page, sheet, cellRange, slide, heading),
                RunPositionedAsync, () => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }))
                .ConfigureAwait(false);
        }

        internal static Task<string> OpenVerifiedPositionAsync(string path, int? page, string? sheet, string? cellRange,
            int? slide, string? heading, Func<bool> current, bool italian)
        {
            bool CanDispatch() => current() && !CorporateMode.IsActive;
            string where = DocumentOpenPlanner.Describe(page, sheet, cellRange, slide, heading);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            OpenPlan plan = CanDispatch() && (extension is ".pdf" or ".xlsx" or ".pptx")
                ? DocumentOpenPlanner.Plan(path, page, sheet, cellRange, slide, heading, FindExecutable,
                    ComClassRegistered("Excel.Application"), ComClassRegistered("PowerPoint.Application"))
                : new(OpenStrategy.Shell, path, null, Array.Empty<string>(), false, string.Empty);
            return DocumentOpenPlanner.OpenVerifiedPositionAsync(plan, where, CanDispatch, RunPositionedAsync, italian);
        }

        private static async Task<int> RunPositionedAsync(OpenPlan plan)
        {
            switch (plan.Strategy)
            {
                case OpenStrategy.ExcelCom:
                    return await RunScriptAsync(DocumentOpenPlanner.ExcelScript, plan.Arguments).ConfigureAwait(false);
                case OpenStrategy.PowerPointCom:
                    return await RunScriptAsync(DocumentOpenPlanner.PowerPointScript, plan.Arguments).ConfigureAwait(false);
                default:
                    var psi = new ProcessStartInfo(plan.Executable!) { UseShellExecute = false };
                    foreach (string a in plan.Arguments) psi.ArgumentList.Add(a);
                    Process.Start(psi);
                    return 0; // Launch request only; these viewers do not provide a navigation receipt.
            }
        }

        internal static CorporateDocumentHandoff.Review? ReviewCorporateOriginal(string path) =>
            CorporateDocumentHandoff.Observe(path, root => new DriveInfo(root).DriveType, File.GetAttributes, file =>
            {
                var info = new FileInfo(file);
                return new CorporateDocumentHandoff.FileStamp(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks);
            });

        internal static string OpenReviewedCorporateOriginal(CorporateDocumentHandoff.Review approved, bool italian)
        {
            if (ReviewCorporateOriginal(approved.Path) != approved)
                return italian ? "Il file originale non è più verificabile. Nessuna apertura è stata richiesta."
                    : "The original can no longer be checked. No open was requested.";

            // The Windows file association receives an explicit handoff. No
            // positioning script, browser command, or offline assurance.
            try
            {
                using Process? opened = Process.Start(new ProcessStartInfo(approved.Path) { UseShellExecute = true });
                return italian ? "Richiesta di apertura inviata a Windows. PaRuX non controlla l'app esterna."
                    : "The open request was handed to Windows. PaRuX does not control the external app.";
            }
            catch (Exception)
            {
                return italian ? "Impossibile richiedere l'apertura del file originale." : "Could not request opening the original.";
            }
        }

        private static async Task<int> RunScriptAsync(string script, System.Collections.Generic.IReadOnlyList<string> args)
        {
            string dir = Path.Combine(Path.GetTempPath(), "parux-open");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "open-" + Math.Abs(script.GetHashCode()) + ".ps1");
            File.WriteAllText(file, script);
            var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true };
            foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file }) psi.ArgumentList.Add(a);
            foreach (string a in args) psi.ArgumentList.Add(a);
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell did not start.");
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode;
        }

        private static bool ComClassRegistered(string progId)
        {
            try { using RegistryKey? key = Registry.ClassesRoot.OpenSubKey(progId + "\\CLSID"); return key != null; }
            catch (Exception) { return false; }
        }

        private static string? FindExecutable(string exe)
        {
            try
            {
                using RegistryKey? app = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe)
                    ?? Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
                if (app?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
            }
            catch (Exception) { /* fall through to the fixed locations */ }
            foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (string rel in exe switch
                {
                    "msedge.exe" => new[] { @"Microsoft\Edge\Application\msedge.exe" },
                    "SumatraPDF.exe" => new[] { @"SumatraPDF\SumatraPDF.exe" },
                    "Acrobat.exe" => new[] { @"Adobe\Acrobat DC\Acrobat\Acrobat.exe" },
                    "AcroRd32.exe" => new[] { @"Adobe\Acrobat Reader DC\Reader\AcroRd32.exe" },
                    _ => Array.Empty<string>()
                })
                {
                    string full = Path.Combine(root, rel);
                    if (File.Exists(full)) return full;
                }
            }
            return null;
        }
    }
}
