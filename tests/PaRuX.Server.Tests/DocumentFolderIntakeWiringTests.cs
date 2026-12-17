using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentFolderIntakeWiringTests
{
    [Fact]
    public void Picker_drop_and_broad_confirmation_use_the_same_retirable_folder_visit()
    {
        const string relative = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relative))) dir = dir.Parent;
        Assert.NotNull(dir);
        string view = File.ReadAllText(Path.Combine(dir.FullName, relative));
        int picker = view.IndexOf("private async Task AddFolderAsync()", StringComparison.Ordinal);
        int fileImporter = view.IndexOf("private Func<bool> CaptureFileImportVisit()", picker, StringComparison.Ordinal);
        string selection = view[picker..fileImporter];
        Assert.Contains("_folderIntakeVisit.Begin(CaptureFileImportVisit())", selection);
        Assert.Contains("if (!visit.IsCurrent() || folder == null) return;", selection);
        Assert.Contains("AddFolderPathAsync(folder.Path, visit)", selection);
        Assert.Contains("_folderIntakeVisit.Retire();", view);
        Assert.Contains("AddFolderPathAsync(dropped.Path, folderVisit)", view);
        Assert.Contains("DocumentFolderIntake.RunAsync(folderPath, visit", view);
        Assert.Contains("visit.IsCurrent() && await dialog.ShowAsync() == ContentDialogResult.Primary && visit.IsCurrent()", view);
        Assert.Contains("ct.Register(() =>", view);
        Assert.Contains("CloseButtonText = T(\"Cancel\", \"Annulla\"), DefaultButton = ContentDialogButton.Close", view);
        Assert.Contains("Folder registered, but indexing was not confirmed.", view);
    }
}
