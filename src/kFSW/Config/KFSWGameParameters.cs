using System.Reflection;

namespace kFSW.Config
{
    /// <summary>
    /// Controls how hardware capability/feature gating behaves across KSP game modes.
    /// </summary>
    public enum CapabilityGatingMode
    {
        AutoByGameMode = 0,
        AlwaysUnlockAll = 1,
        AlwaysEnforceTiers = 2,
    }

    /// <summary>
    /// KSP difficulty and game-mode settings for kFSW flight computers.
    /// </summary>
    public sealed class KFSWGameParameters : GameParameters.CustomParameterNode
    {
        public override string Title => "kFSW Flight Software";

        public override string Section => "kFSW";

        public override string DisplaySection => "kFSW Flight Software";

        public override int SectionOrder => 1;

        public override GameParameters.GameMode GameMode => GameParameters.GameMode.ANY;

        public override bool HasPresets => true;

        [GameParameters.CustomParameterUI(
            "Capability Gating",
            toolTip = "AutoByGameMode unlocks all capabilities in Sandbox and enforces hardware tiers in Career/Science. AlwaysUnlockAll disables feature/capability gating only; Flash volume and cyclesPerTick still scale with hardware tier.")]
        public CapabilityGatingMode capabilityGatingMode = CapabilityGatingMode.AutoByGameMode;

        [GameParameters.CustomParameterUI(
            "CommNet Required for Archive",
            toolTip = "Require an active CommNet connection to KSC for host Archive access. Per-CPU local Flash is always accessible.")]
        public bool enforceCommNetForArchive = true;

        [GameParameters.CustomParameterUI(
            "CommNet Required for Radio IPC",
            toolTip = "Require an active CommNet connection for cross-vessel radio IPC. Same-vessel wired IPC is always accessible.")]
        public bool enforceCommNetForRadioIpc = true;

        /// <summary>
        /// Gets whether capability/feature gating is bypassed in the active game.
        /// Safely returns <c>false</c> when no game is loaded.
        /// </summary>
        public static bool UnlockAllCapabilities
        {
            get
            {
                Game? game = HighLogic.CurrentGame;
                if (game == null)
                {
                    return false;
                }

                KFSWGameParameters? custom = game.Parameters?.CustomParams<KFSWGameParameters>();
                if (custom == null)
                {
                    return game.Mode == Game.Modes.SANDBOX;
                }

                return custom.capabilityGatingMode switch
                {
                    CapabilityGatingMode.AlwaysUnlockAll => true,
                    CapabilityGatingMode.AlwaysEnforceTiers => false,
                    _ => game.Mode == Game.Modes.SANDBOX,
                };
            }
        }

        /// <summary>
        /// Gets whether CommNet connectivity is required for host Archive operations.
        /// Local Flash storage remains accessible regardless of this setting.
        /// </summary>
        public static bool EnforceCommNetForArchive
        {
            get
            {
                Game? game = HighLogic.CurrentGame;
                if (game == null)
                {
                    return true;
                }

                KFSWGameParameters? custom = game.Parameters?.CustomParams<KFSWGameParameters>();
                return custom != null ? custom.enforceCommNetForArchive : true;
            }
        }

        /// <summary>
        /// Gets whether CommNet connectivity is required for cross-vessel radio IPC.
        /// Same-vessel wired IPC remains accessible regardless of this setting.
        /// </summary>
        public static bool EnforceCommNetForRadioIpc
        {
            get
            {
                Game? game = HighLogic.CurrentGame;
                if (game == null)
                {
                    return true;
                }

                KFSWGameParameters? custom = game.Parameters?.CustomParams<KFSWGameParameters>();
                return custom != null ? custom.enforceCommNetForRadioIpc : true;
            }
        }

        /// <summary>
        /// Gets whether stock KSP CommNet is enabled in the active game's difficulty options.
        /// Safely returns <c>false</c> when no game is loaded.
        /// </summary>
        public static bool IsKspCommNetEnabled =>
            HighLogic.CurrentGame?.Parameters?.Difficulty?.EnableCommNet ?? false;

        public override void SetDifficultyPreset(GameParameters.Preset preset)
        {
            if (preset == GameParameters.Preset.Custom)
            {
                return;
            }

            capabilityGatingMode = CapabilityGatingMode.AutoByGameMode;
            enforceCommNetForArchive = true;
            enforceCommNetForRadioIpc = true;
        }

        public override bool Enabled(MemberInfo member, GameParameters parameters) => true;

        public override bool Interactible(MemberInfo member, GameParameters parameters) => true;
    }
}
