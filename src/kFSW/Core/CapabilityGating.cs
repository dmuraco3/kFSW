using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Pure-C# (<c>net472</c>/<c>net8.0</c>, Unity-free) capability parsing, formatting,
    /// tier resolution, and load-time/runtime import &amp; control-mode gating.
    /// </summary>
    public static class CapabilityGating
    {
        private static readonly char[] TokenSeparators = { '|', ',', ' ', '\t', '\r', '\n' };

        private static readonly (KfswCapabilities Flag, string CanonicalName, int Tier)[] OrderedCapabilities =
        {
            (KfswCapabilities.RawControl, "RAW_CONTROL", 1),
            (KfswCapabilities.CookedSteering, "COOKED_STEERING", 1),
            (KfswCapabilities.OrbitSolver, "ORBIT_SOLVER", 2),
            (KfswCapabilities.ManeuverNodes, "MANEUVER_NODES", 2),
            (KfswCapabilities.Timewarp, "TIMEWARP", 2),
            (KfswCapabilities.PartReflection, "PART_REFLECTION", 2),
            (KfswCapabilities.IpcRadio, "IPC_RADIO", 3),
            (KfswCapabilities.TmrVoting, "TMR_VOTING", 3),
        };

        /// <summary>
        /// Parses a capability mask from decimal/hex (<c>0x...</c>) integer, preset
        /// (<c>TIER1</c>, <c>TIER2</c>, <c>TIER3</c>, <c>ALL</c>, <c>NONE</c>), or
        /// pipe/comma/whitespace-delimited flag names. Returns <paramref name="fallback"/>
        /// if <paramref name="raw"/> is empty or contains any unknown/invalid token.
        /// </summary>
        public static KfswCapabilities ParseCapabilities(string? raw, KfswCapabilities fallback)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            string trimmed = raw!.Trim();
            string[] tokens = trimmed.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return fallback;
            }

            KfswCapabilities result = KfswCapabilities.None;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (!TryParseSingleToken(tokens[i], out KfswCapabilities parsed))
                {
                    return fallback;
                }

                result |= parsed;
            }

            return result;
        }

        private static bool TryParseSingleToken(string token, out KfswCapabilities cap)
        {
            string trimmed = token.Trim();
            if (trimmed.Length == 0)
            {
                cap = KfswCapabilities.None;
                return false;
            }

            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                string hexDigits = trimmed.Substring(2);
                if (hexDigits.Length > 0 &&
                    uint.TryParse(hexDigits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hexVal) &&
                    (hexVal & ~(uint)KfswCapabilities.All) == 0u)
                {
                    cap = (KfswCapabilities)hexVal;
                    return true;
                }

                cap = KfswCapabilities.None;
                return false;
            }

            if (uint.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out uint decVal) &&
                (decVal & ~(uint)KfswCapabilities.All) == 0u)
            {
                cap = (KfswCapabilities)decVal;
                return true;
            }

            string normalized = trimmed.Replace("_", string.Empty).ToUpperInvariant();
            switch (normalized)
            {
                case "NONE":
                    cap = KfswCapabilities.None;
                    return true;
                case "ALL":
                    cap = KfswCapabilities.All;
                    return true;
                case "TIER1":
                    cap = KfswCapabilities.Tier1;
                    return true;
                case "TIER2":
                    cap = KfswCapabilities.Tier2;
                    return true;
                case "TIER3":
                    cap = KfswCapabilities.Tier3;
                    return true;
                case "RAWCONTROL":
                    cap = KfswCapabilities.RawControl;
                    return true;
                case "COOKEDSTEERING":
                    cap = KfswCapabilities.CookedSteering;
                    return true;
                case "ORBITSOLVER":
                    cap = KfswCapabilities.OrbitSolver;
                    return true;
                case "MANEUVERNODES":
                    cap = KfswCapabilities.ManeuverNodes;
                    return true;
                case "TIMEWARP":
                    cap = KfswCapabilities.Timewarp;
                    return true;
                case "PARTREFLECTION":
                    cap = KfswCapabilities.PartReflection;
                    return true;
                case "IPCRADIO":
                    cap = KfswCapabilities.IpcRadio;
                    return true;
                case "TMRVOTING":
                    cap = KfswCapabilities.TmrVoting;
                    return true;
                default:
                    cap = KfswCapabilities.None;
                    return false;
            }
        }

        /// <summary>
        /// Formats a capability mask as pipe-separated canonical uppercase names (or <c>"NONE"</c>).
        /// </summary>
        public static string FormatCapabilities(KfswCapabilities caps)
        {
            KfswCapabilities masked = caps & KfswCapabilities.All;
            if (masked == KfswCapabilities.None)
            {
                return "NONE";
            }

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < OrderedCapabilities.Length; i++)
            {
                if ((masked & OrderedCapabilities[i].Flag) != 0)
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('|');
                    }

                    sb.Append(OrderedCapabilities[i].CanonicalName);
                }
            }

            return sb.Length > 0 ? sb.ToString() : "NONE";
        }

        /// <summary>
        /// Returns the canonical uppercase name of a single capability flag.
        /// </summary>
        public static string CapabilityDisplayName(KfswCapabilities singleCap)
        {
            switch (singleCap)
            {
                case KfswCapabilities.None:
                    return "NONE";
                case KfswCapabilities.RawControl:
                    return "RAW_CONTROL";
                case KfswCapabilities.CookedSteering:
                    return "COOKED_STEERING";
                case KfswCapabilities.OrbitSolver:
                    return "ORBIT_SOLVER";
                case KfswCapabilities.ManeuverNodes:
                    return "MANEUVER_NODES";
                case KfswCapabilities.Timewarp:
                    return "TIMEWARP";
                case KfswCapabilities.PartReflection:
                    return "PART_REFLECTION";
                case KfswCapabilities.IpcRadio:
                    return "IPC_RADIO";
                case KfswCapabilities.TmrVoting:
                    return "TMR_VOTING";
                default:
                    return FormatCapabilities(singleCap);
            }
        }

        /// <summary>
        /// Returns the minimum hardware tier (<c>1</c>, <c>2</c>, or <c>3</c>) required for
        /// <paramref name="cap"/>, or <c>0</c> if <see cref="KfswCapabilities.None"/>.
        /// </summary>
        public static int RequiredTierFor(KfswCapabilities cap)
        {
            int maxTier = 0;
            for (int i = 0; i < OrderedCapabilities.Length; i++)
            {
                if ((cap & OrderedCapabilities[i].Flag) != 0 && OrderedCapabilities[i].Tier > maxTier)
                {
                    maxTier = OrderedCapabilities[i].Tier;
                }
            }

            return maxTier;
        }

        /// <summary>
        /// Resolves effective capabilities after applying the <c>UnlockAllCapabilities</c> difficulty toggle.
        /// </summary>
        public static KfswCapabilities ResolveEffective(KfswCapabilities hardwareCaps, bool unlockAllCapabilities)
        {
            return unlockAllCapabilities ? KfswCapabilities.All : (hardwareCaps & KfswCapabilities.All);
        }

        /// <summary>
        /// Returns the hardware capability required to invoke <paramref name="id"/>, or
        /// <see cref="KfswCapabilities.None"/> when ungated.
        /// </summary>
        public static KfswCapabilities GetRequiredCapabilityForImportId(KwasmImportId id)
        {
            switch (id)
            {
                case KwasmImportId.HostPartGetModule:
                case KwasmImportId.HostModuleGetFieldF64:
                case KwasmImportId.HostModuleSetFieldF64:
                case KwasmImportId.HostModuleGetFieldStr:
                case KwasmImportId.HostModuleDoEvent:
                case KwasmImportId.HostModuleDoAction:
                    return KfswCapabilities.PartReflection;

                case KwasmImportId.HostOrbitPredictPosVel:
                case KwasmImportId.HostOrbitGetPatchCount:
                case KwasmImportId.HostOrbitGetPatchInfo:
                    return KfswCapabilities.OrbitSolver;

                case KwasmImportId.HostNodeCreate:
                case KwasmImportId.HostNodeUpdate:
                case KwasmImportId.HostNodeRemove:
                case KwasmImportId.HostNodeGetNext:
                case KwasmImportId.HostNodeGetBurnVector:
                    return KfswCapabilities.ManeuverNodes;

                case KwasmImportId.HostWarpSetRate:
                case KwasmImportId.HostWarpTo:
                case KwasmImportId.HostWarpCancel:
                case KwasmImportId.HostWarpGetStatus:
                    return KfswCapabilities.Timewarp;

                // Same-vessel wired IPC works on Tier 1/2; cross-vessel radio IPC is checked dynamically.
                case KwasmImportId.HostIpcSend:
                default:
                    return KfswCapabilities.None;
            }
        }

        /// <summary>
        /// Returns the hardware capability required by a wasm32 <c>"env"</c> host import symbol name,
        /// or <see cref="KfswCapabilities.None"/> when ungated or unrecognized.
        /// </summary>
        public static KfswCapabilities GetRequiredCapabilityForEnvImport(string? importName)
        {
            if (string.IsNullOrEmpty(importName))
            {
                return KfswCapabilities.None;
            }

            switch (importName)
            {
                case "host_part_get_module":
                case "host_module_get_field_f64":
                case "host_module_set_field_f64":
                case "host_module_get_field_str":
                case "host_module_do_event":
                case "host_module_do_action":
                    return KfswCapabilities.PartReflection;

                case "host_orbit_predict_pos_vel":
                case "host_orbit_get_patch_count":
                case "host_orbit_get_patch_info":
                    return KfswCapabilities.OrbitSolver;

                case "host_node_create":
                case "host_node_update":
                case "host_node_remove":
                case "host_node_get_next":
                case "host_node_get_burn_vector":
                    return KfswCapabilities.ManeuverNodes;

                case "host_warp_set_rate":
                case "host_warp_to":
                case "host_warp_cancel":
                case "host_warp_get_status":
                    return KfswCapabilities.Timewarp;

                default:
                    return KfswCapabilities.None;
            }
        }

        /// <summary>
        /// Inspects a guest module's <c>"env"</c> import symbols against <paramref name="effectiveCaps"/>
        /// and formats a diagnostic message if any required capability is missing.
        /// </summary>
        public static bool CheckModuleImports(
            IEnumerable<string>? envImports,
            KfswCapabilities effectiveCaps,
            string? moduleLabel,
            out KfswCapabilities missingCaps,
            out string errorMessage)
        {
            KfswCapabilities required = KfswCapabilities.None;
            if (envImports != null)
            {
                foreach (string importName in envImports)
                {
                    if (!string.IsNullOrEmpty(importName))
                    {
                        required |= GetRequiredCapabilityForEnvImport(importName);
                    }
                }
            }

            missingCaps = required & ~effectiveCaps;
            if (missingCaps == KfswCapabilities.None)
            {
                errorMessage = string.Empty;
                return true;
            }

            StringBuilder list = new StringBuilder();
            for (int i = 0; i < OrderedCapabilities.Length; i++)
            {
                if ((missingCaps & OrderedCapabilities[i].Flag) != 0)
                {
                    if (list.Length > 0)
                    {
                        list.Append(", ");
                    }

                    list.Append(OrderedCapabilities[i].CanonicalName);
                }
            }

            int tier = RequiredTierFor(missingCaps);
            string label = string.IsNullOrWhiteSpace(moduleLabel) ? "module" : moduleLabel!.Trim();
            errorMessage = $"Cannot load {label}: requires {list} (Tier {tier}+ CPU)";
            return false;
        }

        /// <summary>
        /// Checks whether <paramref name="id"/> is permitted under <paramref name="effectiveCaps"/>.
        /// </summary>
        public static bool CheckImportAllowed(
            KwasmImportId id,
            KfswCapabilities effectiveCaps,
            out KfswCapabilities missingCap)
        {
            KfswCapabilities required = GetRequiredCapabilityForImportId(id);
            missingCap = required & ~effectiveCaps;
            return missingCap == KfswCapabilities.None;
        }

        /// <summary>
        /// Checks whether requested <see cref="ControlModeFlags"/> are permitted under
        /// <paramref name="effectiveCaps"/>.
        /// </summary>
        public static bool CheckControlModeAllowed(
            ControlModeFlags modeFlags,
            KfswCapabilities effectiveCaps,
            out KfswCapabilities missingCap)
        {
            if ((modeFlags & ControlModeFlags.CookedSteering) != 0 &&
                (effectiveCaps & KfswCapabilities.CookedSteering) == 0)
            {
                missingCap = KfswCapabilities.CookedSteering;
                return false;
            }

            const ControlModeFlags rawControlModes =
                ControlModeFlags.RawAttitude |
                ControlModeFlags.Throttle |
                ControlModeFlags.Translation |
                ControlModeFlags.Wheel |
                ControlModeFlags.OverrideSas;

            if ((modeFlags & rawControlModes) != 0 &&
                (effectiveCaps & KfswCapabilities.RawControl) == 0)
            {
                missingCap = KfswCapabilities.RawControl;
                return false;
            }

            missingCap = KfswCapabilities.None;
            return true;
        }
    }
}
