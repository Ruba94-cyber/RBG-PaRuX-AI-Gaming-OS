using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadResumeIdentityBoundaryTests
{
    [Fact]
    public void A_non_http_job_cannot_match_or_write_an_http_resume_identity()
    {
        using var directory = new ScratchDirectory();
        var job = new GameDownloadJob
        {
            Id = "fixture",
            FileName = "manual.zip",
            Directory = directory.Root,
            Kind = GameDownloadKinds.Magnet
        };
        string sidecar = GameDownloadManager.ResumeIdentityPath(job);
        string existing = "v1:" + new string('b', 64);
        File.WriteAllText(sidecar, existing);

        Assert.False(GameDownloadManager.ResumeIdentityMatches(job));
        Assert.Throws<GameDownloadException>(() => GameDownloadManager.WriteResumeIdentity(job));
        Assert.Equal(existing, File.ReadAllText(sidecar));
        Assert.Single(Directory.EnumerateFiles(directory.Root));
    }

    [Fact]
    public void Ordinary_http_resume_identity_preserves_the_existing_v1_bytes()
    {
        using var directory = new ScratchDirectory();
        var job = new GameDownloadJob
        {
            Id = "fixture",
            FileName = "manual.zip",
            Directory = directory.Root,
            Url = new Uri("https://fixture.invalid/manual.zip")
        };
        GameDownloadManager.WriteResumeIdentity(job);
        Assert.Equal("v1:a09f31f38c426eaddc1a84806132ec88324a0014eef55d25e8f1b20bf4b098b3",
            File.ReadAllText(GameDownloadManager.ResumeIdentityPath(job)));
        Assert.True(GameDownloadManager.ResumeIdentityMatches(job));
    }

    private sealed class ScratchDirectory : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("parux-resume-id-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
