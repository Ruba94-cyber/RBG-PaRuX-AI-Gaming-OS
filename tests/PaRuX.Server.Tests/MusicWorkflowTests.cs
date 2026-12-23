using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>The ACE-Step 1.5 workflow PaRuX submits to ComfyUI for music, built and validated without a GPU.</summary>
public sealed class MusicWorkflowTests
{
    private static JsonObject Nodes(JsonObject workflow) => workflow["prompt"]!.AsObject();

    private static JsonObject Node(JsonObject workflow, string classType) =>
        Nodes(workflow).Select(p => p.Value!.AsObject()).Single(n => (string?)n["class_type"] == classType);

    [Theory]
    [InlineData("reviewed", "reviewed", true, true, 2)]
    [InlineData("replacement", "reviewed", true, false, 1)]
    [InlineData("reviewed", "replacement", true, false, 2)]
    [InlineData("reviewed", null, true, false, 2)]
    [InlineData("reviewed", "reviewed", false, false, 1)]
    public void Held_music_receipt_requires_same_reviewed_identity_and_pinned_bytes(string before, string? after,
        bool correctDigest, bool accepted, int expectedObservations)
    {
        byte[] bytes = [1, 2, 3];
        byte[] pinned = correctDigest ? bytes : [1, 2, 4];
        var asset = new LocalDepthAsset("music", bytes.Length,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pinned)), IsLfs: true);
        using var input = new MemoryStream(bytes, writable: false);
        int observed = 0;
        string? receipt = LocalDepthPackStorage.VerifyHeldAsset(input, asset, "reviewed",
            () => observed++ == 0 ? before : after, CancellationToken.None);
        Assert.Equal(accepted ? "reviewed" : null, receipt);
        Assert.Equal(expectedObservations, observed);
        Assert.Equal(before == "replacement" ? 0L : bytes.Length, input.Position);
    }

    [Fact]
    public void Cancellation_after_reading_the_held_file_cannot_issue_a_receipt()
    {
        byte[] bytes = [1, 2, 3];
        var asset = new LocalDepthAsset("music", bytes.Length,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), IsLfs: true);
        using var input = new MemoryStream(bytes, writable: false);
        using var cancelled = new CancellationTokenSource();
        int observed = 0;
        Assert.Throws<OperationCanceledException>(() => LocalDepthPackStorage.VerifyHeldAsset(input, asset, "reviewed",
            () =>
            {
                if (++observed == 2) cancelled.Cancel();
                return "reviewed";
            }, cancelled.Token));
        Assert.Equal(2, observed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Music_verification_reads_the_exact_pinned_bytes_without_modifying_them(bool correctDigest)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-music-proof-");
        try
        {
            string path = Path.Combine(temp.FullName, MusicWorkflow.CheckpointFileName);
            byte[] expected = [1, 2, 3];
            byte[] installed = correctDigest ? expected : [4, 5, 6];
            await File.WriteAllBytesAsync(path, installed);
            string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
            string? stamp = MusicService.ReadCheckpointVerificationStamp(path, expected.Length);
            Assert.NotNull(stamp);
            if (correctDigest)
                Assert.Equal(stamp, await MusicService.VerifyInstalledCheckpointAsync(path, expected.Length, sha, stamp, CancellationToken.None));
            else
                Assert.Contains("did not match the reviewed local file and its pinned digest", (await Assert.ThrowsAsync<IOException>(() =>
                    MusicService.VerifyInstalledCheckpointAsync(path, expected.Length, sha, stamp, CancellationToken.None))).Message);
            Assert.Equal(installed, await File.ReadAllBytesAsync(path));
            Assert.Single(Directory.GetFiles(temp.FullName));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task Music_verification_refuses_changed_inventory_and_preserves_a_cancelled_file()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-music-drift-");
        try
        {
            string path = Path.Combine(temp.FullName, MusicWorkflow.CheckpointFileName);
            byte[] bytes = [1, 2, 3];
            await File.WriteAllBytesAsync(path, bytes);
            string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            string? stamp = MusicService.ReadCheckpointVerificationStamp(path, bytes.Length);
            Assert.NotNull(stamp);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-5));
            // Windows verifies through one held handle, so a changed file and a wrong digest share the refusal.
            Assert.Contains("did not match the reviewed local file and its pinned digest", (await Assert.ThrowsAsync<IOException>(() =>
                MusicService.VerifyInstalledCheckpointAsync(path, bytes.Length, sha, stamp, CancellationToken.None))).Message);
            string? current = MusicService.ReadCheckpointVerificationStamp(path, bytes.Length);
            Assert.NotNull(current);
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                MusicService.VerifyInstalledCheckpointAsync(path, bytes.Length, sha, current, stopped.Token));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void The_graph_wires_checkpoint_text_encoder_sampler_decoder_and_a_flac_save()
    {
        var request = new MusicGenerateRequest { Prompt = "Warm acoustic folk, fingerpicked guitar", Lyrics = "[Verse]\nla la", DurationSeconds = 45, Bpm = 96, Language = "it", KeyScale = "G major" };

        JsonObject workflow = MusicWorkflow.Build(request, seed: 77, MusicWorkflow.CheckpointFileName);

        JsonObject text = Node(workflow, "TextEncodeAceStepAudio1.5");
        Assert.Equal("Warm acoustic folk, fingerpicked guitar", (string?)text["inputs"]!["tags"]);
        Assert.Equal("[Verse]\nla la", (string?)text["inputs"]!["lyrics"]);
        Assert.Equal(77, (long)text["inputs"]!["seed"]!);
        Assert.Equal(96, (int)text["inputs"]!["bpm"]!);
        Assert.Equal(45.0, (double)text["inputs"]!["duration"]!);
        Assert.Equal("it", (string?)text["inputs"]!["language"]);
        Assert.Equal("G major", (string?)text["inputs"]!["keyscale"]);
        Assert.Equal(MusicWorkflow.CheckpointFileName, (string?)Node(workflow, "CheckpointLoaderSimple")["inputs"]!["ckpt_name"]);
        Assert.Equal(45.0, (double)Node(workflow, "EmptyAceStep1.5LatentAudio")["inputs"]!["seconds"]!);
        Assert.Equal(77, (long)Node(workflow, "KSampler")["inputs"]!["seed"]!);
        Assert.Equal("flac", (string?)Node(workflow, "SaveAudioAdvanced")["inputs"]!["format"]);
        Assert.StartsWith("audio/", (string?)Node(workflow, "SaveAudioAdvanced")["inputs"]!["filename_prefix"]);
    }

    [Fact]
    public void Checkpoint_inventory_distinguishes_absent_and_wrong_size_without_altering_existing_files()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-music-inventory-");
        try
        {
            string path = Path.Combine(temp.FullName, MusicWorkflow.CheckpointFileName);
            Assert.Equal(MusicCheckpointInventory.Missing, MusicService.InspectCheckpoint(path, 3));
            byte[] original = [1, 2, 3];
            File.WriteAllBytes(path, original);
            Assert.Equal(MusicCheckpointInventory.ExpectedSize, MusicService.InspectCheckpoint(path, 3));
            Assert.Equal(MusicCheckpointInventory.Unusable, MusicService.InspectCheckpoint(path, 4));
            Assert.Equal(MusicCheckpointInventory.Unusable, MusicService.InspectCheckpoint(temp.FullName, 3));
            Assert.Equal(original, File.ReadAllBytes(path));
            if (!OperatingSystem.IsWindows())
            {
                string link = Path.Combine(temp.FullName, "linked.safetensors");
                File.CreateSymbolicLink(link, path);
                Assert.Equal(MusicCheckpointInventory.Unusable, MusicService.InspectCheckpoint(link, 3));
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Every_link_points_at_an_existing_node()
    {
        JsonObject workflow = MusicWorkflow.Build(new MusicGenerateRequest { Prompt = "x" }, 1, MusicWorkflow.CheckpointFileName);
        JsonObject nodes = Nodes(workflow);

        foreach (var node in nodes)
            foreach (var input in node.Value!["inputs"]!.AsObject())
                if (input.Value is JsonArray link)
                    Assert.True(nodes.ContainsKey((string)link[0]!), node.Key + "." + input.Key + " -> " + link[0]);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(30, 30)]
    [InlineData(9999, 240)]
    public void Duration_is_clamped_to_what_the_model_handles(double asked, double expected)
    {
        Assert.Equal(expected, MusicWorkflow.NormalizeDuration(asked));
    }

    [Fact]
    public void Unknown_language_or_key_fall_back_to_safe_values_and_text_is_bounded()
    {
        var request = new MusicGenerateRequest
        {
            Prompt = new string('a', 5000), Lyrics = new string('b', 9000), Language = "klingon", KeyScale = "H sharp", Bpm = 9999
        };

        JsonObject workflow = MusicWorkflow.Build(request, 5, MusicWorkflow.CheckpointFileName);
        JsonObject inputs = Node(workflow, "TextEncodeAceStepAudio1.5")["inputs"]!.AsObject();

        Assert.Equal("en", (string?)inputs["language"]);
        Assert.Equal("C major", (string?)inputs["keyscale"]);
        Assert.Equal(220, (int)inputs["bpm"]!);
        Assert.True(((string)inputs["tags"]!).Length <= MusicWorkflow.MaxTagsLength);
        Assert.True(((string)inputs["lyrics"]!).Length <= MusicWorkflow.MaxLyricsLength);
    }

    [Fact]
    public void An_empty_prompt_is_refused_before_anything_is_queued()
    {
        Assert.Throws<InvalidDataException>(() =>
            MusicWorkflow.Build(new MusicGenerateRequest { Prompt = "   " }, 1, MusicWorkflow.CheckpointFileName));
    }

    [Fact]
    public void Instrumental_requests_send_the_instrumental_lyrics_marker_instead_of_an_empty_string()
    {
        JsonObject workflow = MusicWorkflow.Build(new MusicGenerateRequest { Prompt = "lofi beat", Lyrics = "" }, 1, MusicWorkflow.CheckpointFileName);

        Assert.Equal("[Instrumental]", (string?)Node(workflow, "TextEncodeAceStepAudio1.5")["inputs"]!["lyrics"]);
    }
}

public sealed class MusicOutputLookupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-music-" + Guid.NewGuid().ToString("N"));
    private readonly IDisposable _root;

    public MusicOutputLookupTests()
    {
        Directory.CreateDirectory(_dir);
        _root = LocalAiPaths.UseRootForTests(_dir);
    }

    public void Dispose()
    {
        _root.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static readonly Guid OutputId = Guid.Parse("75F54C3A-CECE-4F36-AD88-B3CA5233AAF8");
    private static string CurrentName => MusicWorkflow.OutputPrefix(OutputId) + "_00001.flac";

    private System.Text.Json.JsonElement Entry(string subfolder, string file, string type = "output",
        string node = MusicWorkflow.OutputNodeId, bool duplicate = false)
    {
        var row = new { filename = file, subfolder, type };
        return System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            outputs = new Dictionary<string, object> { [node] = new { audio = duplicate ? new[] { row, row } : new[] { row } } }
        });
    }

    private string? Find(System.Text.Json.JsonElement entry) =>
        MusicService.FirstAudioOutput(entry, OutputId, LocalAiPaths.ComfyOutputRoot);

    [Fact]
    public void The_fixed_save_node_returns_only_the_flac_with_this_runs_identity()
    {
        string dir = Path.Combine(LocalAiPaths.ComfyOutputRoot, MusicWorkflow.OutputFolder);
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, CurrentName);
        File.WriteAllBytes(file, "fLaCfixture"u8.ToArray());

        Assert.Equal(Path.GetFullPath(file), Find(Entry("audio", CurrentName)));
        Assert.Null(Find(Entry("audio", CurrentName, node: "another-node")));
        Assert.Null(Find(Entry("audio", CurrentName, duplicate: true)));
        string olderSong = MusicWorkflow.OutputPrefix(Guid.NewGuid()) + "_00001.flac";
        File.WriteAllBytes(Path.Combine(dir, olderSong), "fLaCfixture"u8.ToArray());
        Assert.Null(Find(Entry("audio", olderSong)));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("audio/../audio")]
    [InlineData("another-folder")]
    public void Noncanonical_output_folders_are_not_accepted(string subfolder)
    {
        Directory.CreateDirectory(Path.Combine(LocalAiPaths.ComfyOutputRoot, "audio"));
        File.WriteAllBytes(Path.Combine(LocalAiPaths.ComfyOutputRoot, "audio", CurrentName), "fLaCfixture"u8.ToArray());
        Assert.Null(Find(Entry(subfolder, CurrentName)));
    }

    [Fact]
    public void Temp_outputs_and_not_yet_written_files_are_ignored()
    {
        Assert.Null(Find(Entry("audio", CurrentName)));
        Assert.Null(Find(Entry("audio", CurrentName, "temp")));
    }

    [Fact]
    public async Task Read_checks_the_flac_envelope_and_returns_only_the_existing_bounded_local_file()
    {
        string root = LocalAiPaths.ComfyOutputRoot;
        string folder = Path.Combine(root, MusicWorkflow.OutputFolder);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, CurrentName);
        byte[] expected = MusicFlacEnvelopeTests.RealMono();
        File.WriteAllBytes(path, expected);
        var (bytes, info) = await MusicService.ReadLocalAudioAsync(path, root, CancellationToken.None);
        Assert.Equal(expected, bytes);
        Assert.Equal(0.05, info.DeclaredDurationSeconds);
        File.WriteAllBytes(path, "fLaCfixture"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => MusicService.ReadLocalAudioAsync(path, root, CancellationToken.None));
        if (!OperatingSystem.IsWindows())
        {
            string target = Path.Combine(_dir, "fixture.flac");
            File.WriteAllBytes(target, expected);
            File.Delete(path);
            File.CreateSymbolicLink(path, target);
            Assert.Null(Find(Entry("audio", CurrentName)));
            await Assert.ThrowsAsync<InvalidDataException>(() => MusicService.ReadLocalAudioAsync(path, root, CancellationToken.None));
        }
    }

    [Fact]
    public void Rebuilding_a_song_graph_keeps_the_same_output_identity()
    {
        var request = new MusicGenerateRequest { Prompt = "Calm instrumental" };
        var first = MusicWorkflow.Build(request, 5, MusicWorkflow.CheckpointFileName, OutputId);
        request.Lyrics = "A quiet song";
        var revised = MusicWorkflow.Build(request, 5, MusicWorkflow.CheckpointFileName, OutputId);
        string prefix = MusicWorkflow.OutputFolder + "/" + MusicWorkflow.OutputPrefix(OutputId);
        Assert.Equal(prefix, (string?)first["prompt"]![MusicWorkflow.OutputNodeId]!["inputs"]!["filename_prefix"]);
        Assert.Equal(prefix, (string?)revised["prompt"]![MusicWorkflow.OutputNodeId]!["inputs"]!["filename_prefix"]);
    }
}

public sealed class MusicLyricsTests
{
    [Fact]
    public void The_songwriting_prompt_names_the_language_the_structure_and_asks_for_lyrics_only()
    {
        string prompt = MusicLyrics.BuildPrompt("a song about the sea at night", "it");

        Assert.Contains("Italian", prompt);
        Assert.Contains("[Verse]", prompt);
        Assert.Contains("[Chorus]", prompt);
        Assert.Contains("a song about the sea at night", prompt);
        Assert.Contains("ONLY the lyrics", prompt);
    }

    [Fact]
    public void Model_output_is_cleaned_to_tagged_lyrics()
    {
        string raw = "Sure! Here are the lyrics:\n```\n[Verse]\nMoon on the water\nSilver and slow\n\n[Chorus]\nSing to the sea\n```\nHope you like it!";

        string lyrics = MusicLyrics.Clean(raw);

        Assert.StartsWith("[Verse]", lyrics);
        Assert.Contains("Sing to the sea", lyrics);
        Assert.DoesNotContain("```", lyrics);
        Assert.DoesNotContain("Hope you like it", lyrics);
        Assert.DoesNotContain("Sure!", lyrics);
    }

    [Fact]
    public void Untagged_output_gets_a_verse_tag_and_unusable_output_yields_an_instrumental()
    {
        Assert.StartsWith("[Verse]", MusicLyrics.Clean("Moon on the water\nSilver and slow"));
        Assert.Equal(string.Empty, MusicLyrics.Clean("   "));
        Assert.Equal(string.Empty, MusicLyrics.Clean("I cannot help with that."));
    }

    [Theory]
    [InlineData("instrumental lofi beat for studying", false)]
    [InlineData("an upbeat jingle without words", false)]
    [InlineData("una base strumentale rilassante", false)]
    [InlineData("a song about summer rain", true)]
    [InlineData("una canzone sul mare", true)]
    public void Only_requests_that_ask_for_a_song_get_lyrics_written(string request, bool expected)
    {
        Assert.Equal(expected, MusicLyrics.WantsLyrics(request));
    }
}
