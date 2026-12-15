using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VisibleExactDocumentEvidenceTests
{
    [Fact]
    public void Bounded_current_and_previous_citations_each_show_the_exact_requested_value()
    {
        var current = Hit(1, "inventory.txt", new string('x', 430) + " 🏮 INV_2026_884 : 24 lamps (current indexed snapshot).");
        var prior = Hit(2, "inventory.txt", new string('y', 440) + " INV_2026_884 : 18 lamps (previous indexed snapshot).", previous: true);
        var plan = DocumentChatPlanner.Plan("INV_2026_884", [current, prior]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("no language model or live file check", plan.Text);
        Assert.Equal(2, plan.Text.Split('\n').Count(line => line.Contains("INV_2026_884")));
        Assert.Contains("INV_2026_884 : 24 lamps", plan.Text);
        Assert.Contains("INV_2026_884 : 18 lamps", plan.Text);
        Assert.Contains("[Previous indexed version: " + prior.Citation + "]", plan.Text);
        Assert.Equal(new[] { current.Citation, "Previous indexed version: " + prior.Citation }, plan.Citations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Current_answer_and_receipt_refer_only_to_the_same_visible_evidence(bool stream)
    {
        var first = Hit(1, "fixtures.txt", "INV_2026_884 : 24 lamps.");
        var second = Hit(2, "records.txt", "INV_2026_885 : 18 lights.");
        var repeated = new[]
        {
            Hit(3, "other.txt", "INV_2026_884 : 20 lamps."),
            Hit(4, "older.txt", "INV_2026_884 : 12 lamps.")
        };
        var filenameOnly = Hit(5, "irrelevant.txt", "Metadata unrelated to this lookup.", match: "lexical");
        var plan = DocumentChatPlanner.Plan("INV_2026_884 INV_2026_885", [first, .. repeated, second, filenameOnly]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("[fixtures.txt, p. 1] INV_2026_884 : 24 lamps.", plan.Text);
        Assert.Contains("[records.txt, p. 2] INV_2026_885 : 18 lights.", plan.Text);
        Assert.Equal(new[] { first.Citation, second.Citation, repeated[0].Citation }, plan.Citations);
        Assert.DoesNotContain(plan.Hits, hit => hit == filenameOnly || hit == repeated[1]);

        var http = new DefaultHttpContext();
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        await DocumentChatResponder.WriteAsync(http.Response, stream, plan, default);
        string body = Encoding.UTF8.GetString(buffer.ToArray());
        if (!stream)
        {
            using var json = JsonDocument.Parse(body);
            var receipt = json.RootElement.GetProperty("parux_document_answer");
            Assert.False(receipt.GetProperty("usedModel").GetBoolean());
            Assert.Equal(plan.Citations, receipt.GetProperty("sources").EnumerateArray().Select(s => s.GetString()));
        }
        else
        {
            Assert.Contains("\"usedModel\":false", body);
            Assert.Contains("\"parux_event\":\"rag_sources\"", body);
            Assert.Contains("records.txt, p. 2", body);
            Assert.DoesNotContain("irrelevant.txt", body);
            Assert.DoesNotContain("older.txt", body);
        }
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("lexical")]
    public void A_single_code_reasoning_request_requires_the_whole_code_in_passage_text(string match)
    {
        var decoy = Hit(1, "AB-204.txt", "Explanation for AB-204.extra: ninety-nine lamps.", match: match)
            with { Relevance = 2 };
        var plan = DocumentChatPlanner.Plan("Explain AB-204", [decoy]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.Empty(plan.Hits);
        Assert.Empty(plan.Citations);
    }

    [Fact]
    public void Exact_rank_decoys_are_not_forwarded_with_a_genuine_code_for_reasoning()
    {
        var decoy = Hit(1, "wrong.txt", "Rule AB-204.REV: use ninety-nine lamps.");
        var proof = Hit(2, "rules.txt", "Use twenty-four lamps for AB-204.");
        var plan = DocumentChatPlanner.Plan("Explain AB-204", [decoy, proof]);
        Assert.Equal(DocumentChatKind.NeedsModel, plan.Kind);
        Assert.Equal(proof, Assert.Single(plan.Hits));
        Assert.Equal(proof.Citation, Assert.Single(plan.Citations));
    }

    [Fact]
    public void A_full_whole_token_stays_visible_and_does_not_inherit_the_value_of_a_longer_identifier()
    {
        var hit = Hit(1, "inventory.txt",
            "INV_2026_884_REV : 99 wrong lamps.\n" + new string('x', 460) + " INV_2026_884 : 24 correct lamps.");
        var plan = DocumentChatPlanner.Plan("INV_2026_884", [hit]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("INV_2026_884 : 24 correct lamps.", plan.Text);
        Assert.DoesNotContain("99 wrong lamps", plan.Text);
    }

    [Fact]
    public void A_passage_can_show_multiple_rows_without_picking_a_conflicting_value_silently()
    {
        var hit = Hit(1, "inventory.txt", "INV_2026_884 : 24 lamps (west).\n"
            + "Unrelated crate record.\n" + "INV_2026_884 : 18 lamps (east).");
        var plan = DocumentChatPlanner.Plan("INV_2026_884", [hit]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("24 lamps (west)", plan.Text);
        Assert.Contains("18 lamps (east)", plan.Text);
        Assert.DoesNotContain("Unrelated crate", plan.Text);
        Assert.Single(plan.Citations);
    }

    [Fact]
    public void Multiple_far_apart_identifiers_can_share_one_citation_without_hiding_either_value()
    {
        var hit = Hit(1, "inventory.txt", "INV_2026_884 : 24 lamps. " + new string('x', 580)
            + " INV_2026_885 : 18 lights.");
        var plan = DocumentChatPlanner.Plan("INV_2026_884 INV_2026_885", [hit]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("INV_2026_884 : 24 lamps.", plan.Text);
        Assert.Contains("INV_2026_885 : 18 lights.", plan.Text);
        Assert.Single(plan.Hits);
        Assert.Single(plan.Citations);
    }

    [Fact]
    public void More_distinct_required_passages_than_the_visible_budget_does_not_claim_partial_success()
    {
        var hits = Enumerable.Range(1, 4)
            .Select(i => Hit(i, "inventory.txt", $"INV_2026_88{i} : {i} lamps.")).ToArray();
        var plan = DocumentChatPlanner.Plan("INV_2026_881 INV_2026_882 INV_2026_883 INV_2026_884", hits);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.Empty(plan.Citations);
        Assert.DoesNotContain("lamps", plan.Text);
    }

    [Fact]
    public void Cannot_claim_an_exact_answer_when_the_full_identifier_cannot_be_shown()
    {
        string identifier = "INV_" + new string('a', 500);
        var plan = DocumentChatPlanner.Plan(identifier, [Hit(1, "inventory.txt", identifier + " : 24 lamps.")]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.Empty(plan.Citations);
        Assert.Empty(plan.Hits);
        Assert.DoesNotContain("24 lamps", plan.Text);
    }

    [Fact]
    public void Sentence_period_is_displayed_but_a_qualified_identifier_is_not_a_match()
    {
        var hit = Hit(1, "inventory.txt", "Use 24 lamps for INV_2026_884.");
        var wrong = Hit(2, "wrong.txt", "Use 99 lamps for INV_2026_884.REV.");
        var plan = DocumentChatPlanner.Plan("INV_2026_884", [wrong, hit]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Contains("24 lamps for INV_2026_884.", plan.Text);
        Assert.Equal(hit.Citation, Assert.Single(plan.Citations));
        Assert.DoesNotContain("99 lamps", plan.Text);
    }

    [Fact]
    public void Exact_rank_alone_does_not_turn_partial_tokens_into_visible_evidence()
    {
        var plan = DocumentChatPlanner.Plan("INV_2026_884", [Hit(1, "inventory.txt", "INV_2026_884_REV : 24 lamps.")]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.Empty(plan.Citations);
    }

    [Fact]
    public void A_bounded_excerpt_never_splits_a_surrogate_pair_or_exceeds_its_budget()
    {
        string row = new string('x', 180) + " 🏮 " + new string('b', 87)
            + " INV_2026_884 : 24 lamps. " + new string('x', 400);
        var hit = Hit(1, "fixtures.txt", row);
        var plan = DocumentChatPlanner.Plan("INV_2026_884", [hit]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        string bullet = Assert.Single(plan.Text.Split('\n').Where(line => line.StartsWith("- [")));
        string excerpt = bullet[(bullet.IndexOf("] ", StringComparison.Ordinal) + 2)..];
        Assert.InRange(excerpt.Length, 1, 400);
        Assert.Contains("INV_2026_884 : 24 lamps.", excerpt);
        Assert.True(new UTF8Encoding(false, true).GetByteCount(excerpt) > 0);
    }

    [Theory]
    [InlineData("\U00010400INV_2026_884")] // supplementary-plane letter before the code
    [InlineData("INV_2026_884\U0001D7D9")] // supplementary-plane digit after the code
    [InlineData("INV_2026_884.\U00010400")] // dot followed by a qualified identifier
    [InlineData("INV_2026_884\u0301")] // combining code extension
    [InlineData("a\u0301INV_2026_884")]
    [InlineData("INV_2026_884\u2011REV")] // nonbreaking hyphen
    [InlineData("INV_2026_884\u200DREV")] // zero-width joiner
    [InlineData("INV_2026_884\u203FREV")] // connector punctuation
    public void Unicode_identifier_extensions_do_not_turn_exact_rank_into_a_different_code_citation(string extended)
    {
        var wrong = Hit(1, "sibling.txt", extended + " : 99 unrelated lamps.");
        var answer = DocumentChatPlanner.Plan("INV_2026_884", [wrong]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, answer.Kind);
        Assert.Empty(answer.Citations);
        Assert.Empty(answer.Hits);

        var right = Hit(2, "exact.txt", "☀ INV_2026_884 : 24 lamps.");
        var verified = DocumentChatPlanner.Plan("INV_2026_884", [wrong, right]);
        Assert.Equal(DocumentChatKind.Deterministic, verified.Kind);
        Assert.Contains("INV_2026_884 : 24 lamps.", verified.Text);
        Assert.Equal(right.Citation, Assert.Single(verified.Citations));
        Assert.DoesNotContain("99 unrelated lamps", verified.Text);
    }

    [Theory]
    [InlineData("🏮INV_2026_884🏮")]
    [InlineData("INV_2026_884—replacement")]
    [InlineData("(INV_2026_884).")]
    public void Real_symbols_and_sentence_punctuation_still_separate_an_exact_code(string row)
    {
        var hit = Hit(1, "exact.txt", row);
        var plan = DocumentChatPlanner.Plan("INV_2026_884", [hit]);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        Assert.Equal(hit.Citation, Assert.Single(plan.Citations));
        Assert.Contains(row, plan.Text);
    }

    [Fact]
    public void A_clipped_window_or_undecodable_neighbor_cannot_prove_a_whole_identifier()
    {
        const string code = "INV_2026_884";
        string decorated = "start " + code + "\u0301";
        Assert.Equal(-1, DocumentExactEvidence.FindWholeTerm(decorated, code, 6, 6 + code.Length));
        Assert.False(DocumentExactEvidence.ContainsWholeTerm("\uD800" + code, code));
        Assert.False(DocumentExactEvidence.ContainsWholeTerm(code + "\uDC00", code));
    }

    private static KnowledgeHit Hit(int page, string file, string text, bool previous = false, string match = "exact") =>
        new(page, "selected/" + file, file, text, new(Page: page), 1.0, match) { IsPreviousIndexedVersion = previous };
}
