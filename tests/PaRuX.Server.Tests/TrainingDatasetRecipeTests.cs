using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;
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
