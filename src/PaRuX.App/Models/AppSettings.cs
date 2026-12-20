using System;
using System.Collections.Generic;
using System.Threading;
using PaRuX.Contracts;

namespace PaRuX.Models
{
    public class AppSettings
    {
        // New installations default to the approved dark graphite finish. Existing saved choices remain unchanged.
        public string Theme { get; set; } = "Dark";
        /// <summary>Accent colour: "orbit" (the approved PRX Orbit identity, default), a preset id, or "custom" with <see cref="AccentCustomHex"/>.</summary>
        public string AccentId { get; set; } = "orbit";
        /// <summary>#RRGGBB for the "custom" accent; ignored otherwise. An invalid value falls back to Orbit.</summary>
        public string? AccentCustomHex { get; set; }
        /// <summary>Id of the enabled game extension whose library theme is applied on top of the accent (empty = none). The theme is dropped at start if the extension is no longer enabled and valid.</summary>
        /// <summary>Obsolete (gaming-removal step 5): game extension themes were removed; kept for settings.json backward compatibility.</summary>
        public string ActiveLibraryThemeExtensionId { get; set; } = string.Empty;
        /// <summary>Interface language: "en" (default, independent of the Windows display language) or "it".</summary>
        public string UiLanguage { get; set; } = "en";
        public bool StartWithWindows { get; set; }
        public bool StudioModeEnabled { get; set; }
        /// <summary>Last top-level shell tab: "AI" (default, also used for any unknown value) or "Gaming".</summary>
        /// <summary>Obsolete (gaming-removal step 6): AI | Gaming top tabs were collapsed into the Games sidebar item; kept for settings.json backward compatibility.</summary>
        public string LastModeTab { get; set; } = "AI";
        // Gaming library view (remembered between runs). Unknown or invalid values fall back to the defaults.
        // OBSOLETE since gaming-removal step 4 (native library views removed): the GameLibrary* fields below are no longer read or
        // shown. They are kept and still serialised so settings from an older PaRuX load unchanged and a rollback loses nothing.
        /// <summary>Sort: "name" (default), "lastplayed", "playtime" or "recentlyadded".</summary>
        public string GameLibrarySort { get; set; } = "name";
        /// <summary>"grid" (default) or "list".</summary>
        public string GameLibraryLayout { get; set; } = "grid";
        /// <summary>Library grouping: "none" (default), "platform", "source" or "status". Unknown values mean none.</summary>
        public string GameLibraryGroup { get; set; } = "none";
        /// <summary>Cover size of the grid: "small", "medium" (default) or "large". Unknown values mean medium.</summary>
        public string GameLibraryCoverSize { get; set; } = "medium";
        /// <summary>Hide the last-played card and the Continue shelf so the covers start higher on the page (Playnite-style density).</summary>
        public bool GameLibraryCompactTop { get; set; }
        /// <summary>Opt-in: look game covers and descriptions up by name on Steam and Wikipedia (off by default).</summary>
        public bool GameMetadataEnabled { get; set; }
        /// <summary>True once the owner closed the "show covers?" banner in the Gaming library (it never returns).</summary>
        public bool GameMetadataPromptDismissed { get; set; }
        /// <summary>First-visit offer to detect local Steam/Epic/GOG installs. Never scan on boot;
        /// persisted only after an explicit user dismissal or a successful opt-in scan.</summary>
        public bool GameStoreDiscoveryPromptDismissed { get; set; }
        /// <summary>Source filter: empty (all), "steam", "epic", "gog", "manual" or "emulator".</summary>
        public string GameLibrarySource { get; set; } = string.Empty;
        public string GameLibraryPlatform { get; set; } = string.Empty;
        /// <summary>Empty (all), "installed" or "notinstalled".</summary>
        public string GameLibraryInstalled { get; set; } = string.Empty;
        public bool GameLibraryFavoritesOnly { get; set; }
        public string GameLibraryTag { get; set; } = string.Empty;
        public bool GameLibraryShowHidden { get; set; }
        /// <summary>Additive: up to 12 named saved Gaming library filters (see <see cref="GameFilterPresets"/>). Older files load as empty.</summary>
        public List<GameFilterPreset> GameLibraryPresets { get; set; } = new();
        /// <summary>Explicitly saved local emulator setups keyed by emulator ID.</summary>
        public Dictionary<string, EmulatorSetupSettings> EmulatorSetups { get; set; } = new();
        public bool OnboardingCompleted { get; set; }
        /// <summary>What this PC is used for: "both" (also the value for every existing installation and when empty), "ai" or
        /// "gaming". Decides which services start and which workspaces show; changing it never deletes data. See
        /// <c>SetupProfilePolicy</c>.</summary>
        public string SetupProfileId { get; set; } = string.Empty;
        /// <summary>Model Hub suggestion lane the user last picked: "standard" or "uncensored". Empty means not chosen (Standard is shown).</summary>
        public string ModelHubSuggestionLane { get; set; } = string.Empty;
        public bool GuidedTourCompleted { get; set; }
        public string BubbleMode { get; set; } = "AlwaysVisible";
        public int BubbleX { get; set; } = -1;
        public int BubbleY { get; set; } = -1;
        public bool BubbleManuallyPositioned { get; set; }
        public string Hotkey { get; set; } = "Ctrl+Alt+Space";
        /// <summary>Opt-in system-wide dictation (speak, the text is typed into the app that is active). Off until the person turns it on.</summary>
        public bool SystemDictationEnabled { get; set; } = false;
        /// <summary>One registered key combination (toggle: press to start, press again to stop). Never a keyboard hook.</summary>
        public string SystemDictationHotkey { get; set; } = "Ctrl+Alt+D";
        /// <summary>When the person accepted the dictation explanation; empty while it is off.</summary>
        public string SystemDictationAcceptedUtc { get; set; } = string.Empty;
        private TextProfileSelection _defaultProfile = new("AUTO");

        public string DefaultProfile
        {
            get => ObserveDefaultProfile().Value;
            set
            {
                TextProfileSelection current;
                do
                {
                    current = ObserveDefaultProfile();
                    if (string.Equals(current.Value, value, StringComparison.Ordinal)) return;
                } while (!ReferenceEquals(Interlocked.CompareExchange(ref _defaultProfile, new(value), current), current));
            }
        }

        // Process-local observation; not serialized, and never consent to dispatch an alternate lane.
        internal TextProfileSelection ObserveDefaultProfile() => Volatile.Read(ref _defaultProfile);

        internal sealed class TextProfileSelection(string value)
        {
            internal string Value { get; } = value;
            internal bool PermitsStandardComicText => Value is "AUTO" or "STANDARD";
        }

        /// <summary>Controller buttons: PaRuX actions per control and the Console/TV navigation overrides. Version tolerant; a missing or
        /// corrupt value loads as the safe defaults (only a Stadia pad has default bindings).</summary>
        public PaRuX.Services.PadActionSettings PadActions { get; set; } = new();

        /// <summary>Display roles are assigned by the user, never guessed from
        /// HDMI, resolution, EDID vendor or whether a panel is a television.
        /// Only one explicitly TV-marked display can host Console fullscreen.
        /// Windows display IDs may change after reconnecting cables.</summary>
        public List<ConsoleDisplayAssignment> ConsoleDisplays { get; set; } = new();
        public string ConsoleTargetDisplayId { get; set; } = string.Empty;

        /// <summary>Streaming: StableId of the TV to switch to while streaming; empty = leave the display unchanged.</summary>
        public string StreamingScreenStableId { get; set; } = string.Empty;
        /// <summary>Streaming: "RefreshRate", "Resolution", "Hdr" or empty (no mode change).</summary>
        public string StreamingModeKind { get; set; } = string.Empty;
        /// <summary>Streaming: "120", "3840x2160" ... matching <see cref="StreamingModeKind"/>.</summary>
        public string StreamingModeValue { get; set; } = string.Empty;
        /// <summary>Streaming: the owner allowed PaRuX to change that display while streaming (restored on stop). Off by default.</summary>
        public bool StreamingDisplayConsent { get; set; }

        /// <summary>Monitors the owner has seen (connected now or in the past) with the ones chosen as TV (<see cref="ConsoleTvEntry.Selected"/>).
        /// Identified by a hash of the monitor's EDID identity, so a TV is recognised again on any port. A Console start looks for ANY selected
        /// TV that is connected. <see cref="ConsoleDisplays"/> and <see cref="ConsoleTargetDisplayId"/> are derived from this list at each
        /// display read and kept for older readers; a missing value (settings written by an older PaRuX) loads as an empty history.</summary>
        public List<ConsoleTvEntry> ConsoleTvs { get; set; } = new();

        /// <summary>True once the older single-TV choice was turned into a <see cref="ConsoleTvs"/> entry (done once, at the first readable
        /// display list), so a TV the owner later deselects is never selected again from stale legacy roles.</summary>
        public bool ConsoleTvsMigrated { get; set; } = false;

        /// <summary>Opt-in: at launch, when the chosen Console TV (<see cref="ConsoleTargetDisplayId"/>) is connected, open directly in
        /// Console/TV mode on that screen (the Gaming library), so the owner can play from the couch. Off by default.</summary>
        public bool ConsoleStartOnTvWhenPresent { get; set; } = false;

        /// <summary>Independent opt-in for a selected TV newly connected while PaRuX is running. Off by default.</summary>
        public bool ConsoleStartOnTvConnection { get; set; } = false;

        /// <summary>Opt-in, no TV needed: every time PaRuX starts, hand the screen to Playnite Fullscreen (with the theme selected in Playnite,
        /// Aniki ReMake when the owner chose it) and keep PaRuX minimized for the AI. Works with any controller. When Playnite is missing,
        /// skipped or refuses, PaRuX simply opens normally. Off by default.</summary>
        public bool StartInConsoleMode { get; set; } = false;

        /// <summary>What a launch does when <see cref="ConsoleStartOnTvWhenPresent"/> is on but the TV is NOT connected:
        /// "normal" (the usual AI window in desktop mode, the default) or "minimized".</summary>
        public string StartupWithoutTv { get; set; } = "normal";

        /// <summary>Opt-in through choosing a TV, with an independent off switch:
        /// attempt to move only verified, directly launched WINDOWED game processes.
        /// External launchers and exclusive fullscreen are never forcibly rerouted.</summary>
        public bool RouteVerifiedWindowedGamesToTv { get; set; } = true;

        /// <summary>Explicit opt-in: bring the existing fullscreen Console Home
        /// to the foreground only after Core signals a verified owned-game exit
        /// AND confirms the AI resources were restored. Never on manual Return,
        /// game handoffs, splash exits or generic Gaming marker disappearance.</summary>
        /// <remarks>OBSOLETE since gaming-removal step 3 (native Console/TV shell removed): no longer read or shown. Kept and still
        /// serialised so settings written by an older PaRuX load unchanged and a rollback keeps the owner's choice.</remarks>
        public bool AutoShowConsoleAfterVerifiedGameExit { get; set; } = false;

        /// <summary>Opt-in: while Console/TV mode (or a Playnite Fullscreen PaRuX started) is in use, select the Windows power plan
        /// <see cref="ConsolePowerPlanId"/> (an existing plan) and put the previous one back afterwards. Off by default; the Core keeps a
        /// crash-safe restore point and never overrides a plan the owner picked meanwhile.</summary>
        public bool ConsolePowerProfileEnabled { get; set; } = false;

        /// <summary>Optional rule for the sign-in start: a graphics card name fragment (case-insensitive, <c>*</c> wildcards) that must be present
        /// for Console to open (for example an external GPU). Empty = no rule. Only read; nothing about the GPU is ever changed.</summary>
        public string LogonGpuNamePattern { get; set; } = string.Empty;

        /// <summary>Game names (or executable names) the controller "pause / resume" button never pauses, on top of the built-in anti-cheat
        /// refusal. Matched case-insensitively against the running game's profile name and process name. Empty by default.</summary>
        public List<string> PadFreezeExcludedGames { get; set; } = new();
        public string ConsolePowerPlanId { get; set; } = string.Empty;

        /// <summary>Block the Xbox Game Bar (controller Guide button, startup panel, Game DVR capture) for this Windows user while Console
        /// or a PaRuX-started Playnite Fullscreen is in use. On by default but only applied after <see cref="GameBarBlockConsentAsked"/>
        /// (one consent dialog, or turning the Settings switch on). The Core keeps the restore point.</summary>
        public bool BlockXboxGameBar { get; set; } = true;
        public bool GameBarBlockConsentAsked { get; set; } = false;
        /// <summary>Keep the block after Console ends (until the owner turns it off). Off by default.</summary>
        public bool GameBarBlockPermanent { get; set; } = false;

        public int ChatRoutingMirrorVersion { get; set; }
        public int CapabilityRoutingMirrorVersion { get; set; }
        public List<ScopedRoutingOverrideDto> CapabilityRoutingOverrides { get; set; } = new List<ScopedRoutingOverrideDto>();
        public string ChatModelSelection { get; set; } = "parux-auto:balanced";
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ChatRoutingIntentGeneration { get; set; }
        /// <summary>Validated chat appearance theme JSON (ChatAppearancePolicy.Export); null = PaRuX's own look. Re-validated on every load.</summary>
        public string? ChatAppearanceThemeJson { get; set; }
        /// <summary>Model files the user starred in the Chat picker (installed file names, never aliases).</summary>
        public List<string> ChatModelFavourites { get; set; } = new List<string>();
        /// <summary>Most recent manual Chat model choices, newest first.</summary>
        public List<string> ChatModelRecents { get; set; } = new List<string>();
        public string ChatRoutingAutoProfile { get; set; } = "balanced";
        public double ChatAutoMinimumCapabilityRatio { get; set; } = 0.68;
        public double ChatAutoComplexityFloorBoost { get; set; } = 0.24;
        public double ChatAutoBaseCapabilityWeight { get; set; } = 0.46;
        public double ChatAutoBasePerformanceWeight { get; set; } = 0.31;
        public double ChatAutoCompatibilityWeight { get; set; } = 0.16;
        public double ChatAutoLoadedReuseWeight { get; set; } = 0.07;
        public double ChatAutoComplexityCapabilityBoost { get; set; } = 0.26;
        public double ChatAutoComplexityPerformancePenalty { get; set; } = 0.18;

        public string LocalAiRootPath { get; set; } = string.Empty;
        public int MaxImagesPerMessage { get; set; } = 4;
        public int MaxImageMegabytes { get; set; } = 20;
        public int GeneratedImageWidth { get; set; } = 1024;
        public int GeneratedImageHeight { get; set; } = 1024;
        public string GeneratedImagesFolder { get; set; } = string.Empty;
        public int GeneratedVideoWidth { get; set; } = 1280;
        public int GeneratedVideoHeight { get; set; } = 720;
        public double GeneratedVideoDurationSeconds { get; set; } = 5;
        public int GeneratedVideoFps { get; set; } = 24;
        public int GeneratedVideoSteps { get; set; } = 30;
        public string GeneratedVideosFolder { get; set; } = string.Empty;
        public int MaxVideoMegabytes { get; set; } = 500;
        public int MaxDocumentsPerMessage { get; set; } = 4;
        public int MaxDocumentMegabytes { get; set; } = 100;
        public int StorageQuotaGigabytes { get; set; } = 350;
        public int AiStorageBudgetGigabytes { get; set; } = 600;
        public int AiStorageWarningGigabytes { get; set; } = 700;

        /// <summary>Optional editor command used only to open a PaRuX-owned task worktree for review.</summary>
        public string VsCodeCommand { get; set; } = "code";

        /// <summary>When on, a voice message recorded with the Chat microphone is sent right after transcription. Default off: the text is only placed in the prompt box.</summary>
        public bool SendVoiceMessagesAutomatically { get; set; }

        /// <summary>Dictation clean-up: drop spoken hesitation sounds ("um", "uh", "ehm") from the transcript (off by default; no other word is changed).</summary>
        public bool DictationRemoveFillers { get; set; }

        /// <summary>Coding agent may batch 2-6 independent read-only actions into one model step (default on).</summary>
        public bool CodingBatchReadEnabled { get; set; } = true;

        /// <summary>
        /// Coding agent may keep working while read-only advisory child tasks run, instead of pausing
        /// behind them (default on). It never lets a child write, run commands or use the network.
        /// </summary>
        public bool CodingParentContinuationEnabled { get; set; } = true;

        /// <summary>
        /// Permission profile copied into NEW native coding tasks. `offline` is deliberately the
        /// default. `package-fetch` permits only PaRuX-discovered fetch/no-lifecycle-script restore;
        /// `trusted-restore` also permits restore paths that can execute repository/plugin/build
        /// backend code inside the AppContainer. Existing running tasks never inherit later setting
        /// changes.
        /// </summary>
        public string CodingPermissionProfile { get; set; } = "offline";

        public string OpenCodeCommand { get; set; } = "opencode";
        private string _agentCodingWorkspaceRoot = string.Empty;
        /// <summary>Normalized on every write (settings load, Settings text box, folder picker): never a path inside .git.</summary>
        public string AgentCodingWorkspaceRoot
        {
            get => _agentCodingWorkspaceRoot;
            set => _agentCodingWorkspaceRoot = PaRuX.Services.CodingWorkspacePath.Normalize(value);
        }
        public string BinaryAnalysisWorkspaceRoot { get; set; } = string.Empty;
        public List<ComputerAppShortcut> ComputerApps { get; set; } = new List<ComputerAppShortcut>();
        public bool ComputerUseFullAutomationEnabled { get; set; }

        public bool NotifyOnGeneration { get; set; } = true;
        public bool NotifyOnDownloads { get; set; } = true;
        public bool NotifyOnInstalls { get; set; } = true;

        /// <summary>Obsolete (gaming-removal step 5): achievement toasts were removed; kept for settings.json backward compatibility.</summary>
        public bool AchievementToastsEnabled { get; set; } = true;
    }

    public sealed class EmulatorSetupSettings
    {
        public string Executable { get; set; } = string.Empty;
        public string Folder { get; set; } = string.Empty;
        public string Core { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
        public string LaunchMode { get; set; } = string.Empty;
        public string InputProfile { get; set; } = string.Empty;
        public bool Pcsx2BigPicture { get; set; }
    }
}
