using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedManagedAliasStoreTests
{
    private const string Name = "candidate-Q4.gguf";

    [Theory]
    [InlineData("Studio", "Studio", true)]
    [InlineData(" Modello più veloce ", "Modello più veloce", true)]
    [InlineData(" ", null, true)]
    [InlineData("Model\tother", null, false)]
    [InlineData("Model\r\nother", null, false)]
    [InlineData("Model\u202Eother", null, false)]
    [InlineData("Model\u2028other", null, false)]
    public void Display_alias_is_a_bounded_one_line_name_or_explicit_clear(string input, string? expected, bool valid)
    {
        Assert.Equal(valid, ManagedModelAliasText.TryNormalize(input, out string? actual));
        Assert.Equal(expected, actual);
        Assert.False(ManagedModelAliasText.TryNormalize(new string('x', 65), out _));
        Assert.False(ManagedModelAliasText.TryNormalize(new string((char)0xD800, 1), out _));
    }

    [Fact]
    public void Adding_and_clearing_alias_preserves_model_bytes_and_other_saved_aliases()
    {
        WithLibrary((directory, path, sidecar, review) =>
        {
            File.WriteAllText(sidecar, """{"other.gguf":"Other local model"}""");
            var added = ReviewedManagedAliasStore.Apply(directory, review with { Alias = " Studio " }, default);
            Assert.Equal("Studio", added.Alias);
            Assert.True(ManagedModelAliasText.Confirms(review with { Alias = "Studio" }, added));
            Assert.Contains("Other local model", File.ReadAllText(sidecar));
            var removed = ReviewedManagedAliasStore.Apply(directory, review with { PreviousAlias = "Studio", Alias = "" }, default);
            Assert.Null(removed.Alias);
            Assert.True(ManagedModelAliasText.Confirms(review with { PreviousAlias = "Studio", Alias = null }, removed));
            Assert.DoesNotContain(Name, File.ReadAllText(sidecar));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.partial"));
        });
    }

    [Theory]
    [InlineData("size")]
    [InlineData("date")]
    [InlineData("same-name-case")]
    [InlineData("alias-changed")]
    [InlineData("alias-case-key")]
    [InlineData("malformed-sidecar")]
    [InlineData("duplicate-sidecar")]
    [InlineData("invalid-new-alias")]
    public void Conflict_does_not_replace_the_preexisting_sidecar(string defect)
    {
        WithLibrary((directory, path, sidecar, review) =>
        {
            string stored = """{"other.gguf":"Other"}""";
            switch (defect)
            {
                case "size": review = review with { SizeBytes = 3 }; break;
                case "date": review = review with { LastWriteUtc = review.LastWriteUtc.AddMinutes(-1) }; break;
                case "same-name-case": review = review with { FileName = Name.ToUpperInvariant() }; break;
                case "alias-changed": stored = """{"candidate-Q4.gguf":"New existing choice"}"""; break;
                case "alias-case-key": stored = """{"CANDIDATE-Q4.GGUF":"Old name"}"""; break;
                case "malformed-sidecar": stored = "not json"; break;
                case "duplicate-sidecar": stored = """{"other.gguf":"one","other.gguf":"other"}"""; break;
                case "invalid-new-alias": review = review with { Alias = "bad\nname" }; break;
            }
            File.WriteAllText(sidecar, stored);
            Exception? failure = Record.Exception(() => ReviewedManagedAliasStore.Apply(directory, review, default));
            Assert.True(failure is IOException or InvalidDataException or JsonException, failure?.GetType().Name);
            Assert.Equal(stored, File.ReadAllText(sidecar));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(directory, "*.partial"));
        });
    }

    [Fact]
    public void Alias_receipt_must_match_exact_metadata_and_requested_value()
    {
        WithLibrary((directory, _, _, review) =>
        {
            var receipt = ReviewedManagedAliasStore.Apply(directory, review, default);
            Assert.True(ManagedModelAliasText.Confirms(review, receipt));
            Assert.False(ManagedModelAliasText.Confirms(review, receipt with { Alias = null }));
            Assert.False(ManagedModelAliasText.Confirms(review, receipt with { FileName = "different.gguf" }));
            Assert.False(ManagedModelAliasText.Confirms(review, receipt with { SizeBytes = 1 }));
            Assert.False(ManagedModelAliasText.Confirms(review, receipt with { LastWriteUtc = review.LastWriteUtc.AddMinutes(-1) }));
        });
    }

    [Fact]
    public void Alias_action_is_attested_one_shot_and_separate_from_legacy_alias_and_model_operations()
    {
        string view = Read("src/PaRuX.App/Views/ModelHubView.cs");
        Assert.Contains("await EditInstalledAliasAsync(model, card, aliasPeer, alias)", view);
        int first = view.IndexOf("private async Task EditInstalledAliasAsync(", StringComparison.Ordinal);
        Assert.True(first >= 0);
        string action = view[first..view.IndexOf("private void SetBusy", first, StringComparison.Ordinal)];
        Assert.Contains("TryReadReviewedCoreIdentity() == peer", action);
        Assert.Contains("ResolveBoundInstalledFile(binding, _managedModels)", action);
        Assert.Contains("if (await confirm.ShowAsync() != ContentDialogResult.Primary", action);
        Assert.Contains("review, peer, CancellationToken.None", action);
        Assert.Contains("ManagedModelAliasText.Confirms(review, receipt)", action);
        Assert.DoesNotContain("SetAliasAsync(", action);
        Assert.DoesNotContain("SetChatPreferenceAsync(", action);
        Assert.DoesNotContain("RefreshAllAsync(", action);

        string endpoint = Read("src/PaRuX.Server/Program.cs");
        int route = endpoint.IndexOf("app.MapPost(\"/api/v1/models/library/reviewed-alias\"", StringComparison.Ordinal);
        int existing = endpoint.IndexOf("app.MapPost(\"/api/v1/models/library/{fileName}/alias\"", StringComparison.Ordinal);
        Assert.True(route >= 0 && route < existing);
        Assert.Contains("RequireDesktopOwner()", endpoint[route..existing]);
    }

    private static string Read(string relative)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, relative)))
                return File.ReadAllText(Path.Combine(dir.FullName, relative));
        throw new FileNotFoundException(relative);
    }

    private static void WithLibrary(Action<string, string, string, ManagedModelAliasReview> action)
    {
        string directory = Path.Combine(Path.GetTempPath(), "px-alias-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, Name);
            File.WriteAllBytes(path, [1, 2, 3, 4]);
            action(directory, path, Path.Combine(directory, ".aliases.json"),
                new(Name, 4, File.GetLastWriteTimeUtc(path), null, "Studio"));
        }
        finally { Directory.Delete(directory, true); }
    }
}
