using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;
using Parquet;
using Parquet.Schema;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Real local CSV/JSONL rows, no HF network, cloud models or synthetic target generation.</summary>
public sealed class TrainingDatasetRecipeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-training-recipe-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DatasetCurationService _service;

    public TrainingDatasetRecipeTests()
    {
        Directory.CreateDirectory(_root);
        _service = new DatasetCurationService
        {
            TrainingRecipeTestOutputRoot = Path.Combine(_root, "managed")
        };
    }

    private string Source(string name, string content)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private async Task<TrainingDatasetRecipeResult> PreviewAndSaveAsync(TrainingDatasetRecipeRequest request)
    {
        request.PreviewOnly = true;
        TrainingDatasetRecipeResult preview = await _service.CreateTrainingRecipeAsync(request, CancellationToken.None);
        Assert.Empty(preview.TrainJsonlPath);
        request.PreviewOnly = false;
        request.ExpectedPreviewSha256 = preview.PreviewSha256;
        return await _service.CreateTrainingRecipeAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task Csv_sft_recipe_preserves_system_user_answer_and_original_file()
    {
        string input = Source("supervised.csv",
            "question,answer,system\n\"What is CAN?\",\"A vehicle bus, not a car.\",\"Be concise\"\n\"Which bus?\",\"Controller Area Network.\",\n");
        byte[] before = await File.ReadAllBytesAsync(input);
        TrainingDatasetRecipeResult recipe = await PreviewAndSaveAsync(new()
        {
            SourcePath = input, Method = TrainingMethod.Sft,
            PromptColumn = "question", ResponseColumn = "answer", SystemColumn = "system"
        });

        Assert.Equal(2, recipe.WrittenRows);
        Assert.Equal(0, recipe.SkippedRows);
        Assert.Equal(before, await File.ReadAllBytesAsync(input));
        Assert.StartsWith(Path.Combine(_root, "managed"), recipe.TrainJsonlPath, StringComparison.OrdinalIgnoreCase);
        using JsonDocument first = JsonDocument.Parse(File.ReadLines(recipe.TrainJsonlPath).First());
        var turns = first.RootElement.GetProperty("messages");
        Assert.Equal("system", turns[0].GetProperty("role").GetString());
        Assert.Equal("user", turns[1].GetProperty("role").GetString());
        Assert.Equal("assistant", turns[2].GetProperty("role").GetString());
        Assert.Equal("A vehicle bus, not a car.", turns[2].GetProperty("content").GetString());
        Assert.True(TrainingDatasetShape.Inspect(recipe.TrainJsonlPath).SupportsSupervisedFineTuning);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(recipe.TrainJsonlPath))).ToLowerInvariant(), recipe.Sha256);
    }

    [Theory]
    [InlineData("p,r\nLake?,Blue,Gray\n", "more columns than the header")]
    [InlineData("p,r\nLake?,B\"lu\"e\n", "quote appears inside an unquoted field")]
    [InlineData("p,r\nLake?,\"Blu\"e\n", "unexpected text follows the closing quote")]
    [InlineData("p,r\nLake?,\"Blue", "quoted field is not closed")]
    [InlineData("p,r\nLake?,\"Blue\nForest?,Green", "quoted field is not closed")]
    public async Task Malformed_csv_cannot_be_reviewed_as_training_examples(string csv, string explanation)
    {
        string path = Source("malformed.csv", csv);
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(new()
        {
            Method = TrainingMethod.Sft, SourcePath = path, PromptColumn = "p", ResponseColumn = "r", PreviewOnly = true
        }, CancellationToken.None));
        Assert.Contains(explanation, exception.Message);
        Assert.DoesNotContain("Lake?", exception.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
        Assert.Equal(csv, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Same_prepared_bytes_do_not_authorize_saving_after_an_extra_csv_cell_is_added()
    {
        string path = Source("previously-valid.csv", "p,r\nLake?,Blue\n");
        var request = new TrainingDatasetRecipeRequest
        {
            Method = TrainingMethod.Sft, SourcePath = path, PromptColumn = "p", ResponseColumn = "r", PreviewOnly = true
        };
        var preview = await _service.CreateTrainingRecipeAsync(request, CancellationToken.None);
        request.PreviewOnly = false;
        request.ExpectedPreviewSha256 = preview.PreviewSha256;
        string changed = "p,r\nLake?,Blue,Ignored\n";
        await File.WriteAllTextAsync(path, changed);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(request, CancellationToken.None));
        Assert.Contains("more columns than the header", exception.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
        Assert.Equal(changed, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public async Task Valid_csv_record_terminators_preserve_escaped_and_multiline_training_text(string ending)
    {
        string path = Source("delimiters.csv", "p,r" + ending
            + "\"Lake, really?\",\"Blue \"\"water\"\"\r\nStill blue\"" + ending + "Forest?,Green");
        var request = new TrainingDatasetRecipeRequest
        {
            Method = TrainingMethod.Sft, SourcePath = path, PromptColumn = "p", ResponseColumn = "r"
        };
        var result = await PreviewAndSaveAsync(request);
        string[] lines = File.ReadAllLines(result.TrainJsonlPath);
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("Lake, really?", first.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("Blue \"water\"\r\nStill blue", first.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Existing_dataset_inspection_and_allowed_incomplete_recipe_rows_keep_their_behavior()
    {
        string surplus = Source("inspection.csv", "p,r\nLake?,Blue,Gray\n");
        var inspection = await _service.InspectAsync(surplus, CancellationToken.None);
        Assert.Null(inspection.Error);
        Assert.Equal(1, inspection.RowCount);

        string rows = string.Join("", Enumerable.Range(1, 20).Select(i => $"Example {i},Answer {i}\n"));
        string incomplete = Source("short.csv", "p,r\n" + rows + "Missing answer\n");
        var preview = await _service.CreateTrainingRecipeAsync(new()
        {
            Method = TrainingMethod.Sft, SourcePath = incomplete, PromptColumn = "p", ResponseColumn = "r", PreviewOnly = true
        }, CancellationToken.None);
        Assert.Equal(21, preview.SourceRows);
        Assert.Equal(20, preview.WrittenRows);
        Assert.Equal(1, preview.SkippedRows);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
    }

    [Fact]
    public async Task Csv_large_quoted_multiline_cells_remain_identical_after_parser_yield_optimization()
    {
        string original = "line one, with comma and " + new string('x', 8193) + "\nline two";
        string path = Source("multiline.csv",
            "prompt,answer\n\"" + original.Replace("\"", "\"\"") + "\",\"fine\"\n");
        TrainingDatasetRecipeResult result = await PreviewAndSaveAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Sft,
            PromptColumn = "prompt", ResponseColumn = "answer"
        });
        using JsonDocument doc = JsonDocument.Parse(File.ReadLines(result.TrainJsonlPath).Single());
        string observed = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.Equal(original, observed);
    }

    [Fact]
    public async Task Dpo_recipe_never_invents_rejected_answers()
    {
        string path = Source("preference.csv",
            "input,better,worse\nq1,yes,no\nq2,safe,unsafe\nq3,green,red\nq4,good,bad\n");
        TrainingDatasetRecipeResult result = await PreviewAndSaveAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Dpo,
            PromptColumn = "input", ResponseColumn = "better", ExtraColumn = "worse"
        });
        Assert.Equal(4, result.WrittenRows);
        using JsonDocument first = JsonDocument.Parse(File.ReadLines(result.TrainJsonlPath).First());
        Assert.Equal("yes", first.RootElement.GetProperty("chosen").GetString());
        Assert.Equal("no", first.RootElement.GetProperty("rejected").GetString());
        Assert.True(TrainingDatasetShape.Inspect(result.TrainJsonlPath).SupportsPreferenceTuning);
    }

    [Fact]
    public async Task Kto_recipe_converts_only_real_boolean_labels_and_requires_both_classes()
    {
        string path = Source("binary.jsonl",
            "{\"p\":\"q1\",\"a\":\"yes\",\"feedback\":true}\n" +
            "{\"p\":\"q2\",\"a\":\"no\",\"feedback\":false}\n" +
            "{\"p\":\"q3\",\"a\":\"green\",\"feedback\":true}\n" +
            "{\"p\":\"q4\",\"a\":\"red\",\"feedback\":false}\n");
        TrainingDatasetRecipeResult result = await PreviewAndSaveAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Kto,
            PromptColumn = "p", ResponseColumn = "a", ExtraColumn = "feedback"
        });
        var shape = TrainingDatasetShape.Inspect(result.TrainJsonlPath);
        Assert.True(shape.SupportsKto);
        Assert.Equal(2, shape.DesirableKtoRecords);
        Assert.Equal(2, shape.UndesirableKtoRecords);
    }

    [Fact]
    public async Task Invalid_kto_label_never_leaves_a_output_artifact()
    {
        string path = Source("bad-feedback.csv",
            "p,a,label\nq1,yes,1\nq2,no,false\nq3,yes,true\nq4,no,false\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Kto,
            PromptColumn = "p", ResponseColumn = "a", ExtraColumn = "label", PreviewOnly = true
        }, CancellationToken.None));
        Assert.Empty(Directory.Exists(Path.Combine(_root, "managed"))
            ? Directory.GetFiles(Path.Combine(_root, "managed")) : Array.Empty<string>());
    }

    [Theory]
    [InlineData("csv", "p,r,r\nLake?,Blue,Green\n")]
    [InlineData("csv", "p,r,r\nLake?,Blue,Blue\n")]
    [InlineData("json", """[{"p":"Lake?","r":"Blue","r":"Green"}]""")]
    [InlineData("jsonl", """{"p":"Lake?","r":"Blue","\u0072":"Green"}""")]
    [InlineData("ndjson", """{"p":"Lake?","r":null,"r":"Blue"}""")]
    [InlineData("json", """[{"p":"Lake?","r":"Blue"},{"p":"Forest?","r":"Green","r":"Gray"}]""")]
    public async Task Mapped_duplicate_source_columns_cannot_produce_a_recipe_preview(string format, string source)
    {
        string path = Source("ambiguous." + format, source);
        byte[] before = await File.ReadAllBytesAsync(path);
        var request = new TrainingDatasetRecipeRequest
        {
            SourcePath = path, Method = TrainingMethod.Sft, PromptColumn = "p", ResponseColumn = "r", PreviewOnly = true
        };

        // Existing general inspection is intentionally unchanged.
        Assert.Null((await _service.InspectAsync(path, CancellationToken.None)).Error);
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.CreateTrainingRecipeAsync(request, CancellationToken.None));
        Assert.Contains("mapped training column", failure.Message);
        Assert.DoesNotContain("Lake?", failure.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task A_conflicting_typed_KTO_label_is_not_silently_overwritten()
    {
        string path = Source("conflicting-label.jsonl", """
            {"p":"Lake?","r":"Blue","reviewed":true,"reviewed":false}
            {"p":"Forest?","r":"Green","reviewed":true}
            {"p":"Sky?","r":"Clear","reviewed":true}
            {"p":"Valley?","r":"Dry","reviewed":false}
            """);
        var request = new TrainingDatasetRecipeRequest
        {
            SourcePath = path, Method = TrainingMethod.Kto, PromptColumn = "p", ResponseColumn = "r",
            ExtraColumn = "reviewed", PreviewOnly = true
        };

        Assert.Contains("mapped training column", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.CreateTrainingRecipeAsync(request, CancellationToken.None))).Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
    }

    [Theory]
    [InlineData(TrainingMethod.Dpo, "chosen")]
    [InlineData(TrainingMethod.Dpo, "extra")]
    [InlineData(TrainingMethod.Kto, "chosen")]
    [InlineData(TrainingMethod.Kto, "extra")]
    [InlineData(TrainingMethod.Sft, "system")]
    public async Task An_approved_content_SHA_cannot_save_a_newly_ambiguous_mapped_column(string method, string duplicate)
    {
        string[] labels = method == TrainingMethod.Kto ? ["true", "false", "true", "false"]
            : ["north", "south", "east", "west"];
        string[] rows = Enumerable.Range(0, labels.Length).Select(i =>
            $"History {i},Harbor,{labels[i]},Be concise").ToArray();
        string path = Source("original.csv", "p,chosen,extra,system\n" + string.Join('\n', rows) + "\n");
        var request = new TrainingDatasetRecipeRequest
        {
            SourcePath = path, Method = method, PromptColumn = "p", ResponseColumn = "chosen", PreviewOnly = true,
            ExtraColumn = method == TrainingMethod.Sft ? null : "extra",
            SystemColumn = method == TrainingMethod.Sft ? "system" : null
        };
        TrainingDatasetRecipeResult preview = await _service.CreateTrainingRecipeAsync(request, CancellationToken.None);
        string replacementRows = string.Join('\n', rows.Select(row =>
        {
            string originalValue = row.Split(',')[duplicate switch { "chosen" => 1, "extra" => 2, _ => 3 }];
            return row + "," + originalValue;  // Last-value-wins would recreate byte-identical preview rows.
        }));
        byte[] modified = Encoding.UTF8.GetBytes("p,chosen,extra,system," + duplicate + "\n" + replacementRows + "\n");
        await File.WriteAllBytesAsync(path, modified);
        request.PreviewOnly = false;
        request.ExpectedPreviewSha256 = preview.PreviewSha256;

        Assert.Contains("mapped training column", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.CreateTrainingRecipeAsync(request, CancellationToken.None))).Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
        Assert.Equal(modified, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("p")]
    [InlineData("r")]
    public async Task An_SFT_system_role_cannot_alias_the_selected_prompt_or_answer(string system)
    {
        string path = Source("separate-roles.csv", "p,r\nLake?,Blue\n");
        var request = new TrainingDatasetRecipeRequest
        {
            SourcePath = path, Method = TrainingMethod.Sft, PromptColumn = "p", ResponseColumn = "r",
            SystemColumn = system, PreviewOnly = true
        };

        Assert.Contains("separate", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.CreateTrainingRecipeAsync(request, CancellationToken.None))).Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
    }

    [Theory]
    [InlineData("csv", "p,r,R,note,note\nLake?,Blue,Gray,a,b\nForest?,Green,Gray,c,d\n")]
    [InlineData("jsonl", "{\"p\":\"Lake?\",\"r\":\"Blue\",\"R\":\"Gray\",\"note\":1,\"note\":2}\n{\"p\":\"Forest?\",\"r\":\"Green\",\"note\":2}\n")]
    public async Task Unmapped_aliases_and_same_column_in_separate_rows_do_not_change_prepared_bytes(
        string format, string source)
    {
        string path = Source("unique-mappings." + format, source);
        byte[] before = await File.ReadAllBytesAsync(path);
        TrainingDatasetRecipeResult recipe = await PreviewAndSaveAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Sft, PromptColumn = "p", ResponseColumn = "r"
        });
        Assert.Equal(2, recipe.WrittenRows);
        Assert.Equal(new[] { "Blue", "Green" }, File.ReadLines(recipe.TrainJsonlPath).Select(line =>
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            return doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
        }));
        Assert.Equal(recipe.PreviewSha256, recipe.Sha256);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_Parquet_nested_leaves_cannot_silently_replace_a_mapped_answer(bool collide)
    {
        string path = Path.Combine(_root, "notes.parquet");
        var prompt = new DataField<string>("p");
        var answer = new DataField<string>("r");
        var second = new DataField<string>(collide ? "r" : "note");
        var schema = new ParquetSchema(prompt, new StructField("chosen", answer), new StructField("metadata", second));
        await using (Stream stream = File.Create(path))
        await using (ParquetWriter writer = await ParquetWriter.CreateAsync(schema, stream))
        {
            using ParquetRowGroupWriter row = writer.CreateRowGroup();
            await row.WriteAsync(prompt, new List<string> { "Lake?" });
            await row.WriteAsync(answer, new List<string> { "Blue" });
            await row.WriteAsync(second, new List<string> { "Gray" });
        }
        byte[] before = await File.ReadAllBytesAsync(path);
        var request = new TrainingDatasetRecipeRequest
        {
            SourcePath = path, Method = TrainingMethod.Sft, PromptColumn = "p", ResponseColumn = "r", PreviewOnly = true
        };
        Assert.Null((await _service.InspectAsync(path, CancellationToken.None)).Error);
        if (collide)
        {
            Assert.Contains("mapped training column", (await Assert.ThrowsAsync<InvalidDataException>(() =>
                _service.CreateTrainingRecipeAsync(request, CancellationToken.None))).Message);
            Assert.False(Directory.Exists(Path.Combine(_root, "managed")));
        }
        else
        {
            TrainingDatasetRecipeResult saved = await PreviewAndSaveAsync(request);
            using JsonDocument json = JsonDocument.Parse(File.ReadLines(saved.TrainJsonlPath).Single());
            Assert.Equal("Blue", json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Missing_or_duplicate_column_mapping_refused_without_output()
    {
        string path = Source("map.csv", "prompt,response\nq,answer\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Sft,
            PromptColumn = "prompt", ResponseColumn = "prompt", PreviewOnly = true
        }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Sft,
            PromptColumn = "prompt", ResponseColumn = "missing-column", PreviewOnly = true
        }, CancellationToken.None));
    }

    [Fact]
    public async Task Review_binds_every_recipe_row_to_the_exact_saved_bytes()
    {
        const string csv = "q,a\n1,one\n2,two\n3,three\n4,four\n5,five\n6,six\n";
        string input = Source("review.csv", csv);
        var request = new TrainingDatasetRecipeRequest
        {
            SourcePath = input, PromptColumn = "q", ResponseColumn = "a", PreviewOnly = true
        };

        TrainingDatasetRecipeResult preview = await _service.CreateTrainingRecipeAsync(request, CancellationToken.None);
        Assert.Equal(5, preview.Preview.Count);
        Assert.Equal(6, preview.WrittenRows);
        Assert.Empty(preview.TrainJsonlPath);
        Assert.Empty(preview.Sha256);
        Assert.False(Directory.Exists(_service.TrainingRecipeTestOutputRoot));
        Assert.Matches("^[a-f0-9]{64}$", preview.PreviewSha256);

        request.PreviewOnly = false;
        request.ExpectedPreviewSha256 = preview.PreviewSha256;
        await File.WriteAllTextAsync(input, csv.Replace("6,six", "6,different", StringComparison.Ordinal));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(request, CancellationToken.None));
        Assert.Contains("changed after preview", error.Message);
        Assert.False(Directory.Exists(_service.TrainingRecipeTestOutputRoot));

        await File.WriteAllTextAsync(input, csv);
        TrainingDatasetRecipeResult saved = await _service.CreateTrainingRecipeAsync(request, CancellationToken.None);
        byte[] bytes = await File.ReadAllBytesAsync(saved.TrainJsonlPath);
        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.Equal(preview.PreviewSha256, saved.Sha256);
        Assert.Equal(preview.PreviewSha256, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    [Fact]
    public async Task Invalid_preview_digest_does_not_create_output()
    {
        string input = Source("invalid.csv", "q,a\n1,one\n");
        var request = new TrainingDatasetRecipeRequest
        {
            SourcePath = input, PromptColumn = "q", ResponseColumn = "a",
            ExpectedPreviewSha256 = "not-a-digest"
        };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(request, CancellationToken.None));
        Assert.Contains("valid preview SHA-256", error.Message);
        Assert.False(Directory.Exists(_service.TrainingRecipeTestOutputRoot));
    }

    [Fact]
    public async Task Too_many_incomplete_rows_must_be_cleaned_before_export()
    {
        string path = Source("incomplete.csv",
            "prompt,response\nq1,answer1\nq2,\nq3,answer3\nq4,answer4\nq5,answer5\n");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _service.CreateTrainingRecipeAsync(new()
        {
            SourcePath = path, Method = TrainingMethod.Sft,
            PromptColumn = "prompt", ResponseColumn = "response", PreviewOnly = true
        }, CancellationToken.None));
        Assert.Contains("5%", error.Message);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
