using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameSaveRestoreDivergenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-restore-divergence-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_same_length_save_is_not_covered_by_the_earlier_safety_snapshot(bool earlierWrite)
    {
        const string archived = "archive-data";
        const string before = "before-data";
        const string newer = "newest-data";
        Assert.Equal(before.Length, newer.Length);

        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        string backups = Directory.CreateDirectory(Path.Combine(_root, "backups")).FullName;
        string first = Path.Combine(target, "a-first.dat");
        string last = Path.Combine(target, "b-last.dat");
        string restoreSnapshot = Path.Combine(_root, "inspect-snapshot");
        Directory.CreateDirectory(restoreSnapshot);

        if (earlierWrite)
        {
            File.WriteAllText(Path.Combine(source, "a-first.dat"), archived);
            File.WriteAllText(first, before);
        }
        File.WriteAllText(Path.Combine(source, "b-last.dat"), archived);
        File.WriteAllText(last, before);
        var ordinary = new GameSaveBackupService(backups, () => false, () => default);
        var original = await ordinary.CreateAsync(new GameSaveBackupRequest(source, "Known backup"), default);

        bool changed = false;
        bool ObserveOrdinaryWriter()
        {
            bool publishStarted = earlierWrite
                ? File.ReadAllText(first) == archived
                : Directory.EnumerateDirectories(target, ".parux-restore-*").Any();
            if (!changed && publishStarted)
            {
                File.WriteAllText(last, newer);
                changed = true;
            }
            return false;
        }

        var service = new GameSaveBackupService(backups, ObserveOrdinaryWriter, () => default);
        var result = await service.RestoreAsync(original.Id, new GameSaveRestoreRequest(target, true), default);

        Assert.True(changed);
        Assert.Equal(newer, File.ReadAllText(last));
        Assert.False(result.Success);
        Assert.Equal(earlierWrite ? 1 : 0, result.FilesWritten);
        Assert.Contains("changed after", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetDirectories(target, ".parux-restore-*"));
        if (earlierWrite) Assert.Equal(archived, File.ReadAllText(first));

        string preRestoreId = Assert.IsType<string>(result.PreRestoreBackupId);
        Assert.True((await ordinary.VerifyAsync(preRestoreId, default)).Valid);
        var recover = await ordinary.RestoreAsync(preRestoreId, new GameSaveRestoreRequest(restoreSnapshot, true), default);
        Assert.True(recover.Success, recover.Message);
        Assert.Equal(before, File.ReadAllText(Path.Combine(restoreSnapshot, "b-last.dat")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
