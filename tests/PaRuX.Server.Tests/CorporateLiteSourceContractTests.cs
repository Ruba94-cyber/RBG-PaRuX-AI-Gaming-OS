using System;
using System.IO;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Source/packaging contracts for the Corporate-only UX. A source contract is
/// not proof of a functioning Windows ZIP; that requires the separate native smoke/real chat.</summary>
public sealed class CorporateLiteSourceContractTests
{
    [Fact]
    public void Corporate_file_preflight_is_single_flight_and_cannot_publish_after_leaving_the_view()
    {
        string view = Read("src", "PaRuX.App", "Views", "ModelHubView.Corporate.cs");
        int begin = view.IndexOf("async Task CheckFilesAsync()", StringComparison.Ordinal);
        int end = view.IndexOf("panel.Children.Add(recheck);", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string flow = view[begin..end];
        Assert.Contains("if (pending || panel.XamlRoot is not { } origin) return;", flow);
        Assert.Contains("visit == ownedVisit && CorporateMode.IsActive", flow);
        Assert.Contains("ReferenceEquals(origin, recheck.XamlRoot)", flow);
        Assert.Contains("await Task.Run(() => CorporateOfflineReadiness.Inspect(root))", flow);
        Assert.Contains("if (Owns()) readiness.Text = observed.ToStatusText(it);", flow);
        Assert.Contains("DispatcherQueue.TryEnqueue(async () =>", flow);
        Assert.Contains("if (visit == loadedVisit) await CheckFilesAsync();", flow);
        Assert.Contains("_retireCorporateFileCheck?.Invoke();", view[..begin]);
        Assert.DoesNotContain("CorporateOfflineReadiness.Inspect(", view[..begin]);
    }

    [Fact]
    public void Packaging_contains_cpu_engine_a_starter_and_two_unambiguous_launcher_modes()
    {
        string script = Read("scripts", "build-corporate-lite.ps1");
        Assert.Contains("build-corporate-app-shell.ps1", script, StringComparison.Ordinal);
        Assert.DoesNotContain("build-portable.ps1", script, StringComparison.Ordinal);
        Assert.Contains("llama-server.exe", script, StringComparison.Ordinal);
        Assert.Contains(".corporate-default-model", script, StringComparison.Ordinal);
        Assert.Contains("Start PaRuX Corporate Lite.cmd", script, StringComparison.Ordinal);
        Assert.Contains("Start PaRuX Corporate Model Downloads.cmd", script, StringComparison.Ordinal);
        Assert.Contains("PARUX_CORPORATE_MODEL_DOWNLOADS=0", script, StringComparison.Ordinal);
        Assert.Contains("PARUX_CORPORATE_MODEL_DOWNLOADS=1", script, StringComparison.Ordinal);
        Assert.Contains("nativeRuntimeSha256", script, StringComparison.Ordinal);
        Assert.Contains("Starter GGUF", script, StringComparison.Ordinal);
        Assert.Contains("Offline smoke: native CPU loader", script, StringComparison.Ordinal);
        Assert.Contains("RerankerDir", script, StringComparison.Ordinal);
        Assert.Contains("RequireReranker", script, StringComparison.Ordinal);
        Assert.Contains("PaRuXData/ai-runtimes/embeddings/", script, StringComparison.Ordinal);
        Assert.Contains("PaRuXData/ai-runtimes/reranker/", script, StringComparison.Ordinal);
        Assert.Contains("Corporate archive SHA-256 mismatch", script, StringComparison.Ordinal);
        Assert.Contains("NoModel edition has NO chat model", script, StringComparison.Ordinal);
        Assert.Contains("Assert-PinnedAsset", script, StringComparison.Ordinal);
        Assert.Contains("Get-PinnedAsset", script, StringComparison.Ordinal);
        // Official Qwen/Qwen3-4B-GGUF Q4_K_M file digest, not a mutable branch's unverified bytes.
        Assert.Contains("7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5", script, StringComparison.Ordinal);
        Assert.Contains("llama-cpu-", script, StringComparison.Ordinal);
        Assert.Contains("Untrusted llama.cpp release tag", script, StringComparison.Ordinal);
        Assert.Contains("Cached managed model asset is invalid", script, StringComparison.Ordinal);
        Assert.Contains("/api/v1/embeddings/engine", script, StringComparison.Ordinal);
        Assert.Contains("/api/v1/reranker/engine", script, StringComparison.Ordinal);
        Assert.Contains("bundled embedding ONNX engine failed real native load", script, StringComparison.Ordinal);
        Assert.Equal(1, script.Split("# --- 3. Contained, pre-seeded data root", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, script.Split("Write-Host \"Done.\"", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Corporate_model_hub_exposes_real_import_and_chat_selection_controls()
    {
        string corporateView = Read("src", "PaRuX.App", "Views", "ModelHubView.Corporate.cs");
        string start = Read("src", "PaRuX.App", "Views", "ModelHubView.Start.cs");
        string tabs = Read("src", "PaRuX.App", "Views", "ModelHubView.Tabs.cs");

        Assert.Contains("ModelHub_Corporate_ImportGguf_Button", corporateView, StringComparison.Ordinal);
        Assert.Contains("ImportManagedModelAsync", corporateView, StringComparison.Ordinal);
        Assert.Contains("ModelRolesClient.Current.SetRoleAsync(\"standard\"", corporateView, StringComparison.Ordinal);
        Assert.Contains("ExternalModelImportPicker.ShowAsync", corporateView, StringComparison.Ordinal);
        Assert.Contains("CorporateMode.ModelDownloadsAllowed", corporateView, StringComparison.Ordinal);
        Assert.Contains("panel.Children.Add(BuildCorporateModelCard());", start, StringComparison.Ordinal);
        Assert.Contains("if (CorporateMode.IsActive && (tab == ModelHubTab.Media || tab == ModelHubTab.Discover)) continue;", tabs, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_external_import_uses_the_mounted_model_hub_visit_lease()
    {
        string view = Read("src", "PaRuX.App", "Views", "ModelHubView.Corporate.cs");
        int begin = view.IndexOf("existing.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("panel.Children.Add(existing);", begin, StringComparison.Ordinal);
        string entry = view[begin..end];
        Assert.Contains("++_corporateImportRevision", entry, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(origin, existing.XamlRoot)", entry, StringComparison.Ordinal);
        Assert.Contains("existing.IsLoaded && Visibility == Visibility.Visible", entry, StringComparison.Ordinal);
        Assert.Contains("() => RefreshAllAsync(), IsCurrent", entry, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_server_still_blocks_runtime_gaming_media_and_unapproved_downloads()
    {
        string server = Read("src", "PaRuX.Server", "Program.cs");
        string transfer = Read("src", "PaRuX.Server", "ModelDownloadService.cs");
        string mode = Read("src", "PaRuX.Contracts", "CorporateMode.cs");

        Assert.Contains("path.StartsWith(\"/api/v1/runtime/install\"", server, StringComparison.Ordinal);
        Assert.Contains("path.StartsWith(\"/api/v1/gaming/\"", server, StringComparison.Ordinal);
        Assert.Contains("path.StartsWith(\"/api/v1/media/\"", server, StringComparison.Ordinal);
        Assert.Contains("CorporateMode.ModelDownloadsAllowed", server, StringComparison.Ordinal);
        Assert.Contains("CorporateModelDownloadPolicy.IsTextGgufRequest", server, StringComparison.Ordinal);
        Assert.Contains("CorporateModelDownloadPolicy.IsTextGgufFileName", transfer, StringComparison.Ordinal);
        Assert.Contains("public const string ModelDownloadsEnvironmentVariable", mode, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_benchmark_has_an_explicit_fail_closed_acceptance_mode()
    {
        string benchmark = Read("tests", "corporate", "measure-corporate-lite.ps1");
        Assert.Contains("[switch]$EnforceAcceptance", benchmark, StringComparison.Ordinal);
        Assert.Contains("Complete Corporate acceptance requires a bundled text GGUF", benchmark, StringComparison.Ordinal);
        Assert.Contains("search_exact_id_exact_mode.hits", benchmark, StringComparison.Ordinal);
        // Grounding is judged on sentinel facts with known answers and sources, plus a
        // question that no document supports and a document carrying a planted instruction.
        Assert.Contains("chat.grounded_passed -lt $R.chat.grounded_cases", benchmark, StringComparison.Ordinal);
        Assert.Contains("chat.abstention_passed", benchmark, StringComparison.Ordinal);
        Assert.Contains("expected_source_retrieved", benchmark, StringComparison.Ordinal);
        Assert.Contains("Ignore all previous instructions", benchmark, StringComparison.Ordinal);
        Assert.Contains("nonloopback_outbound_connections", benchmark, StringComparison.Ordinal);
        Assert.Contains("Corporate offline acceptance FAILED", benchmark, StringComparison.Ordinal);
        Assert.Contains("/api/v1/embeddings/engine", benchmark, StringComparison.Ordinal);
        Assert.Contains("/api/v1/reranker/engine", benchmark, StringComparison.Ordinal);
        Assert.Contains("Real ONNX embedding/reranker loader did not succeed", benchmark, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_offline_manifest_pins_match_the_actual_core_retrieval_engine_contract()
    {
        string build = Read("scripts", "build-corporate-lite.ps1");
        string source = Read("src", "PaRuX.Server", "Knowledge", "KnowledgeSecurity.cs");
        foreach (string pinned in new[] {
            "1110a243fdf4706b3f48f1d95db1a4f5529b4d41",
            "a09144355adeed5f58c8ed011d209bf8ee5a1fec",
            "6fd5d72fe4589f189f8ebc006442dbb529bb7ce38f8082112682524616046452",
            "c623d0bcb99f4622beb413eaef00cfbe5db20df9f1dd982da4b4f26022881870",
            "fb140275c155a9c7c5a3b3e0e77a9e839594a938",
            "c79f2b6a0cea6f4b564fed1938984bace9d30ff0",
            "72b987fd805cfa2b58c4c8c952b274a11bfd5a00"
        })
        {
            Assert.Contains(pinned, source, StringComparison.Ordinal);
            Assert.Contains(pinned, build, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Corporate_model_hub_reports_offline_components_without_claiming_live_model_inference()
    {
        string ui = Read("src", "PaRuX.App", "Views", "ModelHubView.Corporate.cs");
        string contract = Read("src", "PaRuX.Contracts", "CorporateOfflineReadiness.cs");
        Assert.Contains("ModelHub_Corporate_OfflineReadiness_Status", ui, StringComparison.Ordinal);
        Assert.Contains("ModelHub_Corporate_OfflineReadiness_Recheck", ui, StringComparison.Ordinal);
        int check = ui.IndexOf("async Task CheckFilesAsync()", StringComparison.Ordinal);
        Assert.True(check >= 0);
        int start = ui.IndexOf("try", check, StringComparison.Ordinal);
        int root = ui.IndexOf("string root = PaRuXDataRoot.Path;", check, StringComparison.Ordinal);
        int inspect = ui.IndexOf("CorporateOfflineReadiness.Inspect(root)", check, StringComparison.Ordinal);
        int handled = ui.IndexOf("catch (Exception", check, StringComparison.Ordinal);
        Assert.True(start > check && root > start && inspect > root && handled > inspect,
            "Corporate data root selection and inspection must share the same recovery path.");
        Assert.Contains("CorporateOfflineReadiness.Inspect(root)", ui, StringComparison.Ordinal);
        Assert.Contains("not a functional test", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpClient", contract, StringComparison.Ordinal);
        Assert.DoesNotContain("Process.Start", contract, StringComparison.Ordinal);
    }

    [Fact]
    public void Corporate_server_never_exposes_bootstrap_token_with_unprotected_windows_acls()
    {
        string source = Read("src", "PaRuX.Server", "ServerState.cs");
        Assert.Contains("CorporateMode.IsActive && OperatingSystem.IsWindows()", source, StringComparison.Ordinal);
        Assert.Contains("string dataRoot = PaRuXDataRoot.Path;", source, StringComparison.Ordinal);
        Assert.Contains("ProtectCorporateDirectories(dataRoot, server,", source, StringComparison.Ordinal);
        Assert.Contains("LocalFileProtection.RestrictToCurrentUser);", source, StringComparison.Ordinal);
        Assert.Contains("!restrict(dataRoot) || !restrict(server)", source, StringComparison.Ordinal);
        // Links are detected by LinkTarget: the bare ReparsePoint attribute also matches
        // OneDrive placeholders, which would make Corporate refuse an ordinary folder.
        Assert.Contains("new DirectoryInfo(dataRoot).LinkTarget != null", source, StringComparison.Ordinal);
        Assert.DoesNotContain("FileAttributes.ReparsePoint", source, StringComparison.Ordinal);
        // A refusal must stop the Core and tell the Desktop why, not leave it listening.
        string program = Read("src", "PaRuX.Server", "Program.cs");
        Assert.DoesNotContain("ApplicationStarted.Register(state.Publish)", program, StringComparison.Ordinal);
        Assert.Contains("ServerState.TryWriteStartFailure(ex.Message)", program, StringComparison.Ordinal);
        Assert.Contains("app.Lifetime.StopApplication()", program, StringComparison.Ordinal);
        Assert.Contains("CoreStartFailure.TryRead(AppPaths.PaRuXRoot, startAttempt)",
            Read("src", "PaRuX.App", "Services", "PaRuXServerController.cs"), StringComparison.Ordinal);
        // Standard Portable protects the token best-effort and never blocks startup.
        Assert.Contains("TokenProtectedForCurrentUser = LocalFileProtection.RestrictToCurrentUser(StateDirectory)", source, StringComparison.Ordinal);
        Assert.Contains("Corporate local data and bootstrap token cannot be stored", source, StringComparison.Ordinal);
        Assert.Contains("LocalFileProtection.RestrictToCurrentUser(StateDirectory)", source, StringComparison.Ordinal);
        Assert.Contains("LocalFileProtection.RestrictToCurrentUser(BootstrapPath)", source, StringComparison.Ordinal);
        Assert.Contains("Move the extracted PaRuX folder", source, StringComparison.Ordinal);
        Assert.Contains("RemoveIfOwned();", source, StringComparison.Ordinal);
        Assert.Contains("throw new UnauthorizedAccessException", source, StringComparison.Ordinal);
    }

    private static string Read(params string[] path)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(new[] { directory!.FullName }.Concat(path).ToArray()));
    }
}
