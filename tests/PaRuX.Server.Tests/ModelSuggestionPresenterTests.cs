using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests
{
    [EnglishUi]
    public sealed class ModelSuggestionPresenterTests
    {
        private static SuggestionFeedProposalDto Proposal(string key, string fit, string kind = "new_candidate",
            params string[] cohorts) => new()
        {
            Kind = kind, Key = key, Repo = "org/" + key, FitClass = fit, SizeBytes = 4L * 1073741824,
            RepoFilePath = "Q4/model-Q4.gguf", Revision = new string('a', 40), PublisherSha256 = new string('b', 64),
            PublisherObservedUtc = new DateTime(2026, 10, 1, 8, 30, 0, DateTimeKind.Utc),
            Cohorts = cohorts.ToList(), Capability = "general_chat", License = "apache-2.0", Reason = "Criterion: hardware fit."
        };

        private static SuggestionFeedStatusDto Status(string outcome, params SuggestionFeedProposalDto[] proposals) => new()
        {
            LastReport = new SuggestionFeedReportDto { Outcome = outcome, Trigger = "startup", Proposals = proposals.ToList(), FinishedUtc = new DateTime(2026, 10, 1, 8, 30, 0, DateTimeKind.Utc) },
            Fingerprint = new SuggestionFeedFingerprintDto
            {
                SystemRamBytes = 32L * 1073741824,
                Adapters = { new SuggestionFeedAdapterDto { Name = "GPU X", DedicatedVramBytes = 8L * 1073741824 } }
            }
        };

        [Theory]
        [InlineData("en-US", "FitsSharedGpu", "Fits shared GPU memory (system RAM)")]
        [InlineData("en-US", "SharedGpuWithRam", "Fits system RAM (shared GPU)")]
        [InlineData("it-IT", "FitsSharedGpu", "Compatibile con la memoria GPU condivisa (RAM di sistema)")]
        [InlineData("it-IT", "SharedGpuWithRam", "Compatibile con la RAM di sistema (GPU condivisa)")]
        public void Shared_memory_fit_words_never_label_uma_as_dedicated(string culture, string fit, string expected)
        {
            var previous = System.Globalization.CultureInfo.CurrentUICulture;
            try
            {
                System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
                Assert.Equal(expected, ModelSuggestionPresenter.FormatFit(fit));
            }
            finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
        }

        [Fact]
        public void Null_status_is_an_honest_unavailable_state()
        {
            ModelSuggestionSection s = ModelSuggestionPresenter.Present(null, null);
            Assert.Empty(s.Cards);
            Assert.Contains("unavailable", s.EmptyText);
        }

        [Fact]
        public void Empty_report_says_no_suggestions_yet_without_inventing_any()
        {
            ModelSuggestionSection s = ModelSuggestionPresenter.Present(Status("no_change"), null);
            Assert.Empty(s.Cards);
            Assert.StartsWith("No suggestions yet", s.EmptyText);
            Assert.Contains("32 GB RAM", s.HardwareText);
            Assert.Contains("GPU X (8 GB reported adapter memory)", s.HardwareText);
        }

        [Theory]
        [InlineData("skipped_gaming", "Gaming")]
        [InlineData("skipped_disabled", "turned off")]
        [InlineData("error", "failed")]
        public void Empty_state_reflects_the_outcome(string outcome, string expected) =>
            Assert.Contains(expected, ModelSuggestionPresenter.Present(Status(outcome), null).EmptyText);

        [Fact]
        public void Cards_sort_by_fit_then_fresh_cohort_then_key_and_map_chips()
        {
            ModelSuggestionSection s = ModelSuggestionPresenter.Present(Status("ok",
                Proposal("c", "CpuOnly"), Proposal("b", "FitsOnGpu", "new_candidate", "popular"),
                Proposal("a", "FitsOnGpu", "new_candidate", "new", "recently_updated", "bogus"),
                Proposal("d", "SplitWithRam")), null);
            Assert.Equal(new[] { "a", "b", "d", "c" }, s.Cards.Select(c => c.Key));
            Assert.Equal(new[] { "New", "Recently updated" }, s.Cards[0].CohortChips);
            Assert.Equal("On this PC: Fits GPU", s.Cards[0].FitText);
            Assert.Equal("On this PC: GPU/RAM split", s.Cards[2].FitText);
            Assert.Equal("On this PC: CPU-only", s.Cards[3].FitText);
            Assert.Contains("~4.0 GB", s.Cards[0].SizeText);
            Assert.Equal("General chat", s.Cards[0].CapabilityText);
            Assert.Contains("unverified", s.Cards[0].LicenceText);
        }

        [Fact]
        public void Runtime_update_candidate_has_no_download_action()
        {
            ModelSuggestionCard card = ModelSuggestionPresenter.Present(
                Status("ok", Proposal("k", "FitsOnGpu", "candidate_needs_runtime_update")), null).Cards.Single();
            Assert.False(card.CanReviewAndDownload);
            Assert.Contains("runtime", card.RuntimeNoticeText);
            Assert.True(card.CanIgnore);
        }

        [Fact]
        public void New_candidate_missing_licence_stays_visible_without_a_download_action()
        {
            SuggestionFeedProposalDto p = Proposal("k", "FitsOnGpu");
            p.License = null;
            ModelSuggestionCard card = ModelSuggestionPresenter.Present(Status("ok", p), null).Cards.Single();
            Assert.False(card.CanReviewAndDownload);
            Assert.NotNull(card.RuntimeNoticeText);
            Assert.Equal("Licence not declared", card.LicenceText);
        }

        [Fact]
        public void Confirmed_suggestion_shows_the_exact_estimated_file_and_reviewed_publisher_bytes()
        {
            var proposal = Proposal("k", "FitsOnGpu");
            var card = ModelSuggestionPresenter.Present(Status("ok", proposal), null).Cards.Single();
            Assert.True(card.CanReviewAndDownload);
            Assert.Contains(proposal.RepoFilePath!, card.SizeText);
            Assert.Equal(new CandidateUtilityReviewedPublisherPin(proposal.PublisherSha256!, proposal.SizeBytes!.Value),
                card.ExactFile?.Pin);
        }

        [Theory]
        [InlineData("sha")]
        [InlineData("size")]
        [InlineData("revision")]
        [InlineData("path")]
        [InlineData("split")]
        [InlineData("observation")]
        public void Older_or_incomplete_suggestions_never_offer_review_of_a_replacement(string absent)
        {
            var proposal = Proposal("k", "FitsOnGpu");
            switch (absent)
            {
                case "sha": proposal.PublisherSha256 = null; break;
                case "size": proposal.SizeBytes = null; break;
                case "revision": proposal.Revision = "main"; break;
                case "path": proposal.RepoFilePath = null; break;
                case "split": proposal.RepoFilePath = "q4/model-00001-of-00002.gguf"; break;
                case "observation": proposal.PublisherObservedUtc = null; break;
            }
            var card = ModelSuggestionPresenter.Present(Status("ok", proposal), null).Cards.Single();
            Assert.False(card.CanReviewAndDownload);
        }

        [Theory]
        [InlineData("none")]
        [InlineData("sha")]
        [InlineData("size")]
        [InlineData("revision")]
        [InlineData("path")]
        [InlineData("repo")]
        [InlineData("key")]
        [InlineData("access")]
        [InlineData("license")]
        [InlineData("duplicate")]
        [InlineData("ignored")]
        [InlineData("clock")]
        [InlineData("observation")]
        public void Saved_suggestion_binds_only_the_same_whole_file_in_the_current_catalogue(string changed)
        {
            var proposal = Proposal("k", "FitsOnGpu");
            var card = ModelSuggestionPresenter.Present(Status("ok", proposal), null).Cards.Single();
            var now = new DateTime(2026, 10, 1, 8, 30, 0, DateTimeKind.Utc);
            var row = new ModelDiscoveryCandidate
            {
                Key = proposal.Key, RepoId = proposal.Repo!, RepoFilePath = proposal.RepoFilePath!,
                Revision = proposal.Revision!, DeclaredSha256 = proposal.PublisherSha256,
                DeclaredSizeBytes = proposal.SizeBytes, LastSeenUtc = now, PublicUngatedVerified = true,
                DeclaredLicense = proposal.License
            };
            var catalogue = new ModelDiscoveryCatalog { LastSuccessUtc = now, Candidates = { row } };
            switch (changed)
            {
                case "sha": row.DeclaredSha256 = new string('c', 64); break;
                case "size": row.DeclaredSizeBytes++; break;
                case "revision": row.Revision = new string('d', 40); break;
                case "path": row.RepoFilePath = "other-Q4.gguf"; break;
                case "repo": row.RepoId = "other/repo"; break;
                case "key": row.Key = "other-key"; break;
                case "access": row.PublicUngatedVerified = false; break;
                case "license": row.DeclaredLicense = "mit"; break;
                case "duplicate": catalogue.Candidates.Add(row); break;
                case "ignored": row.IgnoredUtc = now; break;
                case "clock": now = now.AddSeconds(-1); break;
                case "observation": row.LastSeenUtc = now.AddSeconds(-1); break;
            }
            var match = card.ExactFile!.Bind(card, catalogue, now);
            if (changed == "none") Assert.Same(row, match);
            else Assert.Null(match);
        }

        [Theory]
        [InlineData(true, 4096L, 'a', true)]
        [InlineData(true, 4097L, 'a', false)]
        [InlineData(true, 4096L, 'b', false)]
        [InlineData(true, null, 'a', false)]
        [InlineData(false, null, 'b', true)]
        public void Candidate_request_roundtrip_only_accepts_reviewed_bytes_or_documented_legacy_shape(
            bool pinned, long? actualSize, char actualDigest, bool expected)
        {
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            var request = new StartCandidateDownloadRequest
            {
                ReviewedPublisherPin = pinned ? new(new string('a', 64), 4096) : null
            };
            string wire = System.Text.Json.JsonSerializer.Serialize(request, options);
            Assert.Equal(pinned, wire.Contains("reviewedPublisherPin", StringComparison.Ordinal));
            var parsed = System.Text.Json.JsonSerializer.Deserialize<StartCandidateDownloadRequest>(wire, options)!;
            Assert.Equal(expected, parsed.MatchesReviewedPublisherBytes(new ModelDiscoveryCandidate
            {
                DeclaredSizeBytes = actualSize, DeclaredSha256 = new string(actualDigest, 64)
            }));
        }

        [Theory]
        [InlineData("queued", true, true, "queued")]
        [InlineData("downloading", true, false, "downloading")]
        [InlineData("failed", true, false, "failed")]
        [InlineData("cancelled", true, false, "cancelled")]
        [InlineData("completed", true, true, "completed")]
        [InlineData("completed", true, false, null)]
        [InlineData("completed", false, true, null)]
        [InlineData("different", true, true, null)]
        public void Download_receipt_never_mistakes_a_refusal_or_different_file_for_success(
            string status, bool sameFile, bool verified, string? expected)
        {
            var proposal = Proposal("k", "FitsOnGpu");
            var file = ModelSuggestionPresenter.Present(Status("ok", proposal), null).Cards.Single().ExactFile!;
            var receipt = new ModelDownloadStatus
            {
                Id = new string('a', 32), FileName = sameFile ? "model-Q4.gguf" : "another.gguf",
                Revision = file.Revision, Status = status, TotalBytes = file.Pin.SizeBytes,
                BytesDownloaded = status == "completed" ? file.Pin.SizeBytes : 0,
                Sha256 = verified ? file.Pin.Sha256 : null, VerificationStatus = verified ? "verified" : null
            };
            Assert.Equal(expected, file.ReadReceipt(receipt, "model-Q4.gguf"));
        }

        [Fact]
        public void Suggestion_reviews_exact_file_and_uses_a_peer_bound_post_instead_of_repository_search()
        {
            string view = ReadSource("src/PaRuX.App/Views/ModelHubView.cs");
            string review = Slice(view, "private async Task ReviewSuggestionAsync", "private async Task IgnoreSuggestionAsync");
            Assert.DoesNotContain("SearchAsync(", review);
            Assert.DoesNotContain("ChooseQuantChoiceAsync(", review);
            Assert.Contains("await dialog.ShowAsync() != ContentDialogResult.Primary", review);
            Assert.Contains("ReferenceEquals(selected, Bind())", review);
            Assert.Contains("DownloadCandidateAsync(selected, (exact, peer, ExactSelectionCurrent))", review);
            string client = Slice(ReadSource("src/PaRuX.App/Services/ModelDownloadClient.cs"),
                "internal async Task<ModelDownloadStatus> StartReviewedCandidateDownloadAsync", "public Task CancelDownloadAsync");
            Assert.Contains("RequireReviewedRecommendationCore(reviewedCore, ct)", client);
            Assert.Contains("SendReviewedAsync<ModelDownloadStatus>(reviewedCore", client);
            Assert.DoesNotContain("EnsureRunningAsync", client);
            Assert.Contains("ReviewedPublisherPin = pin", client);

            string server = Slice(ReadSource("src/PaRuX.Server/Program.cs"),
                "StartCandidateDownloadRequest request", "app.MapGet(\"/api/v1/models/evaluation-jobs/evaluation-only-capability\"");
            Assert.True(server.IndexOf("request.MatchesReviewedPublisherBytes(candidate)", StringComparison.Ordinal) >= 0);
            Assert.True(server.IndexOf("request.MatchesReviewedPublisherBytes(candidate)", StringComparison.Ordinal)
                < server.IndexOf("CreateDiscoveredCandidateDownloadAsync(", StringComparison.Ordinal));
        }

        private static string Slice(string source, string start, string end)
        {
            int from = source.IndexOf(start, StringComparison.Ordinal);
            Assert.True(from >= 0);
            int to = source.IndexOf(end, from + start.Length, StringComparison.Ordinal);
            Assert.True(to > from);
            return source[from..to];
        }

        private static string ReadSource(string name)
        {
            if (System.IO.File.Exists(name)) return System.IO.File.ReadAllText(name);
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, name))) dir = dir.Parent;
            Assert.NotNull(dir);
            return System.IO.File.ReadAllText(System.IO.Path.Combine(dir.FullName, name));
        }

        [Fact]
        public void Runtime_only_kinds_and_invalid_proposals_are_not_cards()
        {
            SuggestionFeedProposalDto noRepo = Proposal("x", "FitsOnGpu");
            noRepo.Repo = null;
            ModelSuggestionSection s = ModelSuggestionPresenter.Present(Status("ok",
                Proposal("r", "FitsOnGpu", "runtime_update"), Proposal("n", "FitsOnGpu", "runtime_note"), noRepo), null);
            Assert.Empty(s.Cards);
        }

        [Fact]
        public void Deferred_and_hidden_keys_are_removed_and_cards_are_bounded()
        {
            SuggestionFeedProposalDto[] many = Enumerable.Range(0, 20).Select(i => Proposal("k" + i.ToString("00"), "FitsOnGpu")).ToArray();
            Assert.Equal(ModelSuggestionPresenter.MaximumCards, ModelSuggestionPresenter.Present(Status("ok", many), null).Cards.Count);
            var deferred = new HashSet<string> { "k00" };
            var hidden = new HashSet<string> { "k01" };
            IReadOnlyList<ModelSuggestionCard> cards = ModelSuggestionPresenter.Present(Status("ok", many), deferred, hidden).Cards;
            Assert.DoesNotContain(cards, c => c.Key is "k00" or "k01");
            ModelSuggestionSection none = ModelSuggestionPresenter.Present(Status("ok", Proposal("k", "CpuOnly")), new HashSet<string> { "k" });
            Assert.Contains("Deferred", none.EmptyText);
        }

        [Theory]
        [InlineData(ModelCohortFilter.All, true)]
        [InlineData(ModelCohortFilter.Popular, true)]
        [InlineData(ModelCohortFilter.New, false)]
        [InlineData(ModelCohortFilter.Updated, false)]
        [InlineData(ModelCohortFilter.Trending, false)]
        public void Cohort_filter_matches_popular_only(ModelCohortFilter filter, bool expected) =>
            Assert.Equal(expected, ModelCohortFilterPresenter.Matches(filter, new[] { "popular" }));

        [Fact]
        public void Cohort_filter_updated_matches_recently_updated_and_empty_matches_only_all()
        {
            Assert.True(ModelCohortFilterPresenter.Matches(ModelCohortFilter.Updated, new[] { "recently_updated" }));
            Assert.False(ModelCohortFilterPresenter.Matches(ModelCohortFilter.Popular, new List<string>()));
            Assert.True(ModelCohortFilterPresenter.Matches(ModelCohortFilter.All, null));
            Assert.Equal("Discovery feed: not recorded", ModelCohortFilterPresenter.CohortLine(null));
            Assert.Equal("Discovery feed: Popular, New", ModelCohortFilterPresenter.CohortLine(new[] { "popular", "new" }));
            Assert.Equal("ModelHub_CohortFilter_Updated", ModelCohortFilterPresenter.AutomationId(ModelCohortFilter.Updated));
        }

        [Theory]
        [InlineData("en-US", "Trending")]
        [InlineData("it-IT", "Di tendenza")]
        public void Trending_filter_and_caption_show_provenance_without_changing_review_authority(
            string culture, string label)
        {
            var previous = System.Globalization.CultureInfo.CurrentUICulture;
            try
            {
                System.Globalization.CultureInfo.CurrentUICulture =
                    System.Globalization.CultureInfo.GetCultureInfo(culture);
                string[] cohorts = { "popular", " Trending ", "trending" };
                Assert.True(ModelCohortFilterPresenter.Matches(ModelCohortFilter.Trending, cohorts));
                Assert.False(ModelCohortFilterPresenter.Matches(ModelCohortFilter.Updated, cohorts));
                Assert.False(ModelCohortFilterPresenter.Matches(ModelCohortFilter.Trending, null));
                Assert.Equal(label, ModelCohortFilterPresenter.Label(ModelCohortFilter.Trending));
                Assert.Equal("ModelHub_CohortFilter_Trending",
                    ModelCohortFilterPresenter.AutomationId(ModelCohortFilter.Trending));
                Assert.Equal("Discovery feed: Popular, " + label, ModelCohortFilterPresenter.CohortLine(cohorts));

                var proposal = Proposal("k", "FitsOnGpu", "candidate_needs_runtime_update", cohorts);
                ModelSuggestionCard card = Assert.Single(ModelSuggestionPresenter.Present(Status("ok", proposal), null).Cards);
                Assert.Equal(new[] { "Popular", label }, card.CohortChips);
                Assert.False(card.CanReviewAndDownload);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentUICulture = previous;
            }
        }

        [Theory]
        [InlineData("abliterated", "abliterated", true)]
        [InlineData("audio", "Audio", true)]
        [InlineData("uncensored-roleplay", "uncensored_roleplay", true)]
        [InlineData("audio", "general", false)]
        [InlineData("All categories", "anything", true)]
        public void Category_filter_handles_every_server_category(string selected, string category, bool expected) =>
            Assert.Equal(expected, ModelCategoryFilter.Matches(selected, category));
    }
}
