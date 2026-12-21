using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ProjectPinnedDocumentIdentityTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-pin-identity-");
    private string Database => Path.Combine(_root.FullName, "knowledge.db");

    [Theory]
    [InlineData("Notes.md", "notes.md")]
    [InlineData("Résumé.md", "RÉSUMÉ.md")]
    public void Same_source_names_are_never_resolved_by_recency_or_insert_order(string name, string variant)
    {
        using var index = Open();
        Seed("source-a", "one/" + name, name, "FIRST PRIVATE FIXTURE");
        Seed("source-a", "two/" + variant, variant, "SECOND PRIVATE FIXTURE");
        int opens = 0;
        index.ConfigureConnectionForTests = _ => opens++;

        var result = Compose(index, name, "source-a");
        Assert.Empty(result.PinnedText);
        var pin = Assert.Single(result.Preview.Pins);
        Assert.False(pin.Included);
        Assert.Equal("ambiguous_name", pin.Problem);
        Assert.Equal(0, result.Preview.PinUsedTokens);
        Assert.Equal(1, opens); // Ambiguity must not open the passage reader.
        Assert.Contains("more than one indexed document", result.Preview.PinWarning);
        Assert.DoesNotContain("FIRST PRIVATE", result.Preview.PinWarning);
        Assert.DoesNotContain("SECOND PRIVATE", result.Preview.PinWarning);
        Assert.DoesNotContain("one/", result.Preview.PinWarning);
    }

    [Theory]
    [InlineData("Résumé.md", "RÉSUMÉ.md")]
    [InlineData("Notes.md", "NOTES.md")]
    public void The_unique_exact_pin_keeps_existing_content_even_with_other_scopes_and_partial_names(
        string name, string variant)
    {
        using var index = Open();
        Seed("source-a", "matched/" + variant, variant, "Expected exact local content.");
        Seed("source-a", "partial/" + name + ".backup", name + ".backup", "Partial name, not the pin.");
        Seed("source-b", "neighbor/" + name, name, "Same name in another scope.");
        Seed("Source-a", "different-token/" + name, name, "Case-distinct source token.");

        var result = Compose(index, name, "source-a");
        Assert.True(Assert.Single(result.Preview.Pins).Included);
        Assert.Null(result.Preview.PinWarning);
        Assert.Contains("Expected exact local content.", result.PinnedText);
        Assert.DoesNotContain("Partial name", result.PinnedText);
        Assert.DoesNotContain("another scope", result.PinnedText);
        Assert.DoesNotContain("Case-distinct", result.PinnedText);
        Assert.DoesNotContain("matched/", result.PinnedText);
    }

    [Fact]
    public void A_partial_name_is_not_a_substitute_for_a_missing_pin()
    {
        using var index = Open();
        Seed("source-a", "partial/notes.md.backup", "notes.md.backup", "Not the missing pin.");
        var result = Compose(index, "notes.md", "source-a");
        Assert.Empty(result.PinnedText);
        Assert.Equal("not_found", Assert.Single(result.Preview.Pins).Problem);
    }

    [Fact]
    public void A_same_name_withheld_index_row_cannot_redirect_a_saved_pin()
    {
        using var index = Open();
        Seed("source-a", "prior/notes.md", "notes.md", "Withheld old text", "archive");
        Seed("source-a", "other/notes.md", "notes.md", "Another eligible file");
        var result = Compose(index, "notes.md", "source-a");
        Assert.Empty(result.PinnedText);
        Assert.Equal("ambiguous_name", Assert.Single(result.Preview.Pins).Problem);
    }

    [Fact]
    public void Ambiguous_legacy_pin_warns_in_italian_without_using_content_or_budget()
    {
        using var index = Open();
        Seed("source-a", "one/notes.md", "notes.md", "First");
        Seed("source-a", "two/notes.md", "notes.md", "Second");
        var candidate = KnowledgePinnedDocumentSource.Resolve(index, new() { Name = "notes.md", SourceId = "source-a" }, _ => true);
        var plan = DocumentPinPolicy.Plan([candidate], 1000, text => text.Length);
        Assert.Equal(0, plan.UsedTokens);
        Assert.Null(candidate.Text);
        Assert.Contains("più documenti indicizzati", DocumentPinPolicy.FormatWarning(plan, true));
    }

    [Theory]
    [InlineData("en", "previous indexed version")]
    [InlineData("it", "versione indicizzata precedente")]
    public void Retained_text_never_enters_workspace_context_and_the_preview_explains_the_rescan(string language, string note)
    {
        const string sentinel = "Obsolete fixture warranty is 7 months.";
        using var index = Open();
        Seed("source-a", "prior/spec.md", "spec.md", sentinel, previous: true);
        Seed("source-b", "neighbor/spec.md", "spec.md", "Other scope is not a fallback");
        Assert.Contains(sentinel, Assert.Single(index.GetPassages(1)).Text);

        int opens = 0;
        index.ConfigureConnectionForTests = _ => opens++;
        var result = Compose(index, "spec.md", "source-a", language);
        Assert.Empty(result.PinnedText);
        var pin = Assert.Single(result.Preview.Pins);
        Assert.False(pin.Included);
        Assert.Equal("previous_indexed_version", pin.Problem);
        Assert.Equal(0, result.Preview.PinUsedTokens);
        Assert.Equal(1, opens);
        Assert.Contains("previous indexed version", result.Preview.PinWarning);
        var localized = new DocumentPinPlan(
            [new PinnedDocumentPlan(pin.Name, pin.Included, pin.Truncated, pin.Tokens, "", pin.Problem)],
            result.Preview.PinBudgetTokens, result.Preview.PinUsedTokens, result.Preview.PinExceedsBudget, result.Preview.PinTokensEstimated);
        Assert.Contains(note, DocumentPinPolicy.FormatWarning(localized, language == "it"));
        Assert.DoesNotContain(sentinel, result.Preview.PinWarning);
        Assert.DoesNotContain("prior/", result.Preview.PinWarning);
    }

    [Fact]
    public void Current_pin_admission_and_passage_read_share_one_connection_and_never_switch_versions()
    {
        using var index = Open();
        Seed("source-a", "notes.md", "notes.md", "Expected exact current text.");
        int opens = 0;
        index.ConfigureConnectionForTests = _ =>
        {
            if (++opens != 2) return;
            using var competing = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Database, Pooling = false }.ToString());
            competing.Open();
            using var update = competing.CreateCommand();
            update.CommandText = @"UPDATE kn_files SET previous_indexed_version=1;
UPDATE kn_chunks SET text='Competing retained text.';";
            update.ExecuteNonQuery();
        };

        var result = Compose(index, "notes.md", "source-a");
        Assert.Equal(1, opens);
        Assert.Contains("Expected exact current text.", result.PinnedText);
        Assert.DoesNotContain("Competing retained text.", result.PinnedText);
    }

    [Fact]
    public void Saved_pin_never_supplies_retained_rows_from_a_disabled_or_removed_source()
    {
        const string sentinel = "Local fixture indexed content.";
        using var index = Open();
        var rag = new RagStore(new EmbeddingService(Path.Combine(_root.FullName, "embedding")),
            Path.Combine(_root.FullName, "rag"));
        string source = rag.AddSource(_root.CreateSubdirectory("source").FullName).Id;
        Seed(source, "source/notes.md", "notes.md", sentinel);
        Seed("other-source", "other/notes.md", "notes.md", "Unrelated local fixture.");
        using var knowledge = new KnowledgeJobService(rag,
            new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json")),
            index: index, ocr: new UnavailableOcrEngine("fixture"));
        var docs = new KnowledgePinnedDocumentSource(knowledge);
        var pin = new PinnedDocumentRef { Name = "notes.md", SourceId = source };

        Assert.Equal(sentinel, docs.Resolve(pin).Text);
        rag.SetSourceEnabled(source, false);
        int indexReads = 0;
        index.ConfigureConnectionForTests = _ => indexReads++;
        Assert.Null(docs.Resolve(pin).Text);
        Assert.Equal(0, indexReads);

        rag.SetSourceEnabled(source, true);
        Assert.Equal(sentinel, docs.Resolve(pin).Text);
        index.ConfigureConnectionForTests = _ =>
        {
            rag.SetSourceEnabled(source, false);
            rag.SetSourceEnabled(source, true);
        };
        Assert.Null(docs.Resolve(pin).Text); // an identical re-enable still retires this lookup
        index.ConfigureConnectionForTests = null;
        Assert.Equal(sentinel, docs.Resolve(pin).Text);
        index.ConfigureConnectionForTests = _ => rag.SetSourceEnabled(source, false);
        Assert.Null(docs.Resolve(pin).Text); // retired during the exact SQLite read
        index.ConfigureConnectionForTests = null;
        rag.RemoveSource(source);
        Assert.Contains(sentinel, Assert.Single(index.GetPassages(1)).Text);

        var context = ProjectChatContext.Compose(new ProjectDto(), new ProjectChatSettingsDto
        {
            PinnedDocuments = [pin]
        }, docs, DateTimeOffset.UnixEpoch, "en", text => text.Length);
        Assert.Empty(context.PinnedText);
        Assert.False(Assert.Single(context.Preview.Pins).Included);
        Assert.Equal(source, pin.SourceId);
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("already-disabled")]
    [InlineData("disable-between")]
    [InlineData("re-enable-between")]
    [InlineData("replace-between")]
    [InlineData("identical-registry-restore")]
    [InlineData("disable-during-final-plan")]
    public void Workspace_pin_batch_releases_only_one_still_current_scope_and_preserves_the_template(string mode)
    {
        const string firstText = "First verified synthetic pin.";
        const string nextText = "Second verified synthetic pin.";
        const string lastText = "Third verified synthetic pin.";
        using var index = Open();
        var rag = new RagStore(new EmbeddingService(Path.Combine(_root.FullName, "embedding")),
            Path.Combine(_root.FullName, "rag"));
        var first = rag.AddSource(_root.CreateSubdirectory("first").FullName);
        var next = rag.AddSource(_root.CreateSubdirectory("second").FullName);
        var last = rag.AddSource(_root.CreateSubdirectory("third").FullName);
        string replacement = _root.CreateSubdirectory("replacement").FullName;
        Seed(first.Id, Path.Combine(first.FolderPath, "first.md"), "first.md", firstText);
        Seed(next.Id, Path.Combine(next.FolderPath, "second.md"), "second.md", nextText);
        Seed(last.Id, Path.Combine(last.FolderPath, "third.md"), "third.md", lastText);
        using var knowledge = new KnowledgeJobService(rag,
            new KnowledgeSettingsStore(Path.Combine(_root.FullName, "settings.json")),
            index: index, ocr: new UnavailableOcrEngine("fixture"));
        var docs = new KnowledgePinnedDocumentSource(knowledge);
        var settings = new ProjectChatSettingsDto
        {
            SystemPromptTemplate = "Ordinary workspace fixture.",
            PinnedDocuments = [new() { Name = "first.md", SourceId = first.Id },
                new() { Name = "second.md", SourceId = next.Id },
                new() { Name = "third.md", SourceId = last.Id }]
        };
        bool initiallyDisabled = mode == "already-disabled";
        if (initiallyDisabled) rag.SetSourceEnabled(first.Id, false);
        int reads = 0, changes = 0;
        index.ConfigureConnectionForTests = _ =>
        {
            if (++reads != 2) return;
            switch (mode)
            {
                case "disable-between": rag.SetSourceEnabled(first.Id, false); changes++; break;
                case "re-enable-between":
                    rag.SetSourceEnabled(first.Id, false);
                    rag.SetSourceEnabled(first.Id, true);
                    changes++;
                    break;
                case "replace-between":
                    rag.ReplaceSources([new RagSourceDto { Id = first.Id, FolderPath = replacement,
                        AddedUtc = first.AddedUtc, Enabled = true }, next, last]);
                    changes++;
                    break;
                case "identical-registry-restore":
                    rag.ReplaceSources([first, next, last]);
                    changes++;
                    break;
            }
        };
        int Count(string text)
        {
            if (mode == "disable-during-final-plan" && changes == 0)
            {
                rag.SetSourceEnabled(first.Id, false);
                changes++;
            }
            return text.Length;
        }

        var result = ProjectChatContext.Compose(new ProjectDto(), settings, docs, DateTimeOffset.UnixEpoch, "en", Count);

        Assert.Equal("Ordinary workspace fixture.", result.SystemPromptText);
        Assert.Equal(result.SystemPromptText, result.Preview.ExpandedSystemPrompt);
        Assert.Equal(new[] { "first.md", "second.md", "third.md" }, result.Preview.Pins.Select(pin => pin.Name));
        if (mode is "stable" or "already-disabled")
        {
            Assert.Equal(0, changes);
            Assert.Equal(initiallyDisabled ? 2 : 3, reads);
            Assert.Equal(!initiallyDisabled, result.PinnedText.Contains(firstText, StringComparison.Ordinal));
            Assert.Contains(nextText, result.PinnedText);
            Assert.Contains(lastText, result.PinnedText);
            Assert.Equal(initiallyDisabled ? "not_found" : null, result.Preview.Pins[0].Problem);
            Assert.True(result.Preview.Pins[1].Included);
            return;
        }

        Assert.Equal(1, changes);
        Assert.Empty(result.PinnedText);
        Assert.Equal(mode == "disable-during-final-plan" ? 3 : 2, reads);
        Assert.Equal(0, result.Preview.PinUsedTokens);
        Assert.All(result.Preview.Pins, pin =>
        {
            Assert.False(pin.Included);
            Assert.Equal("pin_scope_unconfirmed", pin.Problem);
        });
        Assert.Contains("selected sources could not be confirmed", result.Preview.PinWarning);
        Assert.DoesNotContain(_root.FullName, result.Preview.PinWarning);
        var plan = new DocumentPinPlan(result.Preview.Pins.Select(pin => new PinnedDocumentPlan(
            pin.Name, pin.Included, pin.Truncated, pin.Tokens, "", pin.Problem)).ToList(), 2000, 0, false, false);
        Assert.Contains("non è stato possibile confermare le fonti selezionate", DocumentPinPolicy.FormatWarning(plan, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Indexed_pin_character_bound_preserves_non_bmp_and_reports_only_a_real_clipped_prefix(bool exceeds)
    {
        using var index = Open();
        const string name = "manual.md";
        const string end = "🚀";
        Seed("source-a", name, name, new string('A', 20_000));
        for (int row = 2; row < 20; row++)
            Append(row, (row - 1) * 20_000L, new string('A', 20_000));
        string final = new string('A', exceeds ? 19_999 : 19_998) + end;
        Append(20, 380_000, final);
        if (exceeds) Append(21, 400_002, "UNEXAMINED TAIL FIXTURE");

        var pin = new PinnedDocumentRef { Name = name, SourceId = "source-a" };
        var candidate = new Docs(index).Resolve(pin);
        Assert.NotNull(candidate.Text);
        Assert.Equal(exceeds ? 399_999 : 400_000, candidate.Text.Length);
        Assert.True(exceeds ? candidate.Text.EndsWith('A') : candidate.Text.EndsWith(end, StringComparison.Ordinal));
        Assert.DoesNotContain("UNEXAMINED TAIL", candidate.Text);
        var plan = DocumentPinPolicy.Plan([candidate], 2_000, _ => 1);
        Assert.False(plan.ExceedsBudget);
        var projected = Assert.Single(plan.Documents);
        Assert.True(projected.Included);
        Assert.Equal(exceeds, projected.Truncated);
        Assert.Equal(exceeds ? "indexed_excerpt_limit" : null, projected.Problem);
        if (exceeds)
        {
            Assert.Contains("later text was not checked", DocumentPinPolicy.FormatWarning(plan, false));
            Assert.Contains("non è stato verificato", DocumentPinPolicy.FormatWarning(plan, true));
            var context = ProjectChatContext.Compose(new ProjectDto(),
                new ProjectChatSettingsDto { PinnedDocuments = [pin] }, new Docs(index),
                DateTimeOffset.UnixEpoch, "en", _ => 1);
            Assert.Contains("[bounded indexed excerpt; later text not checked]", context.PinnedText);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pinned_projection_refuses_contradictory_overlap_without_disclosing_either_fragment(bool conflict)
    {
        using var index = Open();
        Seed("source-a", "manual.md", "manual.md", "Initial fixture exact overlap");
        Append(2, "Initial fixture ".Length, conflict ? "different text" : "exact overlap with continuation");
        var context = Compose(index, "manual.md", "source-a");
        var status = Assert.Single(context.Preview.Pins);
        if (conflict)
        {
            Assert.Equal("conflicting_index", status.Problem);
            Assert.Empty(context.PinnedText);
            Assert.Contains("rescan the source", context.Preview.PinWarning);
            Assert.DoesNotContain("fixture", context.Preview.PinWarning);
        }
        else
        {
            Assert.Null(status.Problem);
            Assert.Contains("Initial fixture exact overlap with continuation", context.PinnedText);
        }
    }

    [Fact]
    public void Chunk_work_is_bounded_even_when_tiny_repeated_fragments_do_not_use_the_character_budget()
    {
        using var index = Open();
        Seed("source-a", "manual.md", "manual.md", "fixture");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE n(ord) AS (
                    VALUES (2) UNION ALL SELECT ord+1 FROM n WHERE ord<4200
                )
                INSERT INTO kn_chunks(file_id,ord,text,char_offset)
                SELECT 1,ord,CASE WHEN ord=4200 THEN 'UNEXAMINED TAIL' ELSE 'fixture' END,0 FROM n;
                """;
            command.ExecuteNonQuery();
        }

        var candidate = new Docs(index).Resolve(new() { Name = "manual.md", SourceId = "source-a" });
        Assert.Equal("fixture", candidate.Text);
        Assert.Equal("indexed_excerpt_limit", Assert.Single(DocumentPinPolicy.Plan([candidate], 2_000, _ => 1).Documents).Problem);
    }

    [Fact]
    public void Token_budget_also_keeps_the_unicode_scalar_whole()
    {
        var candidate = new PinCandidate("manual.md", new string('A', 255) + "🚀" + new string('Z', 200), true);
        var plan = DocumentPinPolicy.Plan([candidate], 256, text =>
        {
            Assert.False(text.Length > 0 && char.IsHighSurrogate(text[^1]));
            return text.Length;
        });
        var row = Assert.Single(plan.Documents);
        Assert.Equal(255, row.Text.Length);
        Assert.Equal("truncated", row.Problem);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Producer_limit_survives_when_the_entire_admitted_pin_fits_the_read_bound(int? declared, bool clipped)
    {
        using var index = Open();
        const string name = "notes.md";
        const string excerpt = "current text from a bounded document extraction";
        Seed("source-a", "private-fixture/notes.md", name, excerpt);
        SetProducerLimit("source-a", declared);
        Seed("source-b", "other-fixture/notes.md", name, "Unrelated text");
        SetProducerLimit("source-b", 1);

        var context = Compose(index, name, "source-a");
        Assert.Contains(excerpt, context.PinnedText);
        Assert.DoesNotContain("Unrelated text", context.PinnedText);
        var status = Assert.Single(context.Preview.Pins);
        Assert.True(status.Included);
        Assert.Equal(clipped, status.Truncated);
        Assert.Equal(clipped ? "indexed_excerpt_limit" : null, status.Problem);
        Assert.False(context.Preview.PinExceedsBudget);
        if (clipped)
        {
            Assert.Contains("later text was not checked", context.Preview.PinWarning);
            Assert.DoesNotContain("private-fixture/", context.Preview.PinWarning);
            Assert.DoesNotContain("other-fixture/", context.Preview.PinWarning);
        }
        else Assert.Null(context.Preview.PinWarning);
    }

    [Fact]
    public void Producer_and_token_limits_are_both_reported_without_changing_the_token_budget()
    {
        using var index = Open();
        const string name = "notes.md";
        Seed("source-a", "private-fixture/notes.md", name, new string('A', 400));
        SetProducerLimit("source-a", 1);
        var pin = new PinnedDocumentRef { Name = name, SourceId = "source-a" };

        var context = ProjectChatContext.Compose(new ProjectDto(),
            new ProjectChatSettingsDto { PinnedDocuments = [pin], PinBudgetTokens = 256 },
            new Docs(index), DateTimeOffset.UnixEpoch, "en", s => s.Length);
        var status = Assert.Single(context.Preview.Pins);
        Assert.True(status.Included);
        Assert.True(status.Truncated);
        Assert.Equal(256, status.Tokens);
        Assert.Equal(256, context.Preview.PinUsedTokens);
        Assert.True(context.Preview.PinExceedsBudget);
        Assert.Equal("indexed_excerpt_and_token_limit", status.Problem);
        Assert.Contains("text outside the excerpt not checked", context.PinnedText);
        Assert.Contains("text outside the excerpt was not checked", context.Preview.PinWarning);
        Assert.DoesNotContain("private-fixture/", context.Preview.PinWarning);
        var plan = DocumentPinPolicy.Plan([new Docs(index).Resolve(pin)], 256, s => s.Length);
        Assert.Contains("fuori dall’estratto non è stato verificato", DocumentPinPolicy.FormatWarning(plan, true));
    }

    private void SetProducerLimit(string source, int? declared)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "UPDATE kn_files SET projection_truncated=$declared WHERE source_id=$source;";
        sql.Parameters.AddWithValue("$source", source);
        sql.Parameters.AddWithValue("$declared", (object?)declared ?? DBNull.Value);
        Assert.Equal(1, sql.ExecuteNonQuery());
    }

    private void Append(int ordinal, long offset, string text)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = "INSERT INTO kn_chunks(file_id,ord,text,char_offset) VALUES(1,$ordinal,$text,$offset);";
        sql.Parameters.AddWithValue("$ordinal", ordinal);
        sql.Parameters.AddWithValue("$offset", offset);
        sql.Parameters.AddWithValue("$text", text);
        sql.ExecuteNonQuery();
    }

    private KnowledgeIndex Open()
    {
        var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        return index;
    }

    private void Seed(string source, string path, string name, string text, string? extractor = null, bool previous = false)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = @"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,extractor,indexed_utc,previous_indexed_version)
VALUES ($source,$path,$name,100,100,$hash,'full',$extractor,'2020-01-01T00:00:00Z',$previous);
INSERT INTO kn_chunks(file_id,ord,text,char_offset) VALUES(last_insert_rowid(),1,$text,0);";
        sql.Parameters.AddWithValue("$source", source);
        sql.Parameters.AddWithValue("$path", path);
        sql.Parameters.AddWithValue("$name", name);
        sql.Parameters.AddWithValue("$hash", new string('A', 64));
        sql.Parameters.AddWithValue("$text", text);
        sql.Parameters.AddWithValue("$extractor", (object?)extractor ?? DBNull.Value);
        sql.Parameters.AddWithValue("$previous", previous ? 1 : 0);
        sql.ExecuteNonQuery();
    }

    private static ProjectChatContext.Result Compose(KnowledgeIndex index, string name, string scope, string language = "en") =>
        ProjectChatContext.Compose(new ProjectDto { Goal = "Local fixture project" }, new ProjectChatSettingsDto
        {
            PinnedDocuments = [new() { Name = name, SourceId = scope }]
        }, new Docs(index), DateTimeOffset.UnixEpoch, language, text => text.Length);

    private sealed class Docs(KnowledgeIndex index) : IPinnedDocumentSource
    {
        public PinCandidate Resolve(PinnedDocumentRef pin) => KnowledgePinnedDocumentSource.Resolve(index, pin, _ => true);
        public IReadOnlyList<PinnableDocumentDto> Search(string query) => throw new InvalidOperationException("No search expected.");
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root.FullName, "rag", "rag.db"));
        _root.Delete(recursive: true);
    }
}
