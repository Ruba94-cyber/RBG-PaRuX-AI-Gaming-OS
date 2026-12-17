using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// Applies the persistent TV list (<see cref="AppSettings.ConsoleTvs"/>) to a fresh display snapshot and refreshes the older
    /// <see cref="AppSettings.ConsoleDisplays"/> / <see cref="AppSettings.ConsoleTargetDisplayId"/> that window routing, the Playnite
    /// display and game routing still read. Reads settings and a snapshot only: it never touches Windows display settings.
    /// </summary>
    public static class ConsoleTvSettingsSync
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions();

        /// <summary>
        /// Returns true when saved settings changed (the caller saves). An unreadable or partial snapshot changes nothing. A simulated TV (test seam)
        /// is reflected only in <paramref name="result"/> and in the in-memory routing target, never in what the owner saved.
        /// </summary>
        public static bool Apply(AppSettings data, GamingDisplaySnapshotDto? snapshot, ConsoleTvSimulation.Mode simulation,
            DateTime nowUtc, out ConsoleTvSyncResult? result)
        {
            result = null;
            if (snapshot is not { Supported: true, InventoryIncomplete: false }) return false;
            string before = Fingerprint(data) + data.ConsoleTvsMigrated;
            ConsoleTvSyncResult real = ConsoleTvRegistry.Sync(data.ConsoleTvs, snapshot, data.ConsoleDisplays,
                data.ConsoleTargetDisplayId, nowUtc, ConsoleTvSimulation.Mode.Off, migrateLegacy: !data.ConsoleTvsMigrated);
            data.ConsoleTvsMigrated = true;
            data.ConsoleTvs = new List<ConsoleTvEntry>(real.Tvs);
            data.ConsoleDisplays = new List<ConsoleDisplayAssignment>(real.Roles);
            data.ConsoleTargetDisplayId = real.TargetDisplayId;
            bool changed = before != Fingerprint(data) + data.ConsoleTvsMigrated;
            result = simulation == ConsoleTvSimulation.Mode.Off
                ? real
                : ConsoleTvRegistry.Sync(data.ConsoleTvs, snapshot, data.ConsoleDisplays, data.ConsoleTargetDisplayId, nowUtc, simulation, migrateLegacy: false);
            return changed;
        }

        /// <summary>Apply a deliberate owner selection even if live topology is unavailable.
        /// Never turn a remembered alias into a live routing target without complete topology.</summary>
        public static void ApplyOwnerSelection(AppSettings data, GamingDisplaySnapshotDto? snapshot, DateTime nowUtc)
        {
            data.ConsoleTvsMigrated = true;
            if (snapshot is { Supported: true, InventoryIncomplete: false })
            {
                Apply(data, snapshot, ConsoleTvSimulation.Mode.Off, nowUtc, out _);
                return;
            }

            data.ConsoleTargetDisplayId = ConsoleTvRegistry.HasSelection(data.ConsoleTvs)
                ? ConsoleTvRegistry.DisconnectedTargetPlaceholder
                : string.Empty;
        }

        /// <summary>Use on the Settings dispatcher: no await between staging the
        /// exact TV projection, saving it, and reverting a failed save.</summary>
        public static bool TryCommitOwnerSelection(AppSettings data, List<ConsoleTvEntry> selected,
            GamingDisplaySnapshotDto? snapshot, DateTime nowUtc, Func<bool> save)
        {
            var previousTvs = data.ConsoleTvs;
            var previousDisplays = data.ConsoleDisplays;
            string previousTarget = data.ConsoleTargetDisplayId;
            bool previousMigration = data.ConsoleTvsMigrated;
            data.ConsoleTvs = selected;
            ApplyOwnerSelection(data, snapshot, nowUtc);
            var proposedTvs = data.ConsoleTvs;
            var proposedDisplays = data.ConsoleDisplays;
            string proposedTarget = data.ConsoleTargetDisplayId;
            bool proposedMigration = data.ConsoleTvsMigrated;
            if (save()) return true;
            if (ReferenceEquals(data.ConsoleTvs, proposedTvs) &&
                ReferenceEquals(data.ConsoleDisplays, proposedDisplays) &&
                data.ConsoleTargetDisplayId == proposedTarget && data.ConsoleTvsMigrated == proposedMigration)
            {
                data.ConsoleTvs = previousTvs;
                data.ConsoleDisplays = previousDisplays;
                data.ConsoleTargetDisplayId = previousTarget;
                data.ConsoleTvsMigrated = previousMigration;
            }
            return false;
        }

        /// <summary>Reads the topology through <paramref name="provider"/> and applies it. Returns true when settings changed.</summary>
        public static async Task<bool> RefreshAsync(AppSettings data, IConsoleTopologyProvider provider, ConsoleTvSimulation.Mode simulation,
            CancellationToken ct = default)
        {
            GamingDisplaySnapshotDto? snapshot = await provider.ReadAsync(ct).ConfigureAwait(false);
            return Apply(data, snapshot, simulation, DateTime.UtcNow, out _);
        }

        private static string Fingerprint(AppSettings d) =>
            JsonSerializer.Serialize(new
            {
                // "Last seen" is compared by day so a plain start does not rewrite settings.json every time.
                Tvs = d.ConsoleTvs.Select(e => new { e.StableId, e.Name, e.MonitorCode, e.LastDisplayId, e.Selected, Day = e.LastSeenUtc.Date }),
                d.ConsoleDisplays,
                d.ConsoleTargetDisplayId
            }, Json);
    }

    /// <summary>A synchronous edit of one startup preference. Other flags and TV selection
    /// are independent, and a failed write cannot leave the proposed opt-in armed.</summary>
    internal static class ConsoleStartupPreferenceCommit
    {
        internal enum Preference { AlwaysConsole, TvPresentAtStartup }
        internal enum Result { Unchanged, Saved, NotSaved }

        internal static Result TryApplyWithoutTv(AppSettings settings, string? requested, Func<bool> trySave)
        {
            if (requested is not (ConsoleStartupPolicy.FallbackNormal or ConsoleStartupPolicy.FallbackMinimized))
                return Result.Unchanged;

            string previous = settings.StartupWithoutTv;
            if (previous == requested) return Result.Unchanged;
            settings.StartupWithoutTv = requested;
            if (trySave()) return Result.Saved;
            if (settings.StartupWithoutTv == requested) settings.StartupWithoutTv = previous;
            return Result.NotSaved;
        }

        internal static Result TryApply(AppSettings settings, Preference preference, bool requested, Func<bool> trySave)
        {
            bool previous = Read();
            if (previous == requested) return Result.Unchanged;
            Write(requested);
            if (trySave()) return Result.Saved;
            Write(previous);
            return Result.NotSaved;

            bool Read() => preference switch
            {
                Preference.AlwaysConsole => settings.StartInConsoleMode,
                Preference.TvPresentAtStartup => settings.ConsoleStartOnTvWhenPresent,
                _ => throw new ArgumentOutOfRangeException(nameof(preference))
            };

            void Write(bool value)
            {
                if (preference == Preference.AlwaysConsole) settings.StartInConsoleMode = value;
                else settings.ConsoleStartOnTvWhenPresent = value;
            }
        }
    }

    /// <summary>Publish a Console power preference on the Settings dispatcher only after
    /// a successful save. A deliberate saved disable may request existing Core recovery.</summary>
    internal static class ConsolePowerPreferenceCommit
    {
        internal enum Result { Unchanged, Saved, SavedDisable, NotSaved }

        internal static Result TrySetEnabled(AppSettings settings, bool requested, Func<bool> trySave) =>
            Commit(() => settings.ConsolePowerProfileEnabled, value => settings.ConsolePowerProfileEnabled = value,
                requested, EqualityComparer<bool>.Default, trySave, requested ? Result.Saved : Result.SavedDisable);

        internal static Result TrySetPlan(AppSettings settings, string? requested, Func<bool> trySave)
        {
            if (!settings.ConsolePowerProfileEnabled || string.IsNullOrWhiteSpace(requested)) return Result.Unchanged;
            return Commit(() => settings.ConsolePowerPlanId, value => settings.ConsolePowerPlanId = value,
                requested, StringComparer.OrdinalIgnoreCase, trySave, Result.Saved);
        }

        private static Result Commit<T>(Func<T> read, Action<T> set, T requested,
            IEqualityComparer<T> comparer, Func<bool> trySave, Result success)
        {
            T previous = read();
            if (comparer.Equals(previous, requested)) return Result.Unchanged;
            set(requested);
            if (trySave()) return success;
            if (EqualityComparer<T>.Default.Equals(read(), requested)) set(previous);
            return Result.NotSaved;
        }
    }
}
