using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaSetupSpeechFileChecksTests
{
    [Theory]
    [InlineData(false, "did not verify", "Open local speech file checks")]
    [InlineData(true, "non ha verificato", "Apri i controlli dei file locali")]
    public void The_completed_guided_speech_plan_only_offers_navigation_to_local_file_checks(
        bool italian, string unverified, string button)
    {
        MediaSetupStatus status = ObserveSpeechPackages(installed: true);
        Assert.True(status.InventoryReady);
        Assert.True(status.Ready);
        Assert.False(MediaSetupPresenter.Present(status, "speech", italian).Visible);
        var fileChecks = Assert.IsType<MediaSetupCardModel>(PresentSpeechFileChecks("speech", status, italian));
        Assert.True(fileChecks.Visible);
        Assert.True(fileChecks.ButtonEnabled);
        Assert.False(fileChecks.ShowProgress);
        Assert.Contains(unverified, fileChecks.Detail);
        Assert.Contains("Parakeet", fileChecks.Detail);
        Assert.Equal(button, fileChecks.ButtonLabel);
    }

    [Theory]
    [InlineData("image")]
    [InlineData("edit")]
    [InlineData("video")]
    [InlineData("music")]
    [InlineData("cutout")]
    [InlineData("pending")]
    [InlineData("unavailable")]
    [InlineData("contradictory-readiness")]
    [InlineData("foreign-step")]
    [InlineData("duplicate")]
    [InlineData("error")]
    [InlineData("active")]
    [InlineData("foreign-offer")]
    public void Unconfirmed_foreign_or_active_receipts_never_offer_speech_settings_navigation(string mode)
    {
        MediaSetupStatus status = ObserveSpeechPackages(installed: mode != "pending");
        string type = "speech";
        switch (mode)
        {
            case "pending": Assert.False(status.Ready); break;
            case "unavailable": Assert.Null(PresentSpeechFileChecks("speech", null, false)); return;
            case "contradictory-readiness": status.InventoryReady = false; break;
            case "foreign-step": status.Steps[0].Id = "image-checkpoint"; break;
            case "duplicate": status.Steps.Add(status.Steps[0]); break;
            case "error": status.Error = "The observation failed"; break;
            case "active": status.State = "running"; break;
            case "foreign-offer": status.CheckpointOffer = new string('a', 64); break;
            default: type = mode; break;
        }
        Assert.Null(PresentSpeechFileChecks(type, status, false));
    }

    private static MediaSetupStatus ObserveSpeechPackages(bool installed)
    {
        var local = Directory.CreateTempSubdirectory("parux-speech-package-receipt-");
        try
        {
            var service = new MediaSetupService(null!, null!, internet: new InternetSettingsService(local.FullName))
            {
                PlanOverride = (_, _) => MediaSetupPlanner.PlanSpeech(sttInstalled: installed, ttsInstalled: installed)
            };
            return service.GetStatus("speech", discover: true);
        }
        finally { local.Delete(recursive: true); }
    }

    internal static MediaSetupCardModel? PresentSpeechFileChecks(string type, MediaSetupStatus? status, bool italian) =>
        typeof(MediaSetupPresenter).GetMethod("PresentSpeechFileChecks", BindingFlags.Static | BindingFlags.NonPublic)
            ?.Invoke(null, [type, status, italian]) as MediaSetupCardModel;
}
