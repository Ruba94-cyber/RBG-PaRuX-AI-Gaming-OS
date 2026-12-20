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

    [Theory]
    [InlineData(0, 7, 9, false)]
    [InlineData(1, 0, 0, false)]
    [InlineData(1, 7, 9, true)]
    [InlineData(2, 7, 9, false)]
    [InlineData(1, 8, 9, false)]
    [InlineData(1, 7, 8, false)]
    public void Volume_and_all_128_file_id_bits_must_match_independently_of_the_byte_pin(
        int volume, int low, int high, bool expected)
    {
        var original = new ExactCandidateFileId(1, 7, 9);
        var observed = new ExactCandidateFileId((ulong)volume, (ulong)low, (ulong)high);
        Assert.Equal(expected, ExactCandidateFileId.Same(original, observed));
        Assert.False(ExactCandidateFileId.Same(null, null));
        TextLaunchBinding launch = Launch(Model);
        var proof = Assert.IsType<ExactTextModelProof>(ExactTextModelProof.Create(launch, Model, Model, Sha, original));
        Assert.Equal(expected, proof.Matches(launch, Model, Model, Sha, observed));
        var old = Assert.IsType<ExactTextModelProof>(ExactTextModelProof.Create(launch, Model, Model, Sha));
        Assert.False(old.Matches(launch, Model, Model, Sha, original));
        Assert.True(old.Matches(launch, Model, Model, Sha));
    }

    [Fact]
    public void Windows_file_handles_distinguish_same_size_same_time_files_or_report_unsupported()
    {
        string directory = Directory.CreateTempSubdirectory("parux-held-test-").FullName;
        try
        {
            string path = Path.Combine(directory, "fixture.gguf");
            string other = Path.Combine(directory, "other.gguf");
            File.WriteAllText(path, "same bytes");
            File.WriteAllText(other, "same bytes");
            File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(path));
            string hardlink = Path.Combine(directory, "hardlink.gguf");
            if (OperatingSystem.IsWindows()) Assert.True(CreateHardLink(hardlink, path, IntPtr.Zero));
            using FileStream held = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using FileStream reopened = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using FileStream equalBytes = new(other, FileMode.Open, FileAccess.Read, FileShare.Read);
            var expected = ExactCandidateFileCustody.Read(held, path);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Null(expected);
                return;
            }
            Assert.NotNull(expected);
            Assert.True(ExactCandidateFileId.Same(expected, ExactCandidateFileCustody.Read(reopened, path)));
            Assert.False(ExactCandidateFileId.Same(expected, ExactCandidateFileCustody.Read(equalBytes, other)));
            Assert.Null(ExactCandidateFileCustody.Read(equalBytes, path));
            Assert.True(ExactCandidateFileCustody.MatchesPair(held, reopened, path, expected.Value));
            Assert.False(ExactCandidateFileCustody.MatchesPair(held, equalBytes, path, expected.Value));
            using FileStream sameObject = new(hardlink, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.True(ExactCandidateFileId.Same(expected, ExactCandidateFileCustody.Read(sameObject, hardlink)));
            Assert.False(ExactCandidateFileCustody.MatchesPair(held, sameObject, path, expected.Value));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr security);

    [Fact]
    public void Standard_spawn_and_proof_use_the_held_file_guard_without_changing_other_loaders()
    {
        string runtime = ReadServerSource("RuntimeManagerService.cs");
        string manager = ReadServerSource("LocalAiProcessManager.cs");
        int held = runtime.IndexOf("EnsureFreshExactCandidateLoadedHeldAsync(", runtime.IndexOf("The same fresh exact load", StringComparison.Ordinal), StringComparison.Ordinal);
        int acquire = runtime.IndexOf("await using FileStream? nativeHeld", held, StringComparison.Ordinal);
        int drain = runtime.IndexOf("await PrepareExclusiveTextTransitionAsync", held, StringComparison.Ordinal);
        int start = runtime.IndexOf("StartFreshExactTextModelAsync(", held, StringComparison.Ordinal);
        int final = runtime.IndexOf("ExactCandidateFileCustody.MatchesPair(", start, StringComparison.Ordinal);
        int publish = runtime.IndexOf("TryRecordExactTextModelIdentity(", start, StringComparison.Ordinal);
        Assert.True(held >= 0 && acquire > held && drain > acquire && start > drain && final > start && publish > final);
        Assert.Contains("""normalizedRole == "standard" && !CorporateMode.IsActive""", runtime[held..acquire]);
        int launchCore = manager.IndexOf("private async Task<RuntimeResult> LaunchAndWaitCoreAsync(", StringComparison.Ordinal);
        int credentials = manager.IndexOf("ManagedRuntimeCredentials.BeginTextLaunch(", launchCore, StringComparison.Ordinal);
        int launch = manager.IndexOf("process.Start();", launchCore, StringComparison.Ordinal);
        int guard = manager[launchCore..credentials].LastIndexOf("await exactCandidateAdmission(ct)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && credentials > launchCore + guard && launch > credentials);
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
