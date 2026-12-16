using System;
using System.Collections.Generic;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests
{
    public class CodingTaskReviewModelTests
    {
        [Fact]
        public void Review_pages_show_open_findings_beyond_the_old_fixed_prefix()
        {
            var entries = Enumerable.Range(0, 70).Select(i => Finding(i, "fixed")).ToList();
            entries.Add(Finding(70, "open"));
            entries.Add(Finding(71, "accepted"));
            entries.Add(Finding(72, "open"));
            var pages = new CodingReviewFindingPages(entries);

            Assert.Equal(2, pages.OpenCount);
            Assert.Equal(73, pages.Total);
            Assert.Equal(3, pages.PageCount);
            Assert.Equal(new[] { "70", "72", "71", "0" }, pages.GetPage(0).Take(4).Select(f => f.Id));
            Assert.Equal(new[] { 30, 30, 13 }, Enumerable.Range(0, pages.PageCount).Select(p => pages.GetPage(p).Count));
            Assert.Equal(73, Enumerable.Range(0, pages.PageCount).SelectMany(pages.GetPage).Select(f => f.Id).Distinct().Count());
            Assert.Equal("69", pages.GetPage(2)[^1].Id);
            Assert.Equal("0", entries[0].Id);
            Assert.Equal("fixed", entries[0].State);
        }

        [Theory]
        [InlineData(0, 1, 0)]
        [InlineData(30, 1, 30)]
        [InlineData(60, 2, 30)]
        [InlineData(61, 3, 1)]
        public void Review_page_bounds_keep_empty_and_exact_multiples_navigable(int count, int pageCount, int lastSize)
        {
            var pages = new CodingReviewFindingPages(Enumerable.Range(0, count).Select(i => Finding(i, "unknown")));
            Assert.Equal(pageCount, pages.PageCount);
            Assert.Equal(lastSize, pages.GetPage(pageCount - 1).Count);
            Assert.Empty(pages.GetPage(-1));
            Assert.Empty(pages.GetPage(pageCount));
            Assert.Empty(pages.GetPage(int.MaxValue));
            Assert.Equal(0, pages.OpenCount);
        }

        [Fact]
        public void File_filter_finds_later_pages_and_keeps_stable_open_first_order()
        {
            var entries = Enumerable.Range(0, 90).Select(i => Finding(i, "accepted")).ToArray();
            foreach (var item in entries) item.File = "src/other.cs";
            entries[71].File = "Src/Controller[1].cs";
            entries[75].File = "src/Controller[1].cs";
            entries[75].State = "open";
            entries[81].File = "src/Controller1.cs";
            entries[81].Message = "src/Controller[1].cs";

            var all = new CodingReviewFindingPages(entries);
            var results = all.FilterByFile(@"  SRC\Controller[1]  ");
            Assert.Equal(90, all.Total);
            Assert.Equal(2, results.Total);
            Assert.Equal(1, results.OpenCount);
            Assert.Equal(new[] { "75", "71" }, results.GetPage(0).Select(item => item.Id));
            Assert.Equal(0, results.ClampPage(2));
            Assert.Same(all, all.FilterByFile(" "));
        }

        [Theory]
        [InlineData("*")]
        [InlineData("missing")]
        [InlineData("src/\nother.cs")]
        public void File_filter_does_not_expand_patterns_or_invalid_queries(string query)
        {
            var finding = Finding(1, "open");
            finding.File = "src/other.cs";
            var all = new CodingReviewFindingPages(new[] { finding });

            Assert.Empty(all.FilterByFile(query).GetPage(0));
            Assert.Empty(all.FilterByFile(new string('x', CodingReviewFindingPages.MaximumFileFilterLength + 1)).GetPage(0));
            Assert.Single(all.GetPage(0));
        }

        [Fact]
        public void Open_only_is_an_independent_read_only_filter_and_preserves_task_order()
        {
            var entries = Enumerable.Range(0, 68).Select(i => Finding(i, i % 2 == 0 ? "fixed" : "open")).ToArray();
            entries[65].File = @"src\target.cs";
            entries[64].File = "src/target.cs";
            entries[66].State = "accepted";
            entries[66].File = "src/target.cs";
            entries[1].File = "src/target.cs";

            var all = new CodingReviewFindingPages(entries);
            var open = all.OnlyOpen();
            Assert.Equal(34, open.Total);
            Assert.Equal(2, open.PageCount);
            Assert.Equal(new[] { "61", "63", "65", "67" }, open.GetPage(1).Select(item => item.Id));
            Assert.Equal(new[] { "1", "65" }, open.FilterByFile("SRC/target").GetPage(0).Select(item => item.Id));
            Assert.Equal(4, all.FilterByFile("SRC/target").Total);
            Assert.Equal(68, all.Total);
            Assert.Equal("fixed", entries[64].State);
            Assert.Same(open, open.OnlyOpen());
        }

        [Fact]
        public void Exact_path_group_finds_the_same_file_across_pages_without_case_or_suffix_aliases()
        {
            var entries = Enumerable.Range(0, 100).Select(i => Finding(i, "accepted")).ToArray();
            foreach (var item in entries) item.File = "src/other/Controller.cs";
            entries[70].File = "src/feature/Controller.cs";
            entries[77].File = "src/feature/Controller.cs";
            entries[77].State = "open";
            entries[79].File = "src/feature/Controller.cs";
            entries[79].State = "open";
            entries[80].File = "SRC/feature/Controller.cs";
            entries[80].State = "open";
            entries[81].File = "src/feature/Controller.cs.backup";
            entries[81].State = "open";
            entries[82].File = @"src\feature\Controller.cs";
            entries[82].State = "open";
            var all = new CodingReviewFindingPages(entries);

            var group = all.FilterByFile("Controller.cs").FilterByExactFileGroup("src/feature/Controller.cs");
            Assert.Equal(new[] { "77", "79", "70" }, group.GetPage(0).Select(item => item.Id));
            Assert.Equal(new[] { "77", "79" }, group.OnlyOpen().GetPage(0).Select(item => item.Id));
            Assert.Equal(0, group.ClampPage(3));
            Assert.Equal(100, all.Total);
            Assert.Equal("accepted", entries[70].State);
        }

        [Theory]
        [InlineData("My Project/Controller.cs", "My Project/Controller.cs")]
        [InlineData("src/Contrôleur.cs", @"src/Contr\u00F4leur.cs")]
        [InlineData("src/Controller[1].cs", "src/Controller[1].cs")]
        [InlineData("../Controller.cs", null)]
        [InlineData("C:/Controller.cs", null)]
        [InlineData("src/With\nControl.cs", null)]
        [InlineData("src/ bad.cs", null)]
        [InlineData("src/Trailing .cs ", null)]
        public void Exact_groups_use_a_bounded_visible_literal_path(string raw, string? visible) =>
            Assert.Equal(visible, CodingReviewFindingPages.DisplayExactFileGroup(raw));

        [Fact]
        public void Missing_or_undisplayable_group_never_expands_to_other_results()
        {
            var other = Finding(1, "open");
            other.File = "src/controller.cs";
            var all = new CodingReviewFindingPages(new[] { other });
            Assert.Empty(all.FilterByExactFileGroup("src/removed.cs").GetPage(0));
            Assert.Empty(all.FilterByExactFileGroup("../src/controller.cs").GetPage(0));
            Assert.Empty(all.FilterByExactFileGroup(new string(' ', 513)).GetPage(0));
            Assert.Same(all, all.FilterByExactFileGroup(null));
        }

        [Theory]
        [InlineData("accepted")]
        [InlineData("rejected")]
        [InlineData("fixed")]
        [InlineData("unknown")]
        public void No_open_state_means_one_empty_page_not_a_mutated_finding(string state)
        {
            var all = new CodingReviewFindingPages(new[] { Finding(1, state) });
            var open = all.OnlyOpen();
            Assert.Equal(1, open.PageCount);
            Assert.Empty(open.GetPage(0));
            Assert.Equal(state, Assert.Single(all.GetPage(0)).State);
        }

        [Fact]
        public void Review_only_publish_or_clear_refreshes_without_replacing_the_whole_card()
        {
            var empty = CodingReviewCardObservation.Capture("running|agent", null);
            var first = CodingReviewCardObservation.Capture("running|agent", """{"findings":[{"state":"open"}]}""");
            var changed = CodingReviewCardObservation.Capture("running|agent", """{"findings":[{"state":"fixed"}]}""");
            Assert.Equal(CodingReviewRefreshKind.WholeCard, empty.ChangeFrom(null));
            Assert.Equal(CodingReviewRefreshKind.ReviewOnly, first.ChangeFrom(empty));
            Assert.Equal(CodingReviewRefreshKind.ReviewOnly, changed.ChangeFrom(first));
            Assert.Equal(CodingReviewRefreshKind.ReviewOnly, empty.ChangeFrom(changed));
            Assert.Equal(CodingReviewRefreshKind.Unchanged, first.ChangeFrom(
                CodingReviewCardObservation.Capture("running|agent", """{"findings":[{"state":"open"}]}""")));
            Assert.Equal(CodingReviewRefreshKind.Unchanged, empty.ChangeFrom(
                CodingReviewCardObservation.Capture("running|agent", "  ")));
            Assert.Equal(CodingReviewRefreshKind.WholeCard,
                (changed with { CardSignature = "completed|verified" }).ChangeFrom(first));
            Assert.Equal(64, first.ReviewStatusDigest!.Length);
        }

        [Theory]
        [InlineData(70, 2, 2)]
        [InlineData(31, 2, 1)]
        [InlineData(0, 3, 0)]
        [InlineData(31, -1, 0)]
        public void Review_only_refresh_keeps_the_page_or_clamps_when_findings_disappear(
            int count, int previousPage, int currentPage)
        {
            var pages = new CodingReviewFindingPages(Enumerable.Range(0, count).Select(i => Finding(i, "open")));
            Assert.Equal(currentPage, pages.ClampPage(previousPage));
        }

        private static PaRuX.Contracts.AgentReviewFindingStatusDto Finding(int id, string state) =>
            new() { Id = id.ToString(System.Globalization.CultureInfo.InvariantCulture), State = state };

        [Fact]
        public void Displayed_file_choices_only_bind_to_the_exact_verified_workspace_seen_before_and_after()
        {
            string verified = new('a', 64);
            string different = new('b', 64);
            const string diff = "src/demo.cs | 2 +-";
            string? observation = CodingTaskReviewModel.BindWorkspaceObservation(verified, verified, verified);
            var model = CodingTaskReviewModel.Parse(diff, observation);
            Assert.True(model.MatchesWorkspaceObservation(verified));
            Assert.False(model.MatchesWorkspaceObservation(different));
            Assert.Single(model.CaptureSelection().AcceptedPaths);
            Assert.False(CodingTaskReviewModel.Parse(diff).MatchesWorkspaceObservation(verified));
            Assert.Null(CodingTaskReviewModel.BindWorkspaceObservation(verified, different, verified));
            Assert.Null(CodingTaskReviewModel.BindWorkspaceObservation(verified, verified, different));
            Assert.Null(CodingTaskReviewModel.BindWorkspaceObservation(verified, verified, null));
            Assert.Null(CodingTaskReviewModel.BindWorkspaceObservation(null, null, null));
        }

        [Fact]
        public void Parse_EmptyOrNull_ReturnsEmptyModel()
        {
            var m1 = CodingTaskReviewModel.Parse(null);
            var m2 = CodingTaskReviewModel.Parse("");
            var m3 = CodingTaskReviewModel.Parse("   ");

            Assert.Equal(0, m1.TotalFiles);
            Assert.Equal(0, m2.TotalFiles);
            Assert.Equal(0, m3.TotalFiles);
            Assert.Equal("No changes found to review.", m1.FormatReviewStatus());
        }

        [Fact]
        public void Parse_DiffStatOutput_Reports_line_direction_without_claiming_file_creation_or_deletion()
        {
            string diffStat =
                " src/PaRuX.App/Views/ChatView.cs | 14 ++++++++------\r\n"
                + " README.md                       |  2 +-\r\n"
                + " src/existing_trimmed.txt        | 10 ----------\r\n"
                + " src/existing_extended.cs        | 25 +++++++++++++++++++++++++\r\n"
                + " 4 files changed, 28 insertions(+), 23 deletions(-)";

            var model = CodingTaskReviewModel.Parse(diffStat);

            Assert.Equal(4, model.TotalFiles);
            Assert.True(model.AllAccepted);
            Assert.Equal(4, model.AcceptedCount);
            Assert.Equal(0, model.RejectedCount);

            Assert.Equal("src/PaRuX.App/Views/ChatView.cs", model.Files[0].RelativePath);
            Assert.Equal("Modified", model.Files[0].ChangeKind);

            Assert.Equal("README.md", model.Files[1].RelativePath);
            Assert.Equal("Modified", model.Files[1].ChangeKind);

            Assert.Equal("src/existing_trimmed.txt", model.Files[2].RelativePath);
            Assert.Equal("Lines removed", model.Files[2].ChangeKind);

            Assert.Equal("src/existing_extended.cs", model.Files[3].RelativePath);
            Assert.Equal("Lines inserted", model.Files[3].ChangeKind);
        }

        [Theory]
        [InlineData("src/growing.cs | 15 +++++++++++++++", "src/growing.cs", "Lines inserted")]
        [InlineData("src/shrinking.cs | 2 --", "src/shrinking.cs", "Lines removed")]
        [InlineData("src/normal.cs | 8 ++++----", "src/normal.cs", "Modified")]
        [InlineData("src/assets.dat | Bin 200 -> 100 bytes", "src/assets.dat", "Binary")]
        [InlineData("src/mode_only.cs | 0", "src/mode_only.cs", "Modified")]
        [InlineData("- src/untracked.cs", "src/untracked.cs", "Added")]
        [InlineData("D src/really_deleted.cs", "src/really_deleted.cs", "Deleted")]
        public void Display_kind_does_not_change_the_exact_selected_path(string summary, string path, string kind)
        {
            var model = CodingTaskReviewModel.Parse(summary);
            var file = Assert.Single(model.Files);
            Assert.Equal(kind, file.ChangeKind);
            Assert.Equal(path, Assert.Single(model.CaptureSelection().AcceptedPaths));
            Assert.True(model.SetFileAccepted(path, false));
            Assert.Equal(path, Assert.Single(model.CaptureSelection().RejectedPaths));
        }

        [Fact]
        public void Parse_UntrackedFileList_ExtractsAddedFiles()
        {
            string untracked =
                "New untracked files to apply (2):\n"
                + "- created-by-agent.txt\n"
                + "- scripts/helper.py\n"
                + "Review their contents in the task worktree before confirming.";

            var model = CodingTaskReviewModel.Parse(untracked);

            Assert.Equal(2, model.TotalFiles);
            Assert.Equal("created-by-agent.txt", model.Files[0].RelativePath);
            Assert.Equal("Added", model.Files[0].ChangeKind);
            Assert.Equal("scripts/helper.py", model.Files[1].RelativePath);
            Assert.Equal("Added", model.Files[1].ChangeKind);
        }

        [Fact]
        public void Parse_PorcelainFormat_ExtractsStatus()
        {
            string porcelain =
                "M src/Core.cs\n"
                + "A tests/CoreTests.cs\n"
                + "D old_component.cs\n"
                + "?? untracked.py";

            var model = CodingTaskReviewModel.Parse(porcelain);

            Assert.Equal(4, model.TotalFiles);
            Assert.Equal("Modified", model.Files[0].ChangeKind);
            Assert.Equal("Added", model.Files[1].ChangeKind);
            Assert.Equal("Deleted", model.Files[2].ChangeKind);
            Assert.Equal("Added", model.Files[3].ChangeKind);
        }

        [Fact]
        public void PerFileAcceptReject_UpdatesCountsAndPathLists()
        {
            string input =
                " file1.cs | 5 +++++\n"
                + " file2.cs | 3 +--\n"
                + " file3.cs | 2 --";

            var model = CodingTaskReviewModel.Parse(input);
            Assert.Equal(3, model.TotalFiles);
            Assert.True(model.AllAccepted);

            // Reject file2
            bool ok = model.SetFileAccepted("file2.cs", false);
            Assert.True(ok);
            Assert.False(model.AllAccepted);
            Assert.Equal(2, model.AcceptedCount);
            Assert.Equal(1, model.RejectedCount);
            Assert.True(model.HasAcceptedFiles);

            IReadOnlyList<string> accepted = model.GetAcceptedPaths();
            IReadOnlyList<string> rejected = model.GetRejectedPaths();
            Assert.Equal(new[] { "file1.cs", "file3.cs" }, accepted);
            Assert.Equal(new[] { "file2.cs" }, rejected);

            // Toggle file2 back to accepted
            model.ToggleFile("file2.cs");
            Assert.True(model.AllAccepted);
            Assert.Equal(3, model.AcceptedCount);

            // Reject all
            model.RejectAll();
            Assert.True(model.NoneAccepted);
            Assert.False(model.HasAcceptedFiles);
            Assert.Equal(0, model.AcceptedCount);
            Assert.Equal(3, model.RejectedCount);

            // Accept all
            model.AcceptAll();
            Assert.True(model.AllAccepted);
            Assert.Equal(3, model.AcceptedCount);
        }

        [Fact]
        public void FormatConfirmationSummary_IncludesNoCommitOrPushAndListsChanges()
        {
            string input =
                " fileA.cs | 5 +++++\n"
                + " fileB.cs | 3 +--";

            var model = CodingTaskReviewModel.Parse(input);
            model.SetFileAccepted("fileB.cs", false);

            string summary = model.CaptureSelection().FormatSingleRepositoryConfirmation("MyProject", isShadow: false);

            Assert.Contains("No git commit or push will be executed", summary);
            Assert.Contains("PaRuX will apply 1 accepted file(s) to repository 'MyProject'", summary);
            Assert.Contains("1 rejected file(s) skipped", summary);
            Assert.Contains("+ fileA.cs", summary);
            Assert.Contains("- fileB.cs", summary);
        }

        [Theory]
        [InlineData(0, true, false)]
        [InlineData(1, false, true)]
        [InlineData(2, false, true)]
        public void CapturedSelection_OnlyAllowsWholeSetWhenNoFileIsRejected(
            int rejected, bool allowsWholeSet, bool selectionChanged)
        {
            var model = CodingTaskReviewModel.Parse(" a.cs | 2 +-\n b.cs | 3 ++-");
            CodingReviewSelection original = model.CaptureSelection();
            if (rejected >= 1) model.SetFileAccepted("a.cs", false);
            if (rejected >= 2) model.SetFileAccepted("b.cs", false);
            CodingReviewSelection current = model.CaptureSelection();

            Assert.True(original.AllowsWholeSetApply);
            Assert.Equal(new[] { "a.cs", "b.cs" }, original.AcceptedPaths);
            Assert.Equal(allowsWholeSet, current.AllowsWholeSetApply);
            Assert.Equal(rejected, current.RejectedPaths.Count);
            Assert.Equal(!selectionChanged, original.Matches(current));
            Assert.Throws<System.NotSupportedException>(() =>
                ((IList<string>)original.AcceptedPaths)[0] = "changed.cs");
        }

        [Fact]
        public void CapturedKnownEmptySelection_AllowsWholeReviewWithoutClaimingSelectedFiles()
        {
            var model = CodingTaskReviewModel.Parse(string.Empty);
            CodingReviewSelection empty = model.CaptureSelection();
            Assert.True(empty.AllowsWholeSetApply);
            Assert.False(empty.HasFiles);
            Assert.False(empty.Matches(null));
            Assert.True(empty.Matches(model.CaptureSelection()));
        }

        [Fact]
        public void CapturedSingleSelection_SummaryAndAcceptedPathsSurviveLiveCardMutation()
        {
            var model = CodingTaskReviewModel.Parse(" a.cs | 2 +-\n b.cs | 3 ++-");
            model.SetFileAccepted("b.cs", false);
            CodingReviewSelection selection = model.CaptureSelection();

            model.SetFileAccepted("a.cs", false);
            model.SetFileAccepted("b.cs", true);
            string summary = selection.FormatSingleRepositoryConfirmation("Example", isShadow: true);
            Assert.Equal(new[] { "a.cs" }, selection.AcceptedPaths);
            Assert.Contains("+ a.cs", summary);
            Assert.Contains("- b.cs", summary);
            Assert.DoesNotContain("+ b.cs", summary);
            Assert.False(selection.Matches(model.CaptureSelection()));
        }

        [Fact]
        public void AutomationIdSafePath_SanitizesSpecialCharacters()
        {
            var item = new CodingReviewFileItem
            {
                RelativePath = @"src\PaRuX.App/Views:file.name.cs"
            };

            Assert.Equal("src_PaRuX_App_Views_file_name_cs", item.AutomationIdSafePath);
        }
    }
}
