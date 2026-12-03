using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EmulatorSaveFolderUiContractTests
{
    [Fact]
    public void Nullable_readback_and_explicit_save_consent_follow_the_web_contract()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var empty = JsonSerializer.Deserialize<EmulatorSaveFolderDto>("""{"folder":null}""", options);
        Assert.NotNull(empty);
        Assert.Null(empty.Folder);
        var bound = JsonSerializer.Deserialize<EmulatorSaveFolderDto>("""{"folder":"C:/Games/Saves"}""", options);
        Assert.Equal("C:/Games/Saves", bound?.Folder);
        using var consent = JsonDocument.Parse(JsonSerializer.Serialize(new SetEmulatorSaveFolderDto("C:/Games/Saves", true), options));
        Assert.Equal("C:/Games/Saves", consent.RootElement.GetProperty("folder").GetString());
        Assert.True(consent.RootElement.GetProperty("confirm").GetBoolean());
        using var backup = JsonDocument.Parse(JsonSerializer.Serialize(new CreateEmulatorSaveFolderBackupDto("C:/Games/Saves", true), options));
        Assert.Equal("C:/Games/Saves", backup.RootElement.GetProperty("folder").GetString());
        Assert.True(backup.RootElement.GetProperty("confirm").GetBoolean());
    }

    [Fact]
    public void Source_only_saves_after_confirm_and_reports_saved_or_cleared_only_after_readback()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "PaRuX.App"))) dir = dir.Parent;
        Assert.NotNull(dir);
        string view = File.ReadAllText(Path.Combine(dir.FullName, "src", "PaRuX.App", "Views", "ManualGameLibraryView.EmulatorSaves.cs"));
        Assert.Contains("if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;", view, StringComparison.Ordinal);
        Assert.Contains("saved.Succeeded ? await client.GetEmulatorSaveFolderAsync(game.Id)", view, StringComparison.Ordinal);
        Assert.Contains("cleared.Succeeded ? await client.GetEmulatorSaveFolderAsync(game.Id)", view, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateGameSaveBackupAsync", view, StringComparison.Ordinal);
        Assert.DoesNotContain("ExecuteGameSaveRestoreAsync", view, StringComparison.Ordinal);
    }

    [Fact]
    public void Remembered_folder_backup_needs_separate_cancel_default_confirmation()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "PaRuX.App"))) dir = dir.Parent;
        Assert.NotNull(dir);
        string view = File.ReadAllText(Path.Combine(dir.FullName, "src", "PaRuX.App", "Views", "ManualGameLibraryView.EmulatorSaves.cs"));
        string backup = view[view.IndexOf("private async Task BackupRememberedEmulatorFolderAsync(", StringComparison.Ordinal)..];
        int cancelDefault = backup.IndexOf("DefaultButton = ContentDialogButton.Close", StringComparison.Ordinal);
        int confirmation = backup.IndexOf("if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;", StringComparison.Ordinal);
        int dispatch = backup.IndexOf("CreateEmulatorSaveFolderBackupAsync(game.Id, reviewedFolder)", StringComparison.Ordinal);
        Assert.True(cancelDefault >= 0 && confirmation > cancelDefault && dispatch > confirmation);
        Assert.Contains("ArchiveSha256.Length: 64", backup, StringComparison.Ordinal);
    }

    [Fact]
    public void Scoped_backup_page_can_report_excluded_receipts_and_a_cursor_without_results()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var page = JsonSerializer.Deserialize<EmulatorSaveBackupPageDto>(
            """{"backups":[],"nextAfter":"abc","excludedCount":2}""", options);
        Assert.NotNull(page);
        Assert.Empty(page.Backups);
        Assert.Equal("abc", page.NextAfter);
        Assert.Equal(2, page.ExcludedCount);
    }

    [Fact]
    public void Scoped_restore_preview_carries_the_exact_reviewed_folder_and_checksum_without_write_consent()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string sha = new('a', 64);
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(new PreviewEmulatorSaveRestoreDto("C:/Games/Saves", sha), options));
        Assert.Equal(new[] { "folder", "archiveSha256" }, body.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("C:/Games/Saves", body.RootElement.GetProperty("folder").GetString());
        Assert.Equal(sha, body.RootElement.GetProperty("archiveSha256").GetString());
    }
}
