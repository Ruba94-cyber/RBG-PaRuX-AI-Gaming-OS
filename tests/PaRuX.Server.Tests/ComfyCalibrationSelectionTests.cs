using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Server;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Calibration must measure the model the user selected, or say why it cannot; ComfyUI validation errors must stay readable.</summary>
public sealed class ComfyCalibrationSelectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-cal-sel-" + Guid.NewGuid().ToString("N"));
    private readonly string _previousDataRoot = PaRuXDataRoot.Path;
    private readonly IDisposable _rootScope;
    private readonly string _modelsRoot;

    public ComfyCalibrationSelectionTests()
    {
        Directory.CreateDirectory(_dir);
        PaRuXDataRoot.UseForTests(Path.Combine(_dir, "data"));
        Directory.CreateDirectory(PaRuXDataRoot.Path);
        _rootScope = LocalAiPaths.UseRootForTests(Path.Combine(_dir, "root"));
        _modelsRoot = Path.Combine(LocalAiPaths.ComfyApp, "models");
        foreach (string sub in new[] { "checkpoints", "diffusion_models", "text_encoders", "vae" })
            Directory.CreateDirectory(Path.Combine(_modelsRoot, sub));
        Directory.CreateDirectory(LocalAiPaths.CheckpointsPath);
        Directory.CreateDirectory(LocalAiPaths.DiffusionModelsPath);
    }

    public void Dispose()
    {
        try { LocalAiPaths.ClearMediaCheckpointOverride("image"); } catch (IOException) { }
        _rootScope.Dispose();
        PaRuXDataRoot.UseForTests(_previousDataRoot);
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void WriteSafetensors(string path, params string[] tensorNames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var entries = tensorNames.Select((name, i) =>
            "\"" + name + "\":{\"dtype\":\"U8\",\"shape\":[1],\"data_offsets\":[" + i + "," + (i + 1) + "]}");
        byte[] header = Encoding.UTF8.GetBytes("{" + string.Join(",", entries) + "}");
        byte[] file = new byte[sizeof(ulong) + header.Length + tensorNames.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(0, sizeof(ulong)), (ulong)header.Length);
        header.CopyTo(file, sizeof(ulong));
        File.WriteAllBytes(path, file);
    }

    private static readonly string[] SdxlTensors =
    {
        "model.diffusion_model.input_blocks.0.0.weight",
        "conditioner.embedders.0.transformer.text_model.embeddings.position_embedding.weight",
        "conditioner.embedders.1.model.ln_final.bias",
        "first_stage_model.encoder.conv_in.weight"
    };

    private void InstallCompleteZImage()
    {
        WriteSafetensors(Path.Combine(LocalAiPaths.DiffusionModelsPath, "z_image_turbo_bf16.safetensors"),
            "noise_refiner.0.w", "context_refiner.0.w", "cap_embedder.0.w", "x_embedder.w");
        File.WriteAllBytes(Path.Combine(_modelsRoot, "text_encoders", "qwen_3_4b.safetensors"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(_modelsRoot, "vae", "ae.safetensors"), new byte[1024]);
    }

    /// <summary>Writes the saved selection as the app persists it. The public setter refuses files that are not on disk, but a
    /// selection saved earlier stays on disk after its model is deleted or moved: that stale state is what these tests reproduce.</summary>
    private static void WriteSavedOverride(string fileName) =>
        File.WriteAllText(Path.Combine(PaRuXDataRoot.Path, "media-checkpoint-overrides.json"),
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["image"] = fileName }));

    private ComfyCalibrationHarness Harness(Func<CancellationToken, Task<IAsyncDisposable?>>? acquire = null,
        Func<bool>? gamingActive = null) => new(new ComfyHarnessOptions
    {
        PythonExe = Path.Combine(_dir, "python.exe"),
        MainPy = Path.Combine(_dir, "main.py"),
        WorkingDirectory = _dir,
        DataRoot = Path.Combine(_dir, "cal-data"),
        ModelRoots = new[] { _modelsRoot }, AcquireGpu = acquire, IsGamingActive = gamingActive ?? (() => false)
    });

    [Fact]
    public void Selected_model_that_is_not_installed_is_refused_instead_of_silently_calibrating_the_default()
    {
        InstallCompleteZImage();
        WriteSavedOverride("sd_xl_base_1.0.safetensors");
        ComfyCalibrationHarness harness = Harness();

        Assert.Null(harness.ResolveCalibrationTarget());
        Assert.Contains("sd_xl_base_1.0.safetensors", harness.TargetRefusal, StringComparison.Ordinal);
        Assert.Contains("did not switch to a different model", harness.TargetRefusal, StringComparison.Ordinal);

        // Once the selection is cleared, the default (Z-Image) is calibrated and the refusal is gone.
        LocalAiPaths.ClearMediaCheckpointOverride("image");
        ComfyCalibrationHarness.CalibrationWorkflowTarget? target = harness.ResolveCalibrationTarget();
        Assert.Equal("z-image", target?.FamilyId);
        Assert.Null(harness.TargetRefusal);
    }

    [Fact]
    public void Selected_gguf_model_says_ComfyUI_GGUF_is_needed()
    {
        InstallCompleteZImage();
        WriteSavedOverride("z_image_turbo-Q4_K_M.gguf");
        ComfyCalibrationHarness harness = Harness();

        Assert.Null(harness.ResolveCalibrationTarget());
        Assert.Contains("ComfyUI-GGUF", harness.TargetRefusal, StringComparison.Ordinal);
    }

    [Fact]
    public void Selected_model_in_a_sub_folder_is_found_and_calibrated()
    {
        InstallCompleteZImage();
        WriteSafetensors(Path.Combine(LocalAiPaths.CheckpointsPath, "sdxl", "sd_xl_base_1.0.safetensors"), SdxlTensors);
        WriteSavedOverride("sd_xl_base_1.0.safetensors");

        ComfyCalibrationHarness.CalibrationWorkflowTarget? target = Harness().ResolveCalibrationTarget();

        Assert.NotNull(target);
        Assert.Equal("sdxl", target!.FamilyId);
        Assert.Equal("sd_xl_base_1.0.safetensors", target.MainFileName);
        Assert.EndsWith(Path.Combine("sdxl", "sd_xl_base_1.0.safetensors"), target.MainPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.Combine("sdxl", "sd_xl_base_1.0.safetensors"), target.MainLoaderName);
        Assert.Equal(target.MainLoaderName, target.Workflow["prompt"]!["1"]!["inputs"]!["ckpt_name"]!.GetValue<string>());
    }

    [Fact]
    public void A_file_in_the_models_folder_wins_over_a_same_named_copy_in_a_sub_folder()
    {
        WriteSafetensors(Path.Combine(LocalAiPaths.CheckpointsPath, "backup", "sd_xl_base_1.0.safetensors"), SdxlTensors);
        WriteSafetensors(Path.Combine(LocalAiPaths.CheckpointsPath, "sd_xl_base_1.0.safetensors"), SdxlTensors);
        WriteSavedOverride("sd_xl_base_1.0.safetensors");

        ComfyCalibrationHarness.CalibrationWorkflowTarget? target = Harness().ResolveCalibrationTarget();

        Assert.NotNull(target);
        Assert.Equal(Path.Combine(LocalAiPaths.CheckpointsPath, "sd_xl_base_1.0.safetensors"), target!.MainPath, ignoreCase: true);
    }

    [Fact]
    public void Selected_basename_with_two_nested_copies_never_chooses_one_silently()
    {
        foreach (string sub in new[] { "first", "second" })
            WriteSafetensors(Path.Combine(LocalAiPaths.CheckpointsPath, sub, "sd_xl_base_1.0.safetensors"), SdxlTensors);
        WriteSavedOverride("sd_xl_base_1.0.safetensors");

        ComfyCalibrationHarness harness = Harness();
        Assert.Null(harness.ResolveCalibrationTarget());
        Assert.Contains("did not switch to a different model", harness.TargetRefusal, StringComparison.Ordinal);
    }

    [Fact]
    public void Runtime_loader_must_confirm_the_exact_path_not_a_name_collision()
    {
        Assert.Equal(@"sdxl\model.safetensors", ComfyCalibrationHarness.MatchCalibrationLoaderName(
            [@"backup\model.safetensors", @"sdxl\model.safetensors"], "sdxl/model.safetensors"));
        Assert.Null(ComfyCalibrationHarness.MatchCalibrationLoaderName(["backup/model.safetensors"], "model.safetensors"));
        Assert.Null(ComfyCalibrationHarness.MatchCalibrationLoaderName(
            ["sdxl/model.safetensors", "sdxl/Model.safetensors"], "sdxl/model.safetensors"));
        Assert.Null(ComfyCalibrationHarness.MatchCalibrationLoaderName(null, "model.safetensors"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changed_checkpoint_or_companion_never_acquires_gpu_for_a_stale_calibration(bool companion)
    {
        InstallCompleteZImage();
        int acquisitions = 0;
        var harness = Harness(_ => { acquisitions++; return Task.FromResult<IAsyncDisposable?>(null); });
        var target = Assert.IsType<ComfyCalibrationHarness.CalibrationWorkflowTarget>(harness.ResolveCalibrationTarget());
        string witness = Assert.IsType<string>(ComfyCalibrationHarness.TargetWitness(target));
        var snap = new ComfyEngineSnapshot("hw", "comfy", "torch", "model", "label",
            default!, default!, default!, ComfyCapabilities.None) { CalibrationTargetWitness = witness };

        string file = companion ? target.TextEncoderPath! : target.MainPath;
        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddMinutes(-5));
        Assert.NotEqual(witness, ComfyCalibrationHarness.TargetWitness(target));

        await Assert.ThrowsAsync<ComfyCalibrationTargetChangedException>(() => harness.RunAsync([], 0, default, snap));
        Assert.Equal(0, acquisitions);
    }

    [Fact]
    public void Workflow_change_changes_the_target_witness_without_changing_model_bytes()
    {
        InstallCompleteZImage();
        var target = Assert.IsType<ComfyCalibrationHarness.CalibrationWorkflowTarget>(Harness().ResolveCalibrationTarget());
        string witness = Assert.IsType<string>(ComfyCalibrationHarness.TargetWitness(target));
        target.Workflow["fixture-change"] = "different graph";
        Assert.NotEqual(witness, ComfyCalibrationHarness.TargetWitness(target));
    }

    [Fact]
    public async Task Unusable_work_directory_never_acquires_or_evicts_the_gpu()
    {
        InstallCompleteZImage();
        string data = Directory.CreateDirectory(Path.Combine(_dir, "cal-data")).FullName;
        File.WriteAllText(Path.Combine(data, "output"), "not a directory");
        int acquisitions = 0;
        var harness = Harness(_ => { acquisitions++; return Task.FromResult<IAsyncDisposable?>(null); });

        await Assert.ThrowsAnyAsync<IOException>(() => harness.RunAsync([], 0, default));

        Assert.Equal(0, acquisitions);
    }

    [Fact]
    public async Task Cancellation_while_acquiring_disposes_the_lease_before_starting_any_process()
    {
        InstallCompleteZImage();
        using var cts = new CancellationTokenSource();
        var lease = new TestGpuLease();
        var harness = Harness(_ =>
        {
            cts.Cancel();
            return Task.FromResult<IAsyncDisposable?>(lease);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.RunAsync([], 0, cts.Token));

        Assert.Equal(1, lease.Disposals);
    }

    [Fact]
    public async Task Configured_coordinator_cannot_start_a_calibration_without_a_lease()
    {
        InstallCompleteZImage();
        var harness = Harness(_ => Task.FromResult<IAsyncDisposable?>(null));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.RunAsync([], 0, default));

        Assert.Contains("could not acquire its GPU lease", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gaming_refuses_calibration_inspection_comparison_and_candidates_before_work()
    {
        int acquisitions = 0;
        var harness = Harness(_ => { acquisitions++; return Task.FromResult<IAsyncDisposable?>(null); }, () => true);

        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() => harness.InspectAsync(default));
        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() => harness.CompareAsync("first", "second", default));
        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() => harness.RunAsync([], 0, default));

        Assert.Equal(0, acquisitions);
        Assert.False(Directory.Exists(Path.Combine(_dir, "cal-data")));
    }

    [Fact]
    public async Task Gaming_started_by_gpu_acquisition_disposes_the_lease_before_the_sampler()
    {
        InstallCompleteZImage();
        bool gamingActive = false;
        var lease = new TestGpuLease();
        var harness = Harness(_ =>
        {
            gamingActive = true;
            return Task.FromResult<IAsyncDisposable?>(lease);
        }, () => gamingActive);

        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() => harness.RunAsync([], 0, default));

        Assert.Equal(1, lease.Disposals);
    }

    [Fact]
    public async Task Gaming_scope_cancellation_during_gpu_acquisition_returns_a_typed_refusal()
    {
        InstallCompleteZImage();
        using var gaming = new GamingChildScope("calibration fixture", () => false, registry: null);
        using var scope = GamingChildGate.UseForCurrentFlow(gaming);
        var lease = new TestGpuLease();
        var harness = Harness(token =>
        {
            Assert.True(gaming.StopForGaming());
            Assert.True(token.IsCancellationRequested);
            return Task.FromResult<IAsyncDisposable?>(lease);
        });

        await Assert.ThrowsAsync<UnavailableDuringGamingException>(() => harness.RunAsync([], 0, default));

        Assert.Equal(1, lease.Disposals);
        Assert.Equal(0, gaming.TrackedCount);
    }

    private sealed class TestGpuLease : IAsyncDisposable
    {
        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void Prompt_rejection_keeps_the_node_error_detail_instead_of_clipping_it()
    {
        string body = """
            {"error":{"type":"prompt_outputs_failed_validation","message":"Prompt outputs failed validation","details":"","extra_info":{}},
             "node_errors":{"1":{"errors":[{"type":"value_not_in_list","message":"Value not in list",
               "details":"unet_name: 'qwen_image_2.1_bf16.safetensors' not in ['z_image_turbo_bf16.safetensors']",
               "extra_info":{"input_name":"unet_name"}}],"dependent_outputs":["9"],"class_type":"UNETLoader"}}}
            """ + new string(' ', 600);

        string text = ComfyCalibrationHarness.DescribePromptRejection(body);

        Assert.Contains("Prompt outputs failed validation", text, StringComparison.Ordinal);
        Assert.Contains("node 1 UNETLoader.unet_name: value_not_in_list", text, StringComparison.Ordinal);
        Assert.Contains("qwen_image_2.1_bf16.safetensors' not in", text, StringComparison.Ordinal);
        Assert.Equal("not json at all", ComfyCalibrationHarness.DescribePromptRejection("not json at all"));
    }

    [Fact]
    public void Combo_values_are_read_from_legacy_and_current_ComfyUI_input_shapes()
    {
        JsonNode legacy = JsonNode.Parse("""[["a.safetensors","sub\\b.safetensors"],{"tooltip":"x"}]""")!;
        JsonNode current = JsonNode.Parse("""["COMBO",{"options":["a.safetensors","c.gguf"],"tooltip":"x"}]""")!;
        JsonNode notAList = JsonNode.Parse("""["INT",{"default":1}]""")!;

        Assert.Equal(new[] { "a.safetensors", "sub\\b.safetensors" }, ComfyCalibrationHarness.ComboValues(legacy));
        Assert.Equal(new[] { "a.safetensors", "c.gguf" }, ComfyCalibrationHarness.ComboValues(current));
        Assert.Null(ComfyCalibrationHarness.ComboValues(notAList));
        Assert.Null(ComfyCalibrationHarness.ComboValues(null));
    }
}
