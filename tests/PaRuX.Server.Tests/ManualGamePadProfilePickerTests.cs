using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManualGamePadProfilePickerTests
{
    [Theory]
    [InlineData("game", false, "Saved entry")]
    [InlineData("GAME", true, "Saved entry")]
    [InlineData("application", false, "Saved entry (application: manual selection only)")]
    [InlineData("Application", true, "Saved entry (applicazione: solo selezione manuale)")]
    [InlineData("unknown", false, "Saved entry (manual selection only)")]
    [InlineData("unknown", true, "Saved entry (solo selezione manuale)")]
    public void Choices_disclose_manual_only_entries_without_renaming_game_titles(string kind, bool italian, string expected)
    {
        var entry = new ManualGameDto("saved-id", "Saved entry", "", Kind: kind);
        Assert.Equal(expected, ManualGamePadProfilePicker.ChoiceLabel(entry, italian));
        Assert.Equal("saved-id", entry.Id);
    }

    [Fact]
    public void A_legacy_entry_is_a_game_and_no_game_label_promises_automatic_switching()
    {
        var legacy = new ManualGameDto("legacy", "Unchanged title", "");
        Assert.Equal(ManualEntryKinds.Game, legacy.Kind);
        Assert.Equal(legacy.Name, ManualGamePadProfilePicker.ChoiceLabel(legacy, italian: false));
    }

    [Fact]
    public void Selection_remains_exact_and_can_restore_an_application_or_game()
    {
        ManualGameDto[] entries = [new("game-id", "Game", ""), new("app-id", "App", "", Kind: ManualEntryKinds.Application)];
        Assert.Equal(1, ManualGamePadProfilePicker.SelectionIndex(entries, "game-id"));
        Assert.Equal(2, ManualGamePadProfilePicker.SelectionIndex(entries, "app-id"));
        Assert.Equal(0, ManualGamePadProfilePicker.SelectionIndex(entries, "APP-ID"));
        Assert.Equal(0, ManualGamePadProfilePicker.SelectionIndex(entries, null));
        Assert.Equal(0, ManualGamePadProfilePicker.SelectionIndex([], "app-id"));
    }

    [Theory]
    [InlineData(false, 0, false, "Could not refresh the saved entries.")]
    [InlineData(false, 4, true, "Impossibile aggiornare le voci salvate.")]
    [InlineData(true, 0, false, "There are no entries in the manual library.")]
    [InlineData(true, 2, true, "Scegli una voce per caricare o salvare il suo profilo.")]
    public void Refresh_failure_is_not_an_empty_library(bool loaded, int count, bool italian, string expected) =>
        Assert.Equal(expected, ManualGamePadProfilePicker.ListStatus(loaded, count, italian));

    [Theory]
    [InlineData(false, "verified launch", "return to AI", "forwarding already", "Playnite", "applications")]
    [InlineData(true, "avvio verificato", "ritorno automatico all’IA", "inoltro del controller già", "Playnite", "applicazioni")]
    public void Help_names_the_conditions_and_the_manual_boundary(bool italian, string verified, string returned,
        string armed, string playnite, string apps)
    {
        string help = ManualGamePadProfilePicker.Help(italian);
        Assert.Contains(verified, help);
        Assert.Contains(returned, help);
        Assert.Contains(armed, help);
        Assert.Contains(playnite, help);
        Assert.Contains(apps, help);
    }
}
