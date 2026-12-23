using System.Text.RegularExpressions;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Italian for the sentences and built-in names the server produces: reason codes and stable ids.</summary>
public sealed class ServerNoteItalianTests
{
    private static string Root()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("PaRuX.sln not found.");
    }

    private static string Italian(UiNote note) => ServerNoteText.Localize(note, "EN", italian: true);

    [Fact]
    public void Every_reason_code_the_server_writes_has_Italian()
    {
        var firstArgument = new Regex(@"UiNote\.Of\(([^,;{}]*)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        var codes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(Path.Combine(Root(), "src", "PaRuX.Server"), "*.cs", SearchOption.AllDirectories))
            foreach (Match call in firstArgument.Matches(File.ReadAllText(file)))
                foreach (Match literal in Regex.Matches(call.Groups[1].Value, "\"([A-Za-z0-9_]+)\""))
                    codes.Add(literal.Groups[1].Value);

        Assert.True(codes.Count > 30, "The scan no longer finds the server's reason codes.");
        // Prefixes are completed at run time; their full codes are listed here.
        codes.RemoveWhere(code => code.EndsWith('_') || code == "family_unsupported");
        foreach (string suffix in new[] { "Fits", "Offload", "Unknown", "TooLarge" }) codes.Add("auto_fit_" + suffix);
        foreach (string suffix in new[] { "fits", "offload", "too_large", "unknown" }) codes.Add("managed_" + suffix);
        foreach (string state in new[] { "AiReady", "EnteringGaming", "GamingLocal", "GamingRemote", "ExitingGaming", "GameSuspended", "RestoringAi", "Error" })
            codes.Add("gaming_" + state);

        string[] missing = codes.Where(code => Italian(UiNote.Of(code, "1", "2", "3")) == "EN").ToArray();
        Assert.True(missing.Length == 0, "No Italian for: " + string.Join(", ", missing));
    }

    [Fact]
    public void An_unknown_code_or_English_UI_keeps_the_server_sentence()
    {
        Assert.Equal("EN", Italian(UiNote.Of("not_a_code")));
        Assert.Equal("EN", Italian(UiNote.Of("best_fit").Then(UiNote.Of("not_a_code"))));
        Assert.Equal("EN", ServerNoteText.Localize(UiNote.Of("best_fit"), "EN", italian: false));
        Assert.Equal("EN", ServerNoteText.Localize(null, "EN", italian: true));
    }

    [Fact]
    public void Every_catalogue_model_has_an_Italian_description_and_category()
    {
        foreach (var model in RecommendedModelsService.List)
        {
            Assert.True(ModelCatalogText.Description(model.Id, model.Description, italian: true) != model.Description, model.Id);
            Assert.True(ModelCatalogText.Category(model.Category, italian: true) != model.Category, model.Category);
            Assert.Equal(model.Description, ModelCatalogText.Description(model.Id, model.Description, italian: false));
        }
    }

    [Fact]
    public void Built_in_names_are_Italian_and_user_items_stay_as_written()
    {
        foreach (var category in ManagedDesktopStorageQuota.Categories("root"))
            Assert.NotEqual(category.Name, BuiltInText.StorageCategory(category.Name, italian: true));
        foreach (var source in PaRuX.Server.DesktopIntegration.DesktopIntegrationCatalog.All)
        {
            Assert.NotEqual(source.WhatItReads, BuiltInText.SourceReads(source.Id, source.WhatItReads, italian: true));
            Assert.Equal(source.WhatItReads, BuiltInText.SourceReads(source.Id, source.WhatItReads, italian: false));
        }
        Assert.Equal("Concisa", BuiltInText.PersonaName("concise", "Concise", builtIn: true, italian: true));
        Assert.Equal("Concise", BuiltInText.PersonaName("concise", "Concise", builtIn: false, italian: true));
        Assert.Equal("Launcher di giochi: Steam", BuiltInText.GamingProvider("launcher", "Steam", "Game launcher: Steam", italian: true));
    }

    [Fact]
    public void Routing_override_texts_have_an_Italian_version()
    {
        var italian = CapabilityOverridePresenter.GetStateOptions(italian: true);
        var english = CapabilityOverridePresenter.GetStateOptions();
        for (int i = 0; i < english.Count; i++)
        {
            Assert.NotEqual(english[i].Label, italian[i].Label);
            Assert.NotEqual(english[i].Explanation, italian[i].Explanation);
        }
        Assert.Equal("Automatico · decide PaRuX", italian[0].Label);
        Assert.Equal("Per Forza serve un modello.", CapabilityOverridePresenter.Validate("force", null, italian: true).ErrorMessage);
    }
}
