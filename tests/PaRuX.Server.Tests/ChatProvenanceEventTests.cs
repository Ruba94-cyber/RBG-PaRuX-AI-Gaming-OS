using System.Text.Json.Nodes;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The model_routed event tells the chat which model answered and where it ran. The fields are additive, and the event
/// must never carry a credential, a path or a remote URL beyond its host.
/// </summary>
public sealed class ChatProvenanceEventTests
{
    private static RouteDecisionDto Route(bool fellBackToStandard = false) => new()
    {
        Mode = "auto",
        ResolvedRole = "standard",
        FellBackToStandard = fellBackToStandard,
        Success = true,
        Swapped = false,
        Message = "ok",
        DurationMs = 1,
        DecidedUtc = DateTime.UtcNow,
        ModelPath = "C:\\models\\qwen.gguf",
        AutoProfile = "balanced",
        SelectedIntelligenceScore = 0.8,
        SelectionReason = "Balanced profile chose the fastest capable model."
    };

    private static LocalInferenceChatPreparation Preparation(string? fallbackReason = null) =>
        new(null, "chat", new AdaptiveReasoningPolicy.Decision("low", 0, 0), fallbackReason);

    [Fact]
    public void A_local_route_names_the_managed_runtime_and_keeps_the_existing_fields()
    {
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(
            Route(), Preparation(), manualModelLock: false, structuredOutput: false,
            requestModel: "qwen-local", usesExternalProvider: false, providerEndpoint: "http://127.0.0.1:1234");

        Assert.Equal("model_routed", routed["parux_event"]!.GetValue<string>());
        Assert.Equal("local", routed["provider"]!.GetValue<string>());
        Assert.Equal("local", routed["locality"]!.GetValue<string>());
        Assert.Equal("qwen.gguf", routed["selectedModel"]!.GetValue<string>());
        Assert.Equal("llama.cpp", routed["engineId"]!.GetValue<string>());
        Assert.Equal("auto", routed["mode"]!.GetValue<string>());
        Assert.Equal("Balanced profile chose the fastest capable model.", routed["reason"]!.GetValue<string>());
        Assert.False(routed.ContainsKey("endpointHost"));
        Assert.False(routed.ContainsKey("fallbackReason"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verified_local_basis_reaches_the_localized_chat_explanations(bool italian)
    {
        RouteDecisionDto route = ComparedRoute();
        route.SelectedBenchmarkTokensPerSecond = 18.4; // Generic historical metadata, not this comparison result.
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(route, Preparation(), false, false,
            "qwen-local", false, "http://127.0.0.1:1234");
        Assert.Equal(ChatModelSelectionBasisWire.VerifiedLocalComparison, routed["selectionBasis"]!.GetValue<string>());

        var chat = Assert.IsType<PaRuX.Services.ChatModelRouteInfo>(
            PaRuX.Services.ChatModelRouteInfo.TryParse(routed.ToJsonString()));
        Assert.Equal(ChatModelSelectionBasis.VerifiedLocalComparison, chat.SelectionBasis);
        var simple = PaRuX.Services.AnsweringModelLabelFormatter.Format(chat, italian);
        var detailed = PaRuX.Services.ChatModelRouteExplanationBuilder.Build(chat, italian);
        string reason = italian ? "confronto verificato tra modelli locali" : "verified local model comparison";
        Assert.Contains(reason, simple.OneLineReason, StringComparison.Ordinal);
        Assert.DoesNotContain("18.4", simple.TooltipText, StringComparison.Ordinal);
        var why = Assert.Single(detailed, row => row.Label == (italian ? "Perché è stato scelto" : "Why it was chosen"));
        Assert.Contains(reason, why.Value, StringComparison.Ordinal);
        Assert.Contains(italian ? "non garantisce" : "does not guarantee", why.Value, StringComparison.Ordinal);
        var speed = Assert.Single(detailed, row => row.Label == (italian ? "Evidenza sulla velocità" : "Speed evidence"));
        Assert.Contains(italian ? "tempo reale" : "No live speed measurement", speed.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("18.4", speed.Value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("external")]
    [InlineData("manual-lock")]
    [InlineData("manual-mode")]
    [InlineData("wrong-profile")]
    [InlineData("wrong-role")]
    [InlineData("explicit-exact")]
    [InlineData("override")]
    [InlineData("role-fallback")]
    [InlineData("engine-fallback")]
    [InlineData("substitution-eligible")]
    [InlineData("preference-fallback")]
    [InlineData("fallback-trace")]
    [InlineData("missing-model")]
    [InlineData("failed")]
    public void Inapplicable_routes_do_not_publish_verified_comparison_but_can_still_be_read(string scenario)
    {
        RouteDecisionDto route = ComparedRoute();
        switch (scenario)
        {
            case "legacy": route.SelectionBasis = null; break;
            case "manual-mode": route.Mode = "manual"; break;
            case "wrong-profile": route.AutoProfile = "responsive"; break;
            case "wrong-role": route.ResolvedRole = "coding"; break;
            case "explicit-exact": route.ExactManagedModelForced = true; break;
            case "override": route.EffectiveOverrideMode = ScopedRouteMode.Prefer; break;
            case "role-fallback": route.FellBackToStandard = true; break;
            case "preference-fallback": route.PreferenceFallbackReason = "reliability"; break;
            case "fallback-trace": route.FallbackTrace.Add("fallback"); break;
            case "missing-model": route.ModelPath = null; break;
            case "failed": route.Success = false; break;
        }
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(route,
            Preparation(scenario == "engine-fallback" ? "An alternate engine failed." : null),
            scenario == "manual-lock", false, "qwen-local", scenario == "external", "http://127.0.0.1:1234",
            allowComparisonBasis: scenario != "substitution-eligible");

        Assert.False(routed.ContainsKey("selectionBasis"));
        var chat = Assert.IsType<PaRuX.Services.ChatModelRouteInfo>(
            PaRuX.Services.ChatModelRouteInfo.TryParse(routed.ToJsonString()));
        Assert.Null(chat.SelectionBasis);
        string explanation = PaRuX.Services.AnsweringModelLabelFormatter.FormatOneLineReason(chat, false);
        Assert.DoesNotContain("verified local model comparison", explanation, StringComparison.Ordinal);
        Assert.DoesNotContain(ChatModelSelectionBasisWire.LegacyRecommendationReason, explanation, StringComparison.Ordinal);
        Assert.DoesNotContain(PaRuX.Services.ChatModelRouteExplanationBuilder.Build(chat),
            row => row.Value.Contains(ChatModelSelectionBasisWire.LegacyRecommendationReason, StringComparison.Ordinal));
    }

    [Fact]
    public void Ambiguous_or_unknown_comparison_discriminators_are_not_presented_as_proof()
    {
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(ComparedRoute(), Preparation(), false, false,
            "qwen-local", false, "http://127.0.0.1:1234");
        var first = PaRuX.Services.ChatModelRouteInfo.TryParse(
            routed.ToJsonString().Insert(1, "\"selectionBasis\":\"new_unknown_value\","));
        Assert.NotNull(first);
        Assert.Null(first.SelectionBasis);
        routed["selectionBasis"] = "new_unknown_value";
        var unknown = PaRuX.Services.ChatModelRouteInfo.TryParse(routed.ToJsonString());
        Assert.NotNull(unknown);
        Assert.Null(unknown.SelectionBasis);
        routed["selectionBasis"] = ChatModelSelectionBasisWire.VerifiedLocalComparison;
        routed["locality"] = "remote";
        var remote = PaRuX.Services.ChatModelRouteInfo.TryParse(routed.ToJsonString());
        Assert.NotNull(remote);
        Assert.Null(remote.SelectionBasis);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("external", false)]
    [InlineData("pool", false)]
    [InlineData("wrong-uri", false)]
    [InlineData("changed-endpoint", false)]
    [InlineData("missing-uri", false)]
    [InlineData("replaced-launch", false)]
    [InlineData("changed-digest", false)]
    [InlineData("wrong-wire-model", false)]
    public void Delayed_receipt_requires_the_same_verified_single_model_launch(string scenario, bool eligible)
    {
        const string endpoint = "http://127.0.0.1:1234";
        string modelPath = Path.GetFullPath("fixture.gguf");
        string digest = new('a', 64);
        var descriptor = new TextLaunchDescriptor(1, "cuda", [], [], "fixture-config", modelPath)
            { ModelAlias = "local-compare" };
        var launch = new TextLaunchBinding(new(11, 23, "fixture-runtime"), descriptor);
        var proof = Assert.IsType<ChatProxyService.ComparisonLaunchSelection>(
            ChatProxyService.ComparisonLaunchSelection.Capture(modelPath, launch, digest, digest, endpoint));
        TextLaunchBinding active = scenario == "replaced-launch"
            ? new TextLaunchBinding(launch.Identity, descriptor) : launch;
        string? actualUri = scenario switch
        {
            "missing-uri" => null,
            "wrong-uri" => "http://127.0.0.1:1235/v1/chat/completions",
            _ => endpoint + "/v1/chat/completions"
        };
        Assert.Equal(eligible, proof.MatchesDispatch(active,
            scenario == "changed-digest" ? new string('b', 64) : digest,
            scenario == "wrong-wire-model" ? "pool-alias" : "local-default",
            scenario == "changed-endpoint" ? "http://127.0.0.1:1235" : endpoint,
            actualUri is null ? null : new Uri(actualUri), scenario == "external", scenario == "pool"));
        Assert.Null(ChatProxyService.ComparisonLaunchSelection.Capture(Path.GetFullPath("other.gguf"), launch, digest, digest, endpoint));
        Assert.Null(ChatProxyService.ComparisonLaunchSelection.Capture(modelPath, launch, null, digest, endpoint));
        // An equally named file served by a different exact digest is not the comparison winner.
        Assert.Null(ChatProxyService.ComparisonLaunchSelection.Capture(modelPath, launch, digest, new string('b', 64), endpoint));
        Assert.Null(ChatProxyService.ComparisonLaunchSelection.Capture(modelPath, launch, digest, null, endpoint));
        Assert.Null(ChatProxyService.ComparisonLaunchSelection.Capture(modelPath,
            new TextLaunchBinding(launch.Identity, descriptor with { ModelAlias = "pool-alias" }), digest, digest, endpoint));
    }

    [Fact]
    public void Verification_receipt_is_available_only_on_the_exact_reply_and_not_the_singleton_or_saved_message()
    {
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(ComparedRoute(), Preparation(), false, false,
            "local-default", false, "http://127.0.0.1:1234");
        var parsed = Assert.IsType<PaRuX.Services.ChatModelRouteInfo>(
            PaRuX.Services.ChatModelRouteInfo.TryParse(routed.ToJsonString()));
        Assert.Null(parsed.WithoutTurnBoundSelection().SelectionBasis);
        Assert.True(parsed.HasVerifiedLocalComparison);
        var provenance = Assert.IsType<PaRuX.Services.ChatProvenance>(
            PaRuX.Services.ChatProvenance.TryParseModelRouted(routed.ToJsonString(), parsed));
        var origin = new PaRuX.Models.Conversation();
        var another = new PaRuX.Models.Conversation { Id = origin.Id };
        var reply = new PaRuX.Models.ChatMessage { Role = "assistant", VerifiedSelection = (origin, parsed) };
        Assert.Same(parsed, provenance.VerifiedSelectionRoute);
        Assert.Same(parsed, reply.VerifiedSelectionFor(origin));
        Assert.Null(reply.VerifiedSelectionFor(another));
        Assert.Null(new PaRuX.Models.ChatMessage { Role = "assistant" }.VerifiedSelectionFor(origin));
        string saved = System.Text.Json.JsonSerializer.Serialize(reply);
        Assert.DoesNotContain("VerifiedSelection", saved, StringComparison.OrdinalIgnoreCase);
        var fallback = Assert.IsType<PaRuX.Services.ChatProvenance>(
            PaRuX.Services.ChatProvenance.TryParseCloudFallback("""
                {"parux_event":"cloud_fallback","provider":"fixture","model":"fallback"}
                """));
        Assert.Null(fallback.VerifiedSelectionRoute);
    }

    private static RouteDecisionDto ComparedRoute()
    {
        RouteDecisionDto route = Route();
        route.EffectiveOverrideMode = ScopedRouteMode.Automatic;
        route.SelectionBasis = ChatModelSelectionBasis.VerifiedLocalComparison;
        route.SelectionReason = ChatModelSelectionBasisWire.LegacyRecommendationReason;
        return route;
    }

    [Theory]
    [InlineData(@"Q:\fixture-private\qwen.gguf")]
    [InlineData("/fixture-private/qwen.gguf")]
    [InlineData(@"\\fixture-private\share\qwen.gguf")]
    [InlineData(@"\\?\UNC\fixture-private\share\qwen.gguf")]
    public void Routed_model_is_only_the_safe_leaf_regardless_of_path_format(string path)
    {
        RouteDecisionDto route = Route();
        route.ModelPath = path;
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(route, Preparation(), false, false,
            "qwen-local", false, "http://127.0.0.1:1234");

        Assert.Equal("qwen.gguf", routed["selectedModel"]!.GetValue<string>());
        Assert.DoesNotContain("fixture-private", routed.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"Q:\fixture-private\")]
    [InlineData(@"\\fixture-private\share")]
    [InlineData(@"\\?\UNC\fixture-private\share")]
    [InlineData("/fixture-private/..")]
    [InlineData("/fixture-private/bad\nleaf.gguf")]
    [InlineData("/fixture-private/qwen.gguf:stream")]
    public void Routed_model_with_missing_or_unsafe_leaf_is_not_disclosed(string path)
    {
        RouteDecisionDto route = Route();
        route.ModelPath = path;
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(route, Preparation(), false, false,
            "qwen-local", false, "http://127.0.0.1:1234");

        Assert.True(routed.ContainsKey("selectedModel"));
        Assert.Null(routed["selectedModel"]);
        Assert.DoesNotContain("fixture-private", routed.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_route_that_fell_back_to_standard_says_why()
    {
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(
            Route(fellBackToStandard: true), Preparation(), manualModelLock: false, structuredOutput: false,
            requestModel: "qwen-local", usesExternalProvider: false, providerEndpoint: "http://127.0.0.1:1234");

        Assert.True(routed["fellBackToStandard"]!.GetValue<bool>());
        Assert.Contains("Standard role", routed["fallbackReason"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_engine_that_fell_back_to_llama_cpp_reports_its_reason_as_the_fallback()
    {
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(
            Route(), Preparation("The direct engine failed its readiness check."), manualModelLock: false,
            structuredOutput: false, requestModel: "qwen-local", usesExternalProvider: false,
            providerEndpoint: "http://127.0.0.1:1234");

        Assert.Equal("The direct engine failed its readiness check.", routed["fallbackReason"]!.GetValue<string>());
        Assert.Equal("The direct engine failed its readiness check.", routed["engineFallback"]!.GetValue<string>());
    }

    [Fact]
    public void A_remote_destination_reports_its_host_and_never_its_path_query_or_credentials()
    {
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(
            Route(), Preparation(), manualModelLock: false, structuredOutput: false,
            requestModel: "remote-model", usesExternalProvider: true,
            providerEndpoint: "https://models.example.com:8443/v1?key=sk-secret-value");

        Assert.Equal("external-openai-compatible", routed["provider"]!.GetValue<string>());
        Assert.Equal("remote", routed["locality"]!.GetValue<string>());
        Assert.Equal("models.example.com", routed["endpointHost"]!.GetValue<string>());
        string json = routed.ToJsonString();
        Assert.DoesNotContain("sk-secret-value", json, StringComparison.Ordinal);
        Assert.DoesNotContain("/v1", json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_private_endpoint_on_the_external_provider_is_local_and_reports_no_host()
    {
        JsonObject routed = ChatProxyService.BuildModelRoutedEvent(
            Route(), Preparation(), manualModelLock: false, structuredOutput: false,
            requestModel: "lan-model", usesExternalProvider: true, providerEndpoint: "http://192.168.1.20:1234");

        Assert.Equal("external-openai-compatible", routed["provider"]!.GetValue<string>());
        Assert.Equal("local", routed["locality"]!.GetValue<string>());
        Assert.False(routed.ContainsKey("endpointHost"));
    }
}
