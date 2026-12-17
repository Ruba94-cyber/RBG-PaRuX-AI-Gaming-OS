using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace PaRuX.Services
{
    public enum OpenStrategy { Shell, PdfAcrobat, PdfSumatra, PdfEdge, ExcelCom, PowerPointCom }

    /// <summary>
    /// An open plan, not an execution receipt. <see cref="Positioned"/> means the chosen mechanism accepts a starting position;
    /// otherwise the file is simply opened and <see cref="Message"/> tells the person where to look. No UI types here
    /// so the decision is unit-tested.
    /// </summary>
    public sealed record OpenPlan(OpenStrategy Strategy, string FilePath, string? Executable, IReadOnlyList<string> Arguments, bool Positioned, string Message);

    public static class DocumentOpenPlanner
    {
        /// <param name="findExecutable">Resolves a viewer executable name (for example "SumatraPDF.exe") to a full path, or null.</param>
        public static OpenPlan Plan(string path, int? page, string? sheet, string? cellRange, int? slide, string? heading,
            Func<string, string?> findExecutable, bool excelAvailable, bool powerPointAvailable)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string where = Describe(page, sheet, cellRange, slide, heading);

            if (ext == ".pdf" && page.HasValue)
            {
                string? acrobat = findExecutable("Acrobat.exe") ?? findExecutable("AcroRd32.exe");
                if (acrobat != null)
                    return new(OpenStrategy.PdfAcrobat, path, acrobat, new[] { "/A", "page=" + page.Value, path }, true, "Asked Acrobat to open at page " + page.Value + ".");
                string? sumatra = findExecutable("SumatraPDF.exe");
                if (sumatra != null)
                    return new(OpenStrategy.PdfSumatra, path, sumatra, new[] { "-page", page.Value.ToString(), path }, true, "Asked SumatraPDF to open at page " + page.Value + ".");
                string? edge = findExecutable("msedge.exe");
                if (edge != null)
                    return new(OpenStrategy.PdfEdge, path, edge, new[] { new Uri(path).AbsoluteUri + "#page=" + page.Value }, true, "Asked Microsoft Edge to open at page " + page.Value + ".");
            }
            if (ext is ".xlsx" or ".xlsm" or ".xls" or ".xlsb" && sheet != null && excelAvailable)
                return new(OpenStrategy.ExcelCom, path, null, new[] { path, sheet, cellRange ?? string.Empty }, true,
                    "Opened read-only in Excel at " + where + ".");
            if (ext is ".pptx" or ".ppt" or ".pptm" && slide.HasValue && powerPointAvailable)
                return new(OpenStrategy.PowerPointCom, path, null, new[] { path, slide.Value.ToString() }, true,
                    "Opened read-only in PowerPoint at slide " + slide.Value + ".");

            string note = where.Length == 0
                ? "Opened the file."
                : "Opened the file. This format or viewer cannot jump to the position automatically; look for: " + where + ".";
            return new(OpenStrategy.Shell, path, null, Array.Empty<string>(), false, note);
        }

        public static string Describe(int? page, string? sheet, string? cellRange, int? slide, string? heading)
        {
            var parts = new List<string>();
            if (page.HasValue) parts.Add("page " + page.Value);
            if (sheet != null) parts.Add(cellRange != null ? sheet + "!" + cellRange : sheet);
            if (slide.HasValue) parts.Add("slide " + slide.Value);
            if (!string.IsNullOrWhiteSpace(heading)) parts.Add("section \"" + heading + "\"");
            return string.Join(", ", parts);
        }

        // COM can complete the read-only open but reject the navigation. Do not retry
        // through a shell that could open the same document again in editable mode.
        internal static async Task<string> OpenPlannedAsync(OpenPlan plan, string where,
            Func<OpenPlan, Task<int>> startPositioned, Action startShell)
        {
            try
            {
                if (plan.Strategy == OpenStrategy.Shell)
                    startShell();
                else
                {
                    int exitCode = await startPositioned(plan).ConfigureAwait(false);
                    if (exitCode == OpenedWithoutPositionExitCode
                        && plan.Strategy is OpenStrategy.ExcelCom or OpenStrategy.PowerPointCom)
                        return "Opened read-only, but could not jump to the citation. Look for: " + where + ".";
                    if (exitCode != 0) throw new InvalidOperationException("The document opener failed.");
                }
                return plan.Message;
            }
            catch (Exception ex) when (plan.Strategy != OpenStrategy.Shell)
            {
                // The positioned mechanism failed: fall back to the plain open and say so.
                try { startShell(); }
                catch (Exception inner) { return "Could not open the file: " + inner.Message; }
                return "Opened the file; jumping to the position did not work (" + ex.GetType().Name + "). Look for: "
                    + where + ".";
            }
            catch (Exception ex) { return "Could not open the file: " + ex.Message; }
        }

        // Verified citations have no shell port. Neither an unsupported viewer nor an
        // ambiguous failure after dispatch can authorize opening the file a second time.
        internal static async Task<string> OpenVerifiedPositionAsync(OpenPlan plan, string where,
            Func<bool> current, Func<OpenPlan, Task<int>> startPositioned, bool italian)
        {
            string NoPositionedRequest() => italian
                ? "Non è stata inviata alcuna richiesta di apertura al riferimento. Per aprire il file attuale serve una conferma separata."
                : "No positioned open was requested. Opening the current file requires separate confirmation.";
            if (!current() || !plan.Positioned || plan.Strategy == OpenStrategy.Shell) return NoPositionedRequest();
            try
            {
                int exitCode = await startPositioned(plan).ConfigureAwait(false);
                if (exitCode == 0) return plan.Message;
                if (exitCode == OpenedWithoutPositionExitCode
                    && plan.Strategy is OpenStrategy.ExcelCom or OpenStrategy.PowerPointCom)
                    return italian ? "Aperto in sola lettura, senza saltare al riferimento. Cerca: " + where + "."
                        : "Opened read-only, but could not jump to the citation. Look for: " + where + ".";
            }
            catch (Exception) { /* The external app may already have opened the document. */ }
            return italian
                ? "L’apertura o il salto al riferimento non sono confermati. L’app esterna potrebbe avere già aperto il file. Non è stata inviata una seconda richiesta. Cerca: " + where + "."
                : "Opening or jumping to the citation could not be confirmed. The external app may already have opened the file. No second open was requested. Look for: " + where + ".";
        }

        // The script emits this only after a read-only document open succeeds and navigation fails.
        internal const int OpenedWithoutPositionExitCode = 10;
        private const string NavigationDidNotComplete = "catch { exit 10 }\nexit 0\n";

        /// <summary>PowerShell scripts for the COM strategies. Values arrive as parameters, never spliced into the text.</summary>
        public const string ExcelScript = "param($Path,$Sheet,$Cell)\n$ErrorActionPreference='Stop'\n$xl=New-Object -ComObject Excel.Application\n$xl.Visible=$true\n"
            + "$wb=$xl.Workbooks.Open($Path,0,$true)\nif($null -eq $wb){throw 'Workbook did not open.'}\ntry{$ws=$wb.Worksheets.Item($Sheet);$ws.Activate();if($Cell){$null=$ws.Range($Cell).Select()}}"
            + NavigationDidNotComplete;
        public const string PowerPointScript = "param($Path,$Slide)\n$ErrorActionPreference='Stop'\n$pp=New-Object -ComObject PowerPoint.Application\n"
            + "$pres=$pp.Presentations.Open($Path,-1,0,-1)\nif($null -eq $pres){throw 'Presentation did not open.'}\ntry{$null=$pres.Windows.Item(1).View.GotoSlide([int]$Slide)}"
            + NavigationDidNotComplete;
    }
}
