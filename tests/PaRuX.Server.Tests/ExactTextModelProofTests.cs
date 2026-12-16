using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExactTextModelProofTests
{
    private static readonly string Model = Path.GetFullPath("fixture.gguf");
    private static readonly string Sha = new('a', 64);
    private static readonly ExpectedPeerIdentity Peer = new(1234, 5678, Path.GetFullPath("fixture-runtime.exe"));

    private static TextLaunchBinding Launch(string path) => new(Peer,
        TextLaunchDescriptor.Create("text-vulkan", ["--model", path, "--host", "127.0.0.1"], null).Descriptor);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Post_hash_publication_never_uses_an_equal_replacement_launch(bool replace)
    {
        TextLaunchBinding expected = Launch(Model);
        TextLaunchBinding current = expected;
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ExactTextModelProof?> FinishAfterHashAsync()
        {
            await resume.Task;
            return ExactTextModelProof.CreateForCurrentLaunch(expected, current, Model, Model, Sha);
        }

        Task<ExactTextModelProof?> verification = FinishAfterHashAsync();
        if (replace) current = new(Peer, expected.Descriptor);
        resume.SetResult();

        ExactTextModelProof? proof = await verification;
        if (replace) Assert.Null(proof);
        else Assert.Equal(Sha, Assert.IsType<ExactTextModelProof>(proof).DigestFor(expected));
    }

    [Fact]
    public void A_cleared_launch_cannot_accept_a_new_scoped_proof()
    {
        TextLaunchBinding expected = Launch(Model);
        Assert.Null(ExactTextModelProof.CreateForCurrentLaunch(expected, null, Model, Model, Sha));
    }

    [Fact]
    public void Fresh_scoped_candidate_uses_the_start_receipt_and_only_its_exact_cleanup()
    {
        string manager = ReadServerSource("LocalAiProcessManager.cs");
        string runtime = ReadServerSource("RuntimeManagerService.cs");
        Assert.Contains("? RecordTextLaunchIdentity(process.Id, launchDescriptor", manager, StringComparison.Ordinal);
        Assert.Contains("{ OwnedTextLaunch = ownedTextLaunch }", manager, StringComparison.Ordinal);
        Assert.Contains("result with { Message = result.Message + contextNotice + fallbackNotice }", manager, StringComparison.Ordinal);
        Assert.Contains("return gpuResult with", manager, StringComparison.Ordinal);
        Assert.DoesNotContain("new RuntimeResult(true, gpuResult.Message", manager, StringComparison.Ordinal);

        int start = runtime.IndexOf("internal async Task<RuntimeLoadResult> EnsureFreshExactCandidateLoadedHeldAsync(", StringComparison.Ordinal);
        int launched = runtime.IndexOf("ownedLaunch = launched.OwnedTextLaunch;", start, StringComparison.Ordinal);
        int end = runtime.IndexOf("private static async Task<bool> MatchesExpectedHashAsync", launched, StringComparison.Ordinal);
        Assert.True(start >= 0 && launched > start && end > launched);
        string postLoad = runtime[launched..end];
        Assert.Contains("TryRecordExactTextModelIdentity(ownedLaunch,", postLoad, StringComparison.Ordinal);
        Assert.Contains("TryStopFailedScopedTextLaunchAsync(ownedLaunch)", postLoad, StringComparison.Ordinal);
        Assert.DoesNotContain("_process.StopText()", postLoad, StringComparison.Ordinal);
        Assert.DoesNotContain("IsExactCandidateActiveAsync(", postLoad, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fixture-00001-of-00002.gguf", false)]
    [InlineData("fixture-00002-of-00002.gguf", false)]
    [InlineData("fixture-00001-OF-00002.GGUF", false)]
    [InlineData("mmproj-fixture.gguf", false)]
    [InlineData("fixture-draft.gguf", false)]
    [InlineData("fixture-MTP.gguf", false)]
    [InlineData("fixture.safetensors", false)]
    [InlineData("fixture-2-of-3.Q4_K_M.gguf", true)]
    [InlineData("fixture.GGUF", true)]
    public void Known_multi_file_or_non_primary_names_cannot_prove_exact_single_GGUF_bytes(string leaf, bool eligible)
    {
        string path = Path.GetFullPath(leaf);
        TextLaunchBinding launch = Launch(path);
        // The generic launch descriptor is not model-byte evidence and is also
        // used by ordinary paths that may refer to a split set.
        Assert.NotNull(launch.Descriptor);
        Assert.Equal(eligible, ExactTextModelProof.Create(launch, path, path, Sha) is not null);
        Assert.Equal(eligible, ExactTextModelProof.CreateForCurrentLaunch(launch, launch, path, path, Sha) is not null);
    }

    [Fact]
    public void Exact_path_checks_precede_coordinator_or_runtime_actions_and_leave_manual_launch_unchanged()
    {
        const string gate = "if (!ExactTextModelProof.IsEligibleAbsolutePath(filePath))";
        string runtime = ReadServerSource("RuntimeManagerService.cs");
        int begin = runtime.IndexOf("internal async Task<RuntimeLoadResult> EnsureFreshExactCandidateLoadedAsync(", StringComparison.Ordinal);
        int held = runtime.IndexOf("internal async Task<RuntimeLoadResult> EnsureFreshExactCandidateLoadedHeldAsync(", StringComparison.Ordinal);
        Assert.True(begin >= 0 && held > begin);
        string publicPath = runtime[begin..held];
        int publicGuard = publicPath.IndexOf(gate, StringComparison.Ordinal);
        Assert.True(publicGuard >= 0 && publicGuard < publicPath.IndexOf(".AcquireAsync(", StringComparison.Ordinal));
        int drain = runtime.IndexOf("await PrepareExclusiveTextTransitionAsync", held, StringComparison.Ordinal);
        Assert.True(drain > held);
        Assert.Contains(gate, runtime[held..drain]);

        string local = ReadServerSource("LocalAiProcessManager.cs");
        Assert.Contains("adapterPaths, freshExact: false, ct);", local);
        int fresh = local.IndexOf("internal Task<RuntimeResult> StartFreshExactTextModelAsync(", StringComparison.Ordinal);
        int launch = local.IndexOf("freshExact: true", fresh, StringComparison.Ordinal);
        Assert.True(fresh >= 0 && launch > fresh);
        Assert.Contains("ExactTextModelProof.IsEligibleAbsolutePath(modelPath)", local[fresh..launch]);
        int plan = local.IndexOf("internal async Task<FreshExactTextLaunchPlan> PlanFreshExactTextLaunchDetailsAsync(", StringComparison.Ordinal);
        int gpu = local.IndexOf("await HasHeavyGpuAsync", plan, StringComparison.Ordinal);
        Assert.True(plan >= 0 && gpu > plan);
        Assert.Contains("ExactTextModelProof.IsEligibleAbsolutePath(modelPath)", local[plan..gpu]);
        Assert.Contains("IsSingleSpeedModelFile(string name) => ExactTextModelProof.IsEligibleManagedFileName(name);",
            ReadServerSource("CandidateEvidenceService.cs"));
    }

    private static string ReadServerSource(string name)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, "src", "PaRuX.Server", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new InvalidOperationException("The repository source is required for this wiring contract.");
    }

    [Fact]
    public void Proof_needs_the_actual_bound_launch_and_exact_absolute_file()
    {
        TextLaunchBinding current = Launch(Model);
        string other = Path.GetFullPath("other.gguf");
        Assert.Null(ExactTextModelProof.Create(null, Model, Model, Sha));
        Assert.Null(ExactTextModelProof.Create(new(Peer, null), Model, Model, Sha));
        Assert.Null(ExactTextModelProof.Create(current, other, other, Sha));
        Assert.Null(ExactTextModelProof.Create(current, Model, other, Sha));
        Assert.Null(ExactTextModelProof.Create(current, "fixture.gguf", Model, Sha));
        Assert.Null(ExactTextModelProof.Create(current, Model, Model, "unverified"));
        var result = Assert.IsType<ExactTextModelProof>(ExactTextModelProof.Create(current, Model, Model, Sha));
        Assert.True(result.Matches(current, Model, Model, Sha));
        Assert.False(result.Matches(new(Peer, current.Descriptor), Model, Model, Sha));
        Assert.False(result.Matches(null, Model, Model, Sha));
        Assert.False(result.Matches(current, other, Model, Sha));
        Assert.False(result.Matches(current, Model, other, Sha));
        Assert.False(result.Matches(current, Model, Model, new string('b', 64)));
    }
}
