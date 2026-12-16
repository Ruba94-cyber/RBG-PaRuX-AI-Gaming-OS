using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Services;

namespace PaRuX;

/// <summary>
/// Opt-in Console power plan. Only does anything when the owner turned it on in Settings > Gaming and picked an existing Windows power
/// plan. The Core owns the restore point (crash-safe, never overrides a plan the owner changed meanwhile); this partial only asks it to
/// apply when Console/TV or a PaRuX-started Playnite Fullscreen begins and to restore when it ends. A refusal is logged, never forced.
/// </summary>
public sealed partial class MainWindow
{
    internal async Task ApplyConsolePowerProfileAsync()
    {
        try
        {
            var data = SettingsStore.Current.Data;
            if (!data.ConsolePowerProfileEnabled || string.IsNullOrWhiteSpace(data.ConsolePowerPlanId) || App.IsShuttingDown) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var result = await PlayniteClient.Current.ApplyPowerProfileAsync(data.ConsolePowerPlanId, timeout.Token).ConfigureAwait(false);
            Log.Write("Console power plan: " + (result.Succeeded ? "applied" : "not applied (" + result.Error + ")"));
        }
        catch (Exception ex) { Log.Write("Console power plan apply failed: " + ex.GetType().Name); }
    }

    private async Task RestoreConsolePowerProfileAsync(Task apply)
    {
        try
        {
            // The ending handoff must not restore before its admitted apply settles.
            await apply.ConfigureAwait(false);
            // Restore is harmless when nothing is applied, and must also run if the owner switched the option off meanwhile.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var result = await PlayniteClient.Current.RestorePowerProfileAsync(timeout.Token).ConfigureAwait(false);
            if (!result.Succeeded) Log.Write("Console power plan restore failed: " + result.Error);
        }
        catch (Exception ex) { Log.Write("Console power plan restore failed: " + ex.GetType().Name); }
    }
}
