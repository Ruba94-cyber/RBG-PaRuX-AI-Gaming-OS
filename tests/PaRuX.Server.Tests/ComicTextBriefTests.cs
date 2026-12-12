using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicTextBriefTests
{
    [Theory]
    [InlineData(false, "Visual continuity: ", "Image description: ")]
    [InlineData(true, "Continuità visiva: ", "Descrizione immagine: ")]
    public void Brief_contains_only_ordered_structured_story_text(bool italian, string continuity, string description)
    {
        ComicStoryDraft draft = Sample();
        Assert.Equal($"Lighthouse\n\nThe boat arrives.\n\n{continuity}A red scarf."
            + $"\n\n1. Look!\n{description}Empty dock."
            + $"\n\n2. There!\n{description}Lit doorway.", draft.BuildTextBrief(italian));
    }

    [Fact]
    public void A_current_valid_revision_keeps_its_own_panel_order_without_mutating_the_parent()
    {
        var original = Sample();
        var revision = Assert.IsType<ComicStoryDraft>(original.MovePanel(2, 1));
        string revised = Assert.IsType<string>(revision.BuildTextBrief(false));
        Assert.Contains("1. There!\nImage description: Lit doorway.", revised);
        Assert.Contains("2. Look!\nImage description: Empty dock.", revised);
        Assert.Contains("1. Look!\nImage description: Empty dock.", original.BuildTextBrief(false));
    }

    [Fact]
    public void Invalid_or_ambiguous_panel_structures_have_no_export()
    {
        var original = Sample();
        Assert.Null((original with { Panels = [] }).BuildTextBrief(false));
        Assert.Null((original with { Panels = [original.Panels[1], original.Panels[0]] }).BuildTextBrief(true));
        Assert.Null((original with { Panels = [original.Panels[0], new(2, "Another caption", "empty dock.")] }).BuildTextBrief(false));
        Assert.Null((original with { Narrative = "A stray\nline" }).BuildTextBrief(false));
    }

    private static ComicStoryDraft Sample() => new("Lighthouse", "The boat arrives.", "A red scarf.",
        [new(1, "Look!", "Empty dock."), new(2, "There!", "Lit doorway.")]);
}
