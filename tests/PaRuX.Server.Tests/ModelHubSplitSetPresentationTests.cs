using System;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubSplitSetPresentationTests
{
    [Theory]
    [InlineData("match", true)]
    [InlineData("empty", true)]
    [InlineData("wrong-review", false)]
    [InlineData("wrong-revision", false)]
    [InlineData("wrong-weight", false)]
    [InlineData("duplicate", false)]
    public void Exact_manual_receipt_is_not_accepted_for_another_attempt_or_roster(string shape, bool matches)
    {
        const string repo = "fixture/chat";
        string revision = new('a', 40);
        string digest = new('b', 64);
        var plan = new ModelDownloadPlan
        {
            RepoId = repo, Revision = revision, PartCount = 1, SetName = "chat", Quantization = "Q4_K_M",
            Parts = [new() { Index = 1, RepoFilePath = "Q4/chat.gguf", FileName = "chat.gguf", SizeBytes = 17, Sha256 = digest }],
            Projector = new() { Index = 0, RepoFilePath = "Q4/mmproj.gguf", FileName = "mmproj.gguf", SizeBytes = 31, Sha256 = digest }
        };
        var review = new ManualGgufDownloadReview(Guid.NewGuid(), plan, DateTime.UtcNow, "mit", null, null);
        var choice = new ModelQuantChoice
            { SetName = plan.SetName, PartCount = 1, Quantization = "Q4_K_M", FilePaths = ["Q4/chat.gguf"] };
        var pins = ModelHubSplitSetPresentation.PinExactPlan(repo, choice, review)!;
        Assert.Equal(2, pins.Count);
        Assert.Equal("Q4/mmproj.gguf", pins[1].Path);
        Assert.Null(ModelHubSplitSetPresentation.PinExactPlan("other/chat", choice, review));
        Assert.Null(ModelHubSplitSetPresentation.PinExactPlan(repo, choice, review with { ReviewId = Guid.Empty }));
        choice.FilePaths = ["different/chat.gguf"];
        Assert.Null(ModelHubSplitSetPresentation.PinExactPlan(repo, choice, review));
        var job = new ModelDownloadStatus
        {
            Id = Guid.NewGuid().ToString("N"), FileName = "chat.gguf", Status = "queued", TotalBytes = 17,
            Sha256 = shape == "wrong-weight" ? new string('c', 64) : digest,
            Revision = shape == "wrong-revision" ? new string('f', 40) : revision
        };
        var receipt = new ManualGgufDownloadReceipt(shape == "wrong-review" ? Guid.NewGuid() : review.ReviewId,
            shape == "empty" ? [] : shape == "duplicate" ? [job, job] : [job]);
        Assert.Equal(matches, ModelHubSplitSetPresentation.MatchesExactManualReceipt(receipt, review.ReviewId, revision, pins));
    }

    [Theory]
    [InlineData("match", true)]
    [InlineData("capital-digest", true)]
    [InlineData("hash-unknown", true)]
    [InlineData("size-unknown", true)]
    [InlineData("sized-parts-subtotal", true)]
    [InlineData("partial-contradictory-aggregate", false)]
    [InlineData("wrong-aggregate", false)]
    [InlineData("aggregate-counts-projector", false)]
    [InlineData("negative-aggregate", false)]
    [InlineData("legacy-aggregate-changed", false)]
    [InlineData("legacy-aggregate-unknown", true)]
    [InlineData("legacy-arrays", true)]
    [InlineData("legacy-no-paths", true)]
    [InlineData("changed-revision", false)]
    [InlineData("invalid-listed-revision", false)]
    [InlineData("unknown-revision", true)]
    [InlineData("changed-hash", false)]
    [InlineData("changed-size", false)]
    [InlineData("negative-size", false)]
    [InlineData("truncated-hashes", false)]
    [InlineData("surplus-sizes", false)]
    [InlineData("known-hash-without-paths", false)]
    [InlineData("malformed-hash", false)]
    [InlineData("reordered-listed-hashes", false)]
    public void Review_does_not_replace_previously_observed_weight_bytes_under_the_same_name(
        string scenario, bool accepted)
    {
        const string repo = "fixture/chat";
        string a = new('a', 64), b = new('b', 64);
        var plan = new ModelDownloadPlan
        {
            RepoId = repo, Revision = new string('a', 40), PartCount = 2, SetName = "chat", Quantization = "Q4_K_M",
            Parts =
            [
                new() { Index = 2, FileName = "second.gguf", RepoFilePath = "Q4/second.gguf", SizeBytes = 17, Sha256 = b },
                new() { Index = 1, FileName = "first.gguf", RepoFilePath = "Q4/first.gguf", SizeBytes = 31, Sha256 = a }
            ],
            Projector = new() { Index = 0, FileName = "mmproj.gguf", RepoFilePath = "Q4/mmproj.gguf", SizeBytes = 42, Sha256 = a }
        };
        var review = new ManualGgufDownloadReview(Guid.NewGuid(), plan, DateTime.UtcNow, "mit", null, null);
        var choice = new ModelQuantChoice
        {
            SetName = plan.SetName, PartCount = 2, Quantization = plan.Quantization, SizeBytes = 48,
            FilePaths = ["Q4/first.gguf", "Q4/second.gguf"], PartSizeBytes = [31, 17], PartSha256 = [a, b]
        };
        string? revision = plan.Revision;
        switch (scenario)
        {
            case "changed-revision": plan.Revision = new string('b', 40); break;
            case "invalid-listed-revision": revision = "not-a-revision"; break;
            case "unknown-revision": revision = null; break;
            case "capital-digest": choice.PartSha256[0] = a.ToUpperInvariant(); break;
            case "hash-unknown": choice.PartSha256[1] = null; break;
            case "size-unknown": choice.PartSizeBytes[1] = 0; break;
            case "sized-parts-subtotal": choice.PartSizeBytes[1] = 0; choice.SizeBytes = 31; break;
            case "partial-contradictory-aggregate": choice.PartSizeBytes[1] = 0; choice.SizeBytes = 37; break;
            case "wrong-aggregate": choice.SizeBytes = 31; break;
            case "aggregate-counts-projector": choice.SizeBytes = 90; break;
            case "negative-aggregate": choice.SizeBytes = -1; break;
            case "legacy-aggregate-changed": choice.PartSha256.Clear(); choice.PartSizeBytes.Clear(); choice.SizeBytes = 47; break;
            case "legacy-aggregate-unknown": choice.PartSha256.Clear(); choice.PartSizeBytes.Clear(); choice.SizeBytes = 0; break;
            case "legacy-arrays": choice.PartSha256.Clear(); choice.PartSizeBytes.Clear(); break;
            case "legacy-no-paths": choice.FilePaths.Clear(); choice.PartSha256.Clear(); choice.PartSizeBytes.Clear(); break;
            case "changed-hash": plan.Parts[0].Sha256 = a; break;
            case "changed-size": plan.Parts[0].SizeBytes++; break;
            case "negative-size": choice.PartSizeBytes[1] = -1; break;
            case "truncated-hashes": choice.PartSha256.RemoveAt(1); break;
            case "surplus-sizes": choice.PartSizeBytes.Add(1); break;
            case "known-hash-without-paths": choice.PartSizeBytes.Clear(); choice.FilePaths.Clear(); break;
            case "malformed-hash": choice.PartSha256[1] = "invalid"; break;
            case "reordered-listed-hashes": choice.PartSha256.Reverse(); break;
        }

        // The visible selection is captured before the publisher review. A
        // later cache update must not rewrite this read-only snapshot.
        var captured = ModelHubSplitSetPresentation.CaptureManualChoice(choice);
        choice.PartSha256.Clear();
        choice.PartSizeBytes.Clear();
        choice.FilePaths.Clear();
        var pins = ModelHubSplitSetPresentation.PinExactPlan(repo, captured, review, revision);
        if (!accepted) Assert.Null(pins);
        else
        {
            Assert.NotNull(pins);
            Assert.Equal(3, pins.Count);
            Assert.Contains(pins, pin => pin.Path == "Q4/mmproj.gguf" && pin.SizeBytes == 42);
            Assert.Contains(pins, pin => pin.Path == "Q4/second.gguf" && pin.SizeBytes == 17 && pin.Sha256 == b);
        }
    }

    [Fact]
    public void Both_search_entrypoints_keep_the_listed_revision_and_freeze_the_exact_manual_variant_before_review()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs"));
        string picker = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelHubView.Compact.cs"));
        Assert.Contains("choices[preferred].Choice, selectedRepositoryRevision: repo.RepositoryRevision", view);
        Assert.Contains("selectedChoice, selectedRepositoryRevision: selectedRepositoryRevision", picker);
        int capture = view.IndexOf("choice = ModelHubSplitSetPresentation.CaptureManualChoice(choice)", StringComparison.Ordinal);
        int exact = view.IndexOf("ReviewManualGgufAsync(manualCore, repoId, choice", capture, StringComparison.Ordinal);
        int pin = view.IndexOf("PinExactPlan(repoId, choice, exact, selectedRepositoryRevision)", exact, StringComparison.Ordinal);
        int start = view.IndexOf("StartManualGgufAsync(", pin, StringComparison.Ordinal);
        Assert.True(capture >= 0 && exact > capture && pin > exact && start > pin);
    }

    [Fact]
    public void Search_choices_show_one_selectable_quant_option_per_set_and_disable_incomplete_sets()
    {
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            new ModelQuantChoice
            {
                Quantization = "Q4_K_M", SetName = "model-Q4_K_M", IsSplit = true,
                PartCount = 2, Complete = true, FilePaths = new() { "model-00001.gguf", "model-00002.gguf" }
            },
            new ModelQuantChoice
            {
                Quantization = "Q5_K_M", SetName = "model-Q5_K_M", IsSplit = true,
                PartCount = 3, Complete = false, FilePaths = new() { "model-00001.gguf" }
            }
        });

        Assert.Equal(2, options.Count);
        Assert.Contains("2 parts", options[0].Label);
        Assert.True(options[0].CanDownload);
        Assert.Contains("incomplete (1/3 parts listed)", options[1].Label);
        Assert.False(options[1].CanDownload);
    }


    [Fact]
    public void FirstRunQuantHint_SelectsCompleteMatchingSetNotBrokenSplit()
    {
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            new ModelQuantChoice { Quantization = "Q3_K_M", SetName = "small", PartCount = 1, Complete = true },
            new ModelQuantChoice { Quantization = "Q4_K_M", SetName = "broken-split", IsSplit = true, PartCount = 2, Complete = false },
            new ModelQuantChoice { Quantization = "Q4_K_M", SetName = "complete-split", IsSplit = true, PartCount = 2, Complete = true },
            new ModelQuantChoice { Quantization = "Q8_0", SetName = "large", PartCount = 1, Complete = true }
        });
        int selected = ModelHubSplitSetPresentation.PreferredQuantChoiceIndex(options, " q4_k_m ");
        Assert.Equal("Q4_K_M", options[selected].Choice.Quantization);
        Assert.Equal("complete-split", options[selected].Choice.SetName);
        Assert.True(options[selected].CanDownload);
    }

    [Fact]
    public void MissingSuggestedQuantization_FallsBackToFirstCompleteOption()
    {
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            new ModelQuantChoice { Quantization = "Q2_K", SetName = "broken", PartCount = 2, Complete = false },
            new ModelQuantChoice { Quantization = "Q3_K_M", SetName = "good", PartCount = 1, Complete = true }
        });
        int selected = ModelHubSplitSetPresentation.PreferredQuantChoiceIndex(options, "Q4_K_M");
        Assert.Equal("Q3_K_M", options[selected].Choice.Quantization);
        Assert.Equal(selected, ModelHubSplitSetPresentation.PreferredQuantChoiceIndex(options, null));
    }

    [Fact]
    public void AllIncompleteOrEmptyQuantChoices_DisablesDownloadRatherThanGuessing()
    {
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            new ModelQuantChoice { Quantization = "Q4_K_M", SetName = "broken", PartCount = 3, Complete = false }
        });
        Assert.Equal(-1, ModelHubSplitSetPresentation.PreferredQuantChoiceIndex(options, "Q4_K_M"));
        Assert.Equal(-1, ModelHubSplitSetPresentation.PreferredQuantChoiceIndex(
            Array.Empty<ModelHubSplitSetPresentation.QuantChoiceOption>(), null));
    }


    [Fact]
    public void Browsing_prefers_complete_balanced_quantization_over_alphabetical_low_precision()
    {
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            new ModelQuantChoice { SetName = "tiny", Quantization = "Q2_K", Complete = true, PartCount = 1 },
            new ModelQuantChoice { SetName = "balanced-broken", Quantization = "Q4_K_M", Complete = false, PartCount = 2 },
            new ModelQuantChoice { SetName = "balanced", Quantization = "Q4_K_M", Complete = true, PartCount = 1 },
            new ModelQuantChoice { SetName = "large", Quantization = "Q8_0", Complete = true, PartCount = 1 }
        });
        int preferred = ModelHubSplitSetPresentation.PreferredBalancedQuantChoiceIndex(options, null);
        Assert.Equal("balanced", options[preferred].Choice.SetName);
        Assert.True(options[preferred].CanDownload);
        Assert.Equal("large", options[ModelHubSplitSetPresentation.PreferredBalancedQuantChoiceIndex(options, "Q8_0")].Choice.SetName);
    }

    [Fact]
    public void Handoff_results_explain_a_missing_default_without_disabling_manual_review()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs"));
        Assert.Contains("fromFirstModelSetup && !canReviewDefault && choices.Count > 0", view);
        Assert.Contains("The suggested quantization does not match exactly one complete set.", view);
        Assert.Contains("IsEnabled = canReviewDefault", view);
        Assert.Contains("ReviewSearchVariantsAsync(repo, choices, preferred)", view);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("incomplete")]
    [InlineData("ambiguous")]
    public void Handoff_hint_does_not_preselect_an_unconfirmed_set(string scenario)
    {
        var variants = new System.Collections.Generic.List<ModelQuantChoice>
        {
            new() { SetName = "other", Quantization = "Q3_K_M", Complete = true, PartCount = 1 }
        };
        if (scenario != "missing")
            variants.Add(new() { SetName = "first", Quantization = "Q4_K_M", Complete = scenario == "ambiguous", PartCount = 1 });
        if (scenario == "ambiguous")
            variants.Add(new() { SetName = "duplicate-quant", Directory = "alternate", Quantization = "Q4_K_M",
                Complete = true, IsSplit = true, PartCount = 2 });

        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(variants);
        Assert.Equal(-1, ModelHubSplitSetPresentation.PreferredBalancedQuantChoiceIndex(options, " q4_k_m "));
        Assert.Contains(options, option => option.CanDownload);
        Assert.NotEqual(-1, ModelHubSplitSetPresentation.PreferredBalancedQuantChoiceIndex(options, null));
    }

    [Fact]
    public void Browsing_falls_back_to_complete_variant_when_balanced_is_missing()
    {
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            new ModelQuantChoice { SetName = "broken", Quantization = "Q4_K_M", Complete = false, PartCount = 2 },
            new ModelQuantChoice { SetName = "available", Quantization = "Q3_K_M", Complete = true, PartCount = 1 }
        });
        Assert.Equal("available", options[ModelHubSplitSetPresentation.PreferredBalancedQuantChoiceIndex(options, null)].Choice.SetName);
        Assert.Equal(-1, ModelHubSplitSetPresentation.PreferredBalancedQuantChoiceIndex(
            Array.Empty<ModelHubSplitSetPresentation.QuantChoiceOption>(), null));
    }

    [Fact]
    public void Discovery_hint_never_substitutes_a_different_quantization_or_an_ambiguous_set()
    {
        var hint = new RecommendedModel
        {
            SourceKind = "discovered", HuggingFaceRepoId = "publisher/gguf", ChosenQuant = "Q4_K_M", EstimatedSizeBytes = 100
        };
        var repo = new ModelSearchResult
        {
            RepoId = "publisher/gguf",
            QuantChoices = [
                new() { SetName = "wrong-quant", Quantization = "Q3_K_M", Complete = true, SizeBytes = 100 },
                new() { SetName = "wrong-size", Quantization = "Q4_K_M", Complete = true, SizeBytes = 200 },
                new() { SetName = "incomplete", Quantization = "Q4_K_M", Complete = false, SizeBytes = 100 }
            ]
        };
        Assert.Null(ModelHubSplitSetPresentation.PickDiscoverySet([repo], hint));
        var exact = new ModelQuantChoice { SetName = "matches", Quantization = "Q4_K_M", Complete = true, SizeBytes = 100 };
        repo.QuantChoices.Add(exact);
        Assert.Same(exact, ModelHubSplitSetPresentation.PickDiscoverySet([repo], hint)?.Choice);
        repo.QuantChoices.Add(new() { SetName = "conflicting", Quantization = "Q4_K_M", Complete = true, SizeBytes = 100 });
        Assert.Null(ModelHubSplitSetPresentation.PickDiscoverySet([repo], hint));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Discovery_advice_opens_the_real_planner_without_a_search_listing(bool split, bool revisionDrift)
    {
        var model = DirectPinnedModel(split);
        var selected = Assert.IsType<ModelHubSplitSetPresentation.PinnedDiscoverySet>(
            ModelHubSplitSetPresentation.BindPinnedDiscoverySet(model));
        Assert.Equal(model.ProviderRevision, selected.Revision);
        Assert.Equal("Q4_K_M", selected.Choice.Directory);
        Assert.Equal(split ? "model" : "fixture-model", selected.Choice.SetName);
        Assert.Equal(model.ProviderFiles.Select(pin => pin.Path), selected.Choice.FilePaths);
        Assert.Equal(model.ProviderFiles.Select(pin => pin.SizeBytes), selected.Choice.PartSizeBytes);
        Assert.True(selected.Matches(model));
        var entries = model.ProviderFiles.Select(pin => new GgufSplitSetGrouper.Entry(pin.Path, pin.SizeBytes, pin.Sha256))
            .Append(new("Q4_K_M/mmproj-fixture.gguf", 10, new string('d', 64))).Reverse();
        var choice = selected.Choice;
        var plan = ModelDownloadPlanner.Plan(selected.RepoId, revisionDrift ? new string('f', 40) : selected.Revision,
            entries, choice.Quantization, setName: choice.SetName, directory: choice.Directory,
            partCount: choice.PartCount, textWeightsOnly: true);
        plan.SupportsExpectedPublisherFiles = true;
        plan.TextWeightsPublisherDeclaredLicense = selected.License;
        var details = new ModelRepoDetails { RepoId = plan.RepoId, Revision = plan.Revision, License = selected.License };
        Assert.Null(plan.Projector);
        Assert.Equal(!revisionDrift, ModelHubSplitSetPresentation.PinDiscoveryPlan(model, choice, plan, details) is not null);
    }

    [Theory]
    [InlineData("no-observation")]
    [InlineData("invalid-revision")]
    [InlineData("gated")]
    [InlineData("unknown-license")]
    [InlineData("unsafe-id")]
    [InlineData("unsafe-directory")]
    [InlineData("unpaired-surrogate")]
    [InlineData("changed-quant")]
    [InlineData("missing-part")]
    [InlineData("misordered-parts")]
    [InlineData("different-directories")]
    [InlineData("different-sets")]
    [InlineData("invalid-hash")]
    [InlineData("unconfirmed-bytes")]
    [InlineData("draft-companion")]
    public void Discovery_selector_never_guesses_or_repairs_an_unsupported_publisher_roster(string scenario)
    {
        var model = DirectPinnedModel(true);
        var first = model.ProviderFiles[0];
        switch (scenario)
        {
            case "no-observation": model.ProviderObservedUtc = null; break;
            case "invalid-revision": model.ProviderRevision = "main"; break;
            case "gated": model.IsGated = true; break;
            case "unknown-license": model.DeclaredLicense = "custom"; break;
            case "unsafe-id": model.HuggingFaceRepoId = "../fixture"; break;
            case "unsafe-directory": first.Path = "../" + first.Path; break;
            case "unpaired-surrogate": first.Path = "\ud800/" + first.Path; break;
            case "changed-quant": model.ChosenQuant = "Q3_K_M"; break;
            case "missing-part": model.ProviderFiles.RemoveAt(1); model.EstimatedSizeBytes = first.SizeBytes; break;
            case "misordered-parts": model.ProviderFiles.Reverse(); break;
            case "different-directories": model.ProviderFiles[1].Path = "alternate/" + model.ProviderFiles[1].Path; break;
            case "different-sets": model.ProviderFiles[1].Path = "Q4_K_M/other-00002-of-00002.gguf"; break;
            case "invalid-hash": first.Sha256 = new('G', 64); break;
            case "unconfirmed-bytes": model.EstimatedSizeBytes++; break;
            case "draft-companion": first.Path = "Q4_K_M/model-draft-00001-of-00002.gguf"; break;
        }
        Assert.Null(ModelHubSplitSetPresentation.BindPinnedDiscoverySet(model));
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("timestamp")]
    [InlineData("revision")]
    [InlineData("license")]
    public void Prepared_selector_cannot_be_rebound_in_place_even_with_same_advice_object(string change)
    {
        var model = DirectPinnedModel(false);
        var selected = ModelHubSplitSetPresentation.BindPinnedDiscoverySet(model)!;
        Assert.True(selected.Matches(model));
        switch (change)
        {
            case "digest": model.ProviderFiles[0].Sha256 = new string('d', 64); break;
            case "timestamp": model.ProviderObservedUtc = model.ProviderObservedUtc!.Value.AddSeconds(1); break;
            case "revision": model.ProviderRevision = new string('b', 40); break;
            case "license": model.DeclaredLicense = "apache-2.0"; break;
        }
        Assert.False(selected.Matches(model));
    }

    internal static RecommendedModel DirectPinnedModel(bool split)
    {
        var (model, _, _, _) = PinnedRecommendationFixture();
        model.ProviderObservedUtc = DateTime.UtcNow.AddSeconds(-1);
        model.ProviderFiles = split ? [
            new() { Path = "Q4_K_M/model-00001-of-00002.gguf", SizeBytes = 41, Sha256 = new('a', 64) },
            new() { Path = "Q4_K_M/model-00002-of-00002.gguf", SizeBytes = 59, Sha256 = new('b', 64) }
        ] : [new() { Path = "Q4_K_M/fixture-model.gguf", SizeBytes = 100, Sha256 = new('a', 64) }];
        return model;
    }

    [Theory]
    [InlineData("paths-only")]
    [InlineData("full-listing")]
    public void Exact_publisher_parts_disambiguate_equal_quantization_and_total_bytes(string evidence)
    {
        var (model, exact, repo) = PinnedListingFixture();
        if (evidence == "paths-only")
        {
            repo.RepositoryRevision = null;
            exact.PartSizeBytes.Clear();
            exact.PartSha256 = [null, null];
        }
        var wrong = new ModelQuantChoice
        {
            Complete = true, Quantization = exact.Quantization, SizeBytes = exact.SizeBytes,
            SetName = "other-Q4_K_M", IsSplit = true, PartCount = 2,
            FilePaths = ["other-Q4_K_M-00001-of-00002.gguf", "other-Q4_K_M-00002-of-00002.gguf"],
            PartSizeBytes = [100, 100], PartSha256 = [new string('d', 64), new string('e', 64)]
        };
        repo.QuantChoices.Insert(0, wrong);
        Assert.Same(exact, ModelHubSplitSetPresentation.PickDiscoverySet([repo], model)?.Choice);
    }

    [Theory]
    [InlineData("other-path")]
    [InlineData("different-case")]
    [InlineData("part-order")]
    [InlineData("part-size")]
    [InlineData("part-digest")]
    [InlineData("new-revision")]
    [InlineData("malformed-revision")]
    [InlineData("duplicated-option")]
    [InlineData("missing-pin-list")]
    [InlineData("incomplete-hash-list")]
    public void Pinned_listing_cannot_fall_back_to_another_or_contradictory_set(string scenario)
    {
        var (model, exact, repo) = PinnedListingFixture();
        switch (scenario)
        {
            case "other-path": exact.FilePaths[0] = "another.gguf"; break;
            case "different-case": exact.FilePaths[0] = exact.FilePaths[0].ToUpperInvariant(); break;
            case "part-order": exact.FilePaths.Reverse(); break;
            case "part-size": exact.PartSizeBytes[0]++; break;
            case "part-digest": exact.PartSha256[0] = new string('b', 64); break;
            case "new-revision": repo.RepositoryRevision = new string('2', 40); break;
            case "malformed-revision": repo.RepositoryRevision = "main"; break;
            case "duplicated-option": repo.QuantChoices.Add(exact); break;
            case "missing-pin-list": model.ProviderFiles.Clear(); break;
            case "incomplete-hash-list": exact.PartSha256.RemoveAt(0); break;
        }
        Assert.Null(ModelHubSplitSetPresentation.PickDiscoverySet([repo], model));
    }

    [Fact]
    public void Matching_bytes_and_pins_do_not_certify_an_unnumbered_split_roster()
    {
        var (model, choice, repo) = PinnedListingFixture();
        model.ProviderFiles[0].Path = choice.FilePaths[0] = "fixture-Q4_K_M.gguf";
        model.ProviderFiles[1].Path = choice.FilePaths[1] = "another-part.gguf";
        Assert.Null(ModelHubSplitSetPresentation.PickDiscoverySet([repo], model));
    }

    private static (RecommendedModel Model, ModelQuantChoice Choice, ModelSearchResult Repo) PinnedListingFixture()
    {
        var (model, _, _, _) = PinnedRecommendationFixture();
        model.EstimatedSizeBytes = 200;
        model.ProviderFiles[0].Path = "fixture-Q4_K_M-00001-of-00002.gguf";
        model.ProviderFiles.Add(new() { Path = "fixture-Q4_K_M-00002-of-00002.gguf", SizeBytes = 100, Sha256 = new string('c', 64) });
        var choice = new ModelQuantChoice
        {
            Complete = true, IsSplit = true, Quantization = model.ChosenQuant!, SizeBytes = 200,
            SetName = "fixture-Q4_K_M", PartCount = 2, FilePaths = model.ProviderFiles.Select(pin => pin.Path).ToList(),
            PartSizeBytes = [100, 100], PartSha256 = model.ProviderFiles.Select(pin => (string?)pin.Sha256).ToList()
        };
        return (model, choice, new ModelSearchResult
        {
            RepoId = model.HuggingFaceRepoId, RepositoryRevision = model.ProviderRevision, QuantChoices = [choice]
        });
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("new-revision-same-size", false)]
    [InlineData("different-path-same-size", false)]
    [InlineData("different-hash-same-size", false)]
    [InlineData("different-size", false)]
    [InlineData("old-core", false)]
    [InlineData("extra-projector", false)]
    [InlineData("missing-text-scope", false)]
    [InlineData("changed-plan-terms", false)]
    [InlineData("changed-license", false)]
    [InlineData("unavailable-license-evidence", false)]
    [InlineData("wrong-display-name", false)]
    [InlineData("missing-display-name", false)]
    public void Guided_download_uses_only_the_current_supported_exact_publisher_plan(string scenario, bool admitted)
    {
        var (model, choice, plan, details) = PinnedRecommendationFixture();
        switch (scenario)
        {
            case "new-revision-same-size": details!.Revision = plan.Revision = new string('2', 40); break;
            case "different-path-same-size": choice.FilePaths[0] = plan.Parts[0].RepoFilePath = "other.gguf"; break;
            case "different-hash-same-size": plan.Parts[0].Sha256 = new string('b', 64); break;
            case "different-size": plan.Parts[0].SizeBytes++; break;
            case "old-core": plan.SupportsExpectedPublisherFiles = false; break;
            case "extra-projector": plan.Projector = new() { FileName = "mmproj.gguf" }; break;
            case "missing-text-scope": plan.TextWeightsOnly = false; break;
            case "changed-plan-terms": plan.TextWeightsPublisherDeclaredLicense = "apache-2.0"; break;
            case "changed-license": details!.License = "apache-2.0"; break;
            case "unavailable-license-evidence": details = null; break;
            case "wrong-display-name": plan.Parts[0].FileName = "different-part.gguf"; break;
            case "missing-display-name": plan.Parts[0].FileName = ""; break;
        }
        List<RecommendedModelPublisherFile>? pins =
            ModelHubSplitSetPresentation.PinDiscoveryPlan(model, choice, plan, details);
        Assert.Equal(admitted, pins is not null);
        if (admitted)
        {
            RecommendedModelPublisherFile pin = Assert.Single(pins!);
            Assert.NotSame(model.ProviderFiles[0], pin);
            Assert.Equal((model.ProviderFiles[0].Path, model.ProviderFiles[0].SizeBytes, model.ProviderFiles[0].Sha256),
                (pin.Path, pin.SizeBytes, pin.Sha256));
        }
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("new-advice", false)]
    [InlineData("replaced-model", false)]
    [InlineData("expired-catalog", false)]
    [InlineData("offline", false)]
    public void A_review_cannot_queue_after_the_displayed_recommendation_changes(string scenario, bool admitted)
    {
        var (model, _, _, _) = PinnedRecommendationFixture();
        DateTimeOffset now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        model.ProviderObservedUtc = now.UtcDateTime;
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = now.UtcDateTime,
            Candidates = [new() { Model = model, LicenseStatus = "permissive" }]
        };
        FirstModelAdvice current = advice;
        switch (scenario)
        {
            case "new-advice": current = new() { DiscoveryFirst = true, Candidates = advice.Candidates }; break;
            case "replaced-model": advice.Candidates[0].Model = model.Clone(); break;
            case "expired-catalog": now = now.AddHours(25); break;
            case "offline": advice.OfflineMode = true; break;
        }
        Assert.Equal(admitted,
            ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(advice, current, model, now));
    }

    private static (RecommendedModel Model, ModelQuantChoice Choice, ModelDownloadPlan Plan, ModelRepoDetails? Details)
        PinnedRecommendationFixture()
    {
        string revision = new('1', 40), sha = new('a', 64);
        const string repo = "publisher/fixture";
        const string leaf = "fixture-Q4_K_M.gguf";
        var model = new RecommendedModel
        {
            Id = "fixture-recommendation", HuggingFaceRepoId = repo, ChosenQuant = "Q4_K_M", EstimatedSizeBytes = 100,
            SourceKind = "discovered", ProviderRevision = revision, PublicUngatedVerified = true, DeclaredLicense = "mit",
            ProviderFiles = [new() { Path = leaf, SizeBytes = 100, Sha256 = sha }]
        };
        var choice = new ModelQuantChoice { Quantization = "Q4_K_M", SetName = leaf, FilePaths = [leaf], PartCount = 1 };
        var plan = new ModelDownloadPlan
        {
            RepoId = repo, SetName = leaf, Revision = revision, Quantization = "Q4_K_M", PartCount = 1,
            Parts = [new() { Index = 1, FileName = leaf, RepoFilePath = leaf, SizeBytes = 100, Sha256 = sha }],
            SupportsExpectedPublisherFiles = true, TextWeightsOnly = true, TextWeightsPublisherDeclaredLicense = "mit"
        };
        return (model, choice, plan, new() { RepoId = repo, Revision = revision, License = "mit" });
    }

    [Fact]
    public void RecommendedModel_RejectsAnUnrelatedSearchResultInsteadOfDownloadingAnotherRepository()
    {
        var unrelated = new ModelSearchResult
        {
            RepoId = "other/gguf",
            QuantChoices = new()
            {
                new ModelQuantChoice { SetName = "other-Q4_K_M", Quantization = "Q4_K_M", Complete = true, PartCount = 1 }
            }
        };
        Assert.Null(ModelHubSplitSetPresentation.PickRecommendedSet(
            new[] { unrelated }, "expected/gguf", "Q4_K_M"));
    }

    [Fact]
    public void RecommendedModel_ChoosesCompleteSplitSetAtSuggestedQuantization()
    {
        var repo = new ModelSearchResult
        {
            RepoId = "publisher/gguf",
            QuantChoices = new()
            {
                new ModelQuantChoice { SetName = "broken", Quantization = "Q4_K_M", Complete = false, PartCount = 3 },
                new ModelQuantChoice { SetName = "complete", Quantization = "Q4_K_M", Complete = true, IsSplit = true, PartCount = 3 },
                new ModelQuantChoice { SetName = "tiny", Quantization = "Q3_K_M", Complete = true, PartCount = 1 }
            }
        };
        var selected = Assert.IsType<ModelHubSplitSetPresentation.RecommendedSetOption>(
            ModelHubSplitSetPresentation.PickRecommendedSet(new[] { repo }, "PUBLISHER/GGUF", "q4_k_m"));

        Assert.Equal("publisher/gguf", selected.RepoId);
        Assert.Equal("complete", selected.Choice.SetName);
        Assert.Equal(3, selected.Choice.PartCount);
    }

    [Fact]
    public void RecommendedModel_RefusesRepositoryWithoutAnyCompleteSet()
    {
        var repo = new ModelSearchResult
        {
            RepoId = "publisher/gguf",
            QuantChoices = new()
            {
                new ModelQuantChoice { SetName = "incomplete", Quantization = "Q4_K_M", Complete = false, PartCount = 2 }
            }
        };
        Assert.Null(ModelHubSplitSetPresentation.PickRecommendedSet(
            new[] { repo }, "publisher/gguf", "Q4_K_M"));
    }

    [Fact]
    public void Incomplete_library_row_offers_resume_only_with_source_identity_and_removes_the_whole_set()
    {
        var model = new ManagedModelInfo
        {
            FileName = "model-00001-of-00003.gguf",
            RepoId = "owner/repository",
            Quantization = "Q4_K_M",
            Provenance = new ModelDownloadProvenance { RepoFilePath = "Q4_K_M/model-00001-of-00003.gguf" },
            SplitSet = new ManagedModelSplitInfo
            {
                SetName = "model-Q4_K_M",
                PartCount = 3,
                Complete = false,
                PartFileNames = new() { "model-00001-of-00003.gguf", "model-00003-of-00003.gguf" },
                MissingPartIndexes = new() { 2 }
            }
        };

        ModelHubSplitSetPresentation.IncompleteSetRow row =
            Assert.IsType<ModelHubSplitSetPresentation.IncompleteSetRow>(ModelHubSplitSetPresentation.BuildIncompleteSetRow(model));

        Assert.True(row.CanResume);
        Assert.Equal("owner/repository", row.RepoId);
        Assert.Equal("Q4_K_M", row.Quantization);
        Assert.Equal("model-Q4_K_M", row.SetName);
        Assert.Equal("Q4_K_M", row.Directory);
        Assert.Equal(3, row.PartCount);
        Assert.Equal("model-00001-of-00003.gguf", row.RemoveFileName);
        Assert.Contains("missing part 2 of 3", row.Note);

        // Flat managed filenames can lose quantisation that was encoded only in the repository folder.
        // Saved source directory and set name still identify the exact plan.
        model.Quantization = "unknown";
        row = Assert.IsType<ModelHubSplitSetPresentation.IncompleteSetRow>(ModelHubSplitSetPresentation.BuildIncompleteSetRow(model));
        Assert.True(row.CanResume);
        Assert.Null(row.Quantization);

        model.Provenance = null;
        row = Assert.IsType<ModelHubSplitSetPresentation.IncompleteSetRow>(ModelHubSplitSetPresentation.BuildIncompleteSetRow(model));
        Assert.False(row.CanResume);

        model.RepoId = null;
        row = Assert.IsType<ModelHubSplitSetPresentation.IncompleteSetRow>(ModelHubSplitSetPresentation.BuildIncompleteSetRow(model));
        Assert.False(row.CanResume);
        Assert.Equal("model-00001-of-00003.gguf", row.RemoveFileName);
    }
}
