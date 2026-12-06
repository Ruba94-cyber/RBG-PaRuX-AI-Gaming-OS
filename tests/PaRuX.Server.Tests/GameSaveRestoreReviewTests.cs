using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveRestoreReviewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-restore-reviewed-").FullName;

    [Theory]
    [InlineData("occupied")]
    [InlineData("same-length")]
    [InlineData("different-target")]
    [InlineData("different-backup")]
    [InlineData("unchanged")]
    public async Task Restore_requires_the_same_reviewed_source_target_and_observed_saves(string scenario)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        string backups = Directory.CreateDirectory(Path.Combine(_root, "backups")).FullName;
        string file = Path.Combine(target, "save.dat");
        string archived = Path.Combine(source, "save.dat");
        File.WriteAllText(archived, "archive");
        if (scenario == "same-length") File.WriteAllText(file, "version1");
        if (scenario == "unchanged") File.WriteAllText(file, "archive");
        var service = new GameSaveBackupService(backups, () => false, () => default);
        var original = await service.CreateAsync(new(source, "A"), default);
        var plan = await service.PlanRestoreAsync(original.Id, target, default);
        Assert.True(plan.Ok, plan.Message);
        Assert.True(GameSaveBackupService.IsRestoreReviewFingerprint(plan.ReviewedFingerprint));
        Assert.Equal(plan.ReviewedFingerprint,
            (await service.PlanRestoreAsync(original.Id, target + Path.DirectorySeparatorChar, default)).ReviewedFingerprint);
        var id = original.Id;
        if (scenario == "occupied" || scenario == "same-length") File.WriteAllText(file, "version2");
        if (scenario == "different-target")
        {
            target = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
            file = Path.Combine(target, "save.dat");
        }
        if (scenario == "different-backup")
        {
            File.WriteAllText(archived, "archive B");
            id = (await service.CreateAsync(new(source, "B"), default)).Id;
        }
        var result = await service.ApplyReviewedRestoreAsync(id, new(target, true) { ReviewedFingerprint = plan.ReviewedFingerprint }, default, () => false);
        if (scenario == "unchanged")
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal("archive", File.ReadAllText(file));
        }
        else
        {
            Assert.False(result.Success);
            Assert.Contains("changed since preview", result.Message);
            if (scenario is "occupied" or "same-length") Assert.Equal("version2", File.ReadAllText(file));
            else Assert.False(File.Exists(file));
        }
        Assert.Equal(0, result.FilesWritten);
        Assert.Null(result.PreRestoreBackupId);
        Assert.Empty(Directory.GetDirectories(target, ".parux-restore-*"));

        if (scenario == "same-length")
        {
            var updated = await service.PlanRestoreAsync(id, target, default);
            var done = await service.ApplyReviewedRestoreAsync(id, new(target, true) { ReviewedFingerprint = updated.ReviewedFingerprint }, default, () => false);
            Assert.True(done.Success, done.Message);
            Assert.Equal(1, done.FilesWritten);
            Assert.True((await service.VerifyAsync(done.PreRestoreBackupId!, default)).Valid);
            Assert.Equal("archive", File.ReadAllText(file));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_write_without_a_review_receipt_is_refused(bool malformed)
    {
        string? fingerprint = malformed ? "invalid" : null;
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        string backups = Directory.CreateDirectory(Path.Combine(_root, "backups")).FullName;
        File.WriteAllText(Path.Combine(source, "save.dat"), "archive");
        var service = new GameSaveBackupService(backups, () => false, () => default);
        var original = await service.CreateAsync(new(source, "A"), default);
        var result = await service.ApplyReviewedRestoreAsync(original.Id,
            new(target, true) { ReviewedFingerprint = fingerprint }, default, () => false);
        Assert.False(result.Success);
        Assert.Equal(0, result.FilesWritten);
        Assert.Null(result.PreRestoreBackupId);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
