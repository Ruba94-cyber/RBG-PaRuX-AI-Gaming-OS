using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The synthetic Excel/Word/PowerPoint/e-mail/PDF files written by tests/corporate/make-office-samples.py. Every fact the Corporate
/// acceptance run asks about must already be present in the extracted text, otherwise no question could ever be answered.
/// Skipped when the sample folder (PARUX_OFFICE_SAMPLES) has not been configured.
/// </summary>
public sealed class OfficeSamplesExtractionTests
{
    private const string CorpusVariable = "PARUX_OFFICE_SAMPLES";

    private static string Text(string file)
    {
        string path = ConfiguredCorpusFixture.RequiredFile(CorpusVariable, "docs", file);
        ExtractedDocument d = ConfiguredCorpusFixture.Extract(path);
        Assert.True(d.Tier is DocumentTier.Structured or DocumentTier.Text, file + " -> " + d.Tier);
        ConfiguredCorpusFixture.WriteOptionalProbe("office_" + file + ".index.txt",
            () => $"extractor: {d.Extractor}; segments: {d.Segments.Count}\n\n" +
            string.Join("\n-----\n", d.Segments.Select(s => "[" + s.Position.Describe() + "]\n" + s.Text)));
        return d.FullText;
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Excel_rows_sheets_and_values_are_extracted()
    {
        string t = Text("Ordini_2026.xlsx");
        Assert.Contains("Rossi Meccanica", t); Assert.Contains("4471", t); Assert.Contains("12480", t); Assert.Contains("2026-12-15", t);
        Assert.Contains("In ritardo", t); Assert.Contains("Soglia sconto", t); Assert.Contains("7,5%", t);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void Word_clauses_and_tables_are_extracted()
    {
        string t = Text("Contratto_Fornitura.docx");
        Assert.Contains("36 mesi", t); Assert.Contains("2,5%", t); Assert.Contains("massimo del 10%", t);
        Assert.Contains("Foro di Torino", t); Assert.Contains("ZX-200", t); Assert.Contains("38,90", t);
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void PowerPoint_slides_and_speaker_notes_are_extracted()
    {
        string t = Text("Piano_Progetto.pptx");
        Assert.Contains("Progetto Aquila", t); Assert.Contains("30 giugno 2027", t);
        Assert.Contains("450.000", t);                       // only present in the speaker notes
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void An_email_and_the_text_of_its_attachment_are_extracted()
    {
        string t = Text("Verbale_Riunione.eml");
        Assert.Contains("Laura Bianchi", t); Assert.Contains("Marco Verdi", t); Assert.Contains("20 dicembre 2026", t);
        Assert.Contains("25 Nm", t);                          // only present inside the attached workbook
    }

    [ConfiguredCorpusTheory(CorpusVariable)]
    [InlineData("Wartungsanleitung_Pumpe.docx", "52 Nm", "500 Betriebsstunden", "Überdruck im Hydraulikkreis", "Druckbegrenzungsventil")]
    [InlineData("Contrat_Maintenance.pdf", "24 mois", "1,5 %", "12 %", "Lyon")]
    [InlineData("Inventario_Almacen.xlsx", "BR-4412", "380", "Pasillo C-7", "Rodamiento 6205")]
    [InlineData("Firmware_3_2_Release_Notes.docx", "bus-off", "bootloader version required", "2.1", "KI-77")]
    public void Documents_in_other_languages_expose_every_fact_the_acceptance_run_asks_about(string file, string a, string b, string c, string d)
    {
        string t = Text(file);
        foreach (string fact in new[] { a, b, c, d }) Assert.Contains(fact, t);
    }

    /// <summary>Optional developer tool to export passages for offline retrieval evaluation.</summary>
    private sealed class CorpusDumpFactAttribute : FactAttribute
    {
        public CorpusDumpFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("PARUX_DUMP_FOLDERS") is null &&
                Environment.GetEnvironmentVariable("PARUX_DUMP_FILE") is null)
                Skip = "The developer corpus dump requires explicit PARUX_DUMP_FOLDERS and PARUX_DUMP_FILE settings.";
        }
    }

    [CorpusDumpFact]
    public void Dump_passages_for_offline_retrieval_evaluation()
    {
        string? folders = Environment.GetEnvironmentVariable("PARUX_DUMP_FOLDERS");
        string? file = Environment.GetEnvironmentVariable("PARUX_DUMP_FILE");
        Assert.False(string.IsNullOrWhiteSpace(folders) || string.IsNullOrWhiteSpace(file),
            "Set both PARUX_DUMP_FOLDERS and PARUX_DUMP_FILE for the developer corpus dump.");
        string[] sources = folders!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.NotEmpty(sources);
        var rows = new List<object>();
        try
        {
            foreach (string source in sources)
            {
                bool isDirectory = Directory.Exists(source);
                Assert.True(isDirectory || File.Exists(source), "A configured corpus dump source does not exist or is inaccessible.");
                IEnumerable<string> paths = isDirectory
                    ? Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories) : new[] { source };
                foreach (string p in paths)
                {
                    ExtractedDocument d = ConfiguredCorpusFixture.Extract(p);
                    foreach (DocumentSegment s in d.Segments)
                        for (int i = 0; i < s.Text.Length; i += 900)
                            rows.Add(new { file = Path.GetFileName(p), pos = s.Position.Describe(),
                                text = s.Text.Substring(i, Math.Min(900, s.Text.Length - i)) });
                }
            }
            Assert.NotEmpty(rows);
            File.WriteAllText(file!, System.Text.Json.JsonSerializer.Serialize(rows));
        }
        catch (Exception ex) when (ConfiguredCorpusFixture.IsInputFailure(ex))
        { throw new InvalidOperationException("The developer corpus dump could not read its inputs or write its output."); }
    }

    [ConfiguredCorpusFact(CorpusVariable)]
    public void PDF_pages_are_extracted()
    {
        string t = Text("Manuale_Tecnico.pdf");
        Assert.Contains("E-417", t); Assert.Contains("sovratemperatura", t); Assert.Contains("1,8 bar", t);
    }
}
