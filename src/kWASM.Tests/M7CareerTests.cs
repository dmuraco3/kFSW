using System;
using kFSW.Core;
using kWASM.Abi;
using kWASM.Abstractions;
using Xunit;

namespace kWASM.Tests
{
    [Collection("KwasmRuntime")]
    public sealed class M7CareerTests
    {
        private const int Tier1FlashQuotaBytes = 524_288;
        private const int Tier2FlashQuotaBytes = 2_097_152;
        private const int Tier3FlashQuotaBytes = 8_388_608;

        // =====================================================================
        // CapabilityGating Parsing, Formatting, Tiers & UnlockAllCapabilities
        // =====================================================================

        [Theory]
        [InlineData("0", KfswCapabilities.None)]
        [InlineData("3", KfswCapabilities.Tier1)]
        [InlineData("63", KfswCapabilities.Tier2)]
        [InlineData("255", KfswCapabilities.Tier3)]
        [InlineData("0x0", KfswCapabilities.None)]
        [InlineData("0x03", KfswCapabilities.Tier1)]
        [InlineData("0x3f", KfswCapabilities.Tier2)]
        [InlineData("0XFF", KfswCapabilities.Tier3)]
        [InlineData("NONE", KfswCapabilities.None)]
        [InlineData("none", KfswCapabilities.None)]
        [InlineData("TIER1", KfswCapabilities.Tier1)]
        [InlineData("tier1", KfswCapabilities.Tier1)]
        [InlineData("TIER2", KfswCapabilities.Tier2)]
        [InlineData("Tier2", KfswCapabilities.Tier2)]
        [InlineData("TIER3", KfswCapabilities.Tier3)]
        [InlineData("ALL", KfswCapabilities.All)]
        [InlineData("RAW_CONTROL|COOKED_STEERING", KfswCapabilities.Tier1)]
        [InlineData("raw_control, orbit_solver  timewarp", KfswCapabilities.RawControl | KfswCapabilities.OrbitSolver | KfswCapabilities.Timewarp)]
        [InlineData("RawControl|CookedSteering|PartReflection", KfswCapabilities.RawControl | KfswCapabilities.CookedSteering | KfswCapabilities.PartReflection)]
        [InlineData("IPC_RADIO\tTMR_VOTING", KfswCapabilities.IpcRadio | KfswCapabilities.TmrVoting)]
        [InlineData("  TIER1 | MANEUVER_NODES , 0x40  ", KfswCapabilities.Tier1 | KfswCapabilities.ManeuverNodes | KfswCapabilities.IpcRadio)]
        public void ParseCapabilities_HandlesDecimalHexPresetsAndDelimitedNames(string raw, KfswCapabilities expected)
        {
            Assert.Equal(expected, CapabilityGating.ParseCapabilities(raw, KfswCapabilities.All));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \t\r\n  ")]
        [InlineData("|, ")]
        [InlineData("UNKNOWN_CAP")]
        [InlineData("TIER1|UNKNOWN_CAP")]
        [InlineData("0x")]
        [InlineData("0xZZ")]
        [InlineData("0x100")]
        [InlineData("256")]
        [InlineData("-1")]
        [InlineData("0xFFFFFFFF")]
        public void ParseCapabilities_InvalidEmptyOrUndefinedBitsReturnFallback(string? raw)
        {
            Assert.Equal(KfswCapabilities.None, CapabilityGating.ParseCapabilities(raw, KfswCapabilities.None));
            Assert.Equal(KfswCapabilities.Tier1, CapabilityGating.ParseCapabilities(raw, KfswCapabilities.Tier1));
            Assert.Equal(KfswCapabilities.Tier2, CapabilityGating.ParseCapabilities(raw, KfswCapabilities.Tier2));
        }

        [Fact]
        public void FormatCapabilities_And_CapabilityDisplayName_ReturnCanonicalNames()
        {
            Assert.Equal("NONE", CapabilityGating.FormatCapabilities(KfswCapabilities.None));
            Assert.Equal("RAW_CONTROL|COOKED_STEERING", CapabilityGating.FormatCapabilities(KfswCapabilities.Tier1));
            Assert.Equal(
                "RAW_CONTROL|COOKED_STEERING|ORBIT_SOLVER|MANEUVER_NODES|TIMEWARP|PART_REFLECTION",
                CapabilityGating.FormatCapabilities(KfswCapabilities.Tier2));
            Assert.Equal(
                "RAW_CONTROL|COOKED_STEERING|ORBIT_SOLVER|MANEUVER_NODES|TIMEWARP|PART_REFLECTION|IPC_RADIO|TMR_VOTING",
                CapabilityGating.FormatCapabilities(KfswCapabilities.All));
            Assert.Equal(
                "RAW_CONTROL|ORBIT_SOLVER|TMR_VOTING",
                CapabilityGating.FormatCapabilities(KfswCapabilities.RawControl | KfswCapabilities.OrbitSolver | KfswCapabilities.TmrVoting));

            // Undefined high bits are masked cleanly.
            Assert.Equal("NONE", CapabilityGating.FormatCapabilities((KfswCapabilities)0x100u));
            Assert.Equal("RAW_CONTROL|COOKED_STEERING", CapabilityGating.FormatCapabilities(KfswCapabilities.Tier1 | (KfswCapabilities)0x100u));

            Assert.Equal("NONE", CapabilityGating.CapabilityDisplayName(KfswCapabilities.None));
            Assert.Equal("RAW_CONTROL", CapabilityGating.CapabilityDisplayName(KfswCapabilities.RawControl));
            Assert.Equal("COOKED_STEERING", CapabilityGating.CapabilityDisplayName(KfswCapabilities.CookedSteering));
            Assert.Equal("ORBIT_SOLVER", CapabilityGating.CapabilityDisplayName(KfswCapabilities.OrbitSolver));
            Assert.Equal("MANEUVER_NODES", CapabilityGating.CapabilityDisplayName(KfswCapabilities.ManeuverNodes));
            Assert.Equal("TIMEWARP", CapabilityGating.CapabilityDisplayName(KfswCapabilities.Timewarp));
            Assert.Equal("PART_REFLECTION", CapabilityGating.CapabilityDisplayName(KfswCapabilities.PartReflection));
            Assert.Equal("IPC_RADIO", CapabilityGating.CapabilityDisplayName(KfswCapabilities.IpcRadio));
            Assert.Equal("TMR_VOTING", CapabilityGating.CapabilityDisplayName(KfswCapabilities.TmrVoting));
            Assert.Equal("RAW_CONTROL|IPC_RADIO", CapabilityGating.CapabilityDisplayName(KfswCapabilities.RawControl | KfswCapabilities.IpcRadio));
        }

        [Theory]
        [InlineData(KfswCapabilities.None, 0)]
        [InlineData(KfswCapabilities.RawControl, 1)]
        [InlineData(KfswCapabilities.CookedSteering, 1)]
        [InlineData(KfswCapabilities.Tier1, 1)]
        [InlineData(KfswCapabilities.OrbitSolver, 2)]
        [InlineData(KfswCapabilities.ManeuverNodes, 2)]
        [InlineData(KfswCapabilities.Timewarp, 2)]
        [InlineData(KfswCapabilities.PartReflection, 2)]
        [InlineData(KfswCapabilities.Tier2, 2)]
        [InlineData(KfswCapabilities.IpcRadio, 3)]
        [InlineData(KfswCapabilities.TmrVoting, 3)]
        [InlineData(KfswCapabilities.Tier3, 3)]
        [InlineData(KfswCapabilities.RawControl | KfswCapabilities.IpcRadio, 3)]
        [InlineData(KfswCapabilities.CookedSteering | KfswCapabilities.Timewarp, 2)]
        public void RequiredTierFor_ReturnsMinimumHardwareTier(KfswCapabilities caps, int expectedTier)
        {
            Assert.Equal(expectedTier, CapabilityGating.RequiredTierFor(caps));
        }

        [Fact]
        public void ResolveEffective_UnlocksCapabilitiesOnlyWhileHardwareFlashQuotasStayIndependent()
        {
            Assert.Equal(KfswCapabilities.Tier1, CapabilityGating.ResolveEffective(KfswCapabilities.Tier1, unlockAllCapabilities: false));
            Assert.Equal(KfswCapabilities.Tier2, CapabilityGating.ResolveEffective(KfswCapabilities.Tier2, unlockAllCapabilities: false));
            Assert.Equal(KfswCapabilities.All, CapabilityGating.ResolveEffective(KfswCapabilities.Tier1, unlockAllCapabilities: true));
            Assert.Equal(KfswCapabilities.All, CapabilityGating.ResolveEffective(KfswCapabilities.None, unlockAllCapabilities: true));
            Assert.Equal(KfswCapabilities.Tier1, CapabilityGating.ResolveEffective(KfswCapabilities.Tier1 | (KfswCapabilities)0x800u, unlockAllCapabilities: false));

            // UnlockAllCapabilities affects capability gating only; FlashVolume tier quotas remain strictly independent.
            var tier1Flash = new FlashVolume(Tier1FlashQuotaBytes);
            var tier2Flash = new FlashVolume(Tier2FlashQuotaBytes);
            var tier3Flash = new FlashVolume(Tier3FlashQuotaBytes);

            Assert.Equal(524_288, tier1Flash.QuotaBytes);
            Assert.Equal(2_097_152, tier2Flash.QuotaBytes);
            Assert.Equal(8_388_608, tier3Flash.QuotaBytes);

            KfswCapabilities unlockedTier1Caps = CapabilityGating.ResolveEffective(KfswCapabilities.Tier1, unlockAllCapabilities: true);
            Assert.Equal(KfswCapabilities.All, unlockedTier1Caps);
            Assert.Equal(AbiError.StorageFull, tier1Flash.Write("over_t1.bin", new byte[Tier1FlashQuotaBytes + 1]));
            Assert.Equal(AbiError.Ok, tier2Flash.Write("fits_t2.bin", new byte[Tier1FlashQuotaBytes + 1]));
            Assert.Equal(AbiError.StorageFull, tier2Flash.Write("over_t2.bin", new byte[Tier2FlashQuotaBytes]));
            Assert.Equal(AbiError.Ok, tier3Flash.Write("fits_t3.bin", new byte[Tier2FlashQuotaBytes + 1]));
        }

        // =====================================================================
        // Import ID <-> Env Symbol Gating Matrix
        // =====================================================================

        [Theory]
        [InlineData(KwasmImportId.HostPartGetModule, "host_part_get_module", KfswCapabilities.PartReflection)]
        [InlineData(KwasmImportId.HostModuleGetFieldF64, "host_module_get_field_f64", KfswCapabilities.PartReflection)]
        [InlineData(KwasmImportId.HostModuleSetFieldF64, "host_module_set_field_f64", KfswCapabilities.PartReflection)]
        [InlineData(KwasmImportId.HostModuleGetFieldStr, "host_module_get_field_str", KfswCapabilities.PartReflection)]
        [InlineData(KwasmImportId.HostModuleDoEvent, "host_module_do_event", KfswCapabilities.PartReflection)]
        [InlineData(KwasmImportId.HostModuleDoAction, "host_module_do_action", KfswCapabilities.PartReflection)]
        [InlineData(KwasmImportId.HostOrbitPredictPosVel, "host_orbit_predict_pos_vel", KfswCapabilities.OrbitSolver)]
        [InlineData(KwasmImportId.HostOrbitGetPatchCount, "host_orbit_get_patch_count", KfswCapabilities.OrbitSolver)]
        [InlineData(KwasmImportId.HostOrbitGetPatchInfo, "host_orbit_get_patch_info", KfswCapabilities.OrbitSolver)]
        [InlineData(KwasmImportId.HostNodeCreate, "host_node_create", KfswCapabilities.ManeuverNodes)]
        [InlineData(KwasmImportId.HostNodeUpdate, "host_node_update", KfswCapabilities.ManeuverNodes)]
        [InlineData(KwasmImportId.HostNodeRemove, "host_node_remove", KfswCapabilities.ManeuverNodes)]
        [InlineData(KwasmImportId.HostNodeGetNext, "host_node_get_next", KfswCapabilities.ManeuverNodes)]
        [InlineData(KwasmImportId.HostNodeGetBurnVector, "host_node_get_burn_vector", KfswCapabilities.ManeuverNodes)]
        [InlineData(KwasmImportId.HostWarpSetRate, "host_warp_set_rate", KfswCapabilities.Timewarp)]
        [InlineData(KwasmImportId.HostWarpTo, "host_warp_to", KfswCapabilities.Timewarp)]
        [InlineData(KwasmImportId.HostWarpCancel, "host_warp_cancel", KfswCapabilities.Timewarp)]
        [InlineData(KwasmImportId.HostWarpGetStatus, "host_warp_get_status", KfswCapabilities.Timewarp)]
        public void GatedImportIds_MatchExactEnvNamesAndCheckImportAllowed(
            KwasmImportId importId,
            string envName,
            KfswCapabilities expectedCap)
        {
            Assert.Equal(expectedCap, CapabilityGating.GetRequiredCapabilityForImportId(importId));
            Assert.Equal(expectedCap, CapabilityGating.GetRequiredCapabilityForEnvImport(envName));

            Assert.False(CapabilityGating.CheckImportAllowed(importId, KfswCapabilities.Tier1, out KfswCapabilities missingOnT1));
            Assert.Equal(expectedCap, missingOnT1);

            Assert.True(CapabilityGating.CheckImportAllowed(importId, expectedCap, out KfswCapabilities missingWhenOwned));
            Assert.Equal(KfswCapabilities.None, missingWhenOwned);

            Assert.True(CapabilityGating.CheckImportAllowed(importId, KfswCapabilities.Tier2, out KfswCapabilities missingOnT2));
            Assert.Equal(KfswCapabilities.None, missingOnT2);
        }

        [Theory]
        [InlineData(KwasmImportId.HostGuiWindowCreate, "host_gui_window_create")]
        [InlineData(KwasmImportId.HostGuiWidgetAdd, "host_gui_widget_add")]
        [InlineData(KwasmImportId.HostGuiWidgetSetText, "host_gui_widget_set_text")]
        [InlineData(KwasmImportId.HostGuiWidgetGetText, "host_gui_widget_get_text")]
        [InlineData(KwasmImportId.HostGuiWidgetSetF64, "host_gui_widget_set_f64")]
        [InlineData(KwasmImportId.HostGuiPollEvents, "host_gui_poll_events")]
        [InlineData(KwasmImportId.HostPlotCreate, "host_plot_create")]
        [InlineData(KwasmImportId.HostPlotPushSample, "host_plot_push_sample")]
        [InlineData(KwasmImportId.HostPlotClear, "host_plot_clear")]
        [InlineData(KwasmImportId.HostIpcSend, "host_ipc_send")]
        [InlineData(KwasmImportId.HostIpcRecv, "host_ipc_recv")]
        [InlineData(KwasmImportId.HostAddonCall, "host_addon_call")]
        [InlineData(KwasmImportId.HostFsRead, "host_fs_read")]
        [InlineData(KwasmImportId.HostFsWrite, "host_fs_write")]
        [InlineData(KwasmImportId.HostLog, "host_log")]
        public void GuiAndIpcSendImports_AreNeverLoadTimeGated(KwasmImportId importId, string envName)
        {
            Assert.Equal(KfswCapabilities.None, CapabilityGating.GetRequiredCapabilityForImportId(importId));
            Assert.Equal(KfswCapabilities.None, CapabilityGating.GetRequiredCapabilityForEnvImport(envName));
            Assert.True(CapabilityGating.CheckImportAllowed(importId, KfswCapabilities.None, out KfswCapabilities missing));
            Assert.Equal(KfswCapabilities.None, missing);
        }

        [Fact]
        public void GetRequiredCapabilityForEnvImport_HandlesNullEmptyAndUnknown()
        {
            Assert.Equal(KfswCapabilities.None, CapabilityGating.GetRequiredCapabilityForEnvImport(null));
            Assert.Equal(KfswCapabilities.None, CapabilityGating.GetRequiredCapabilityForEnvImport(string.Empty));
            Assert.Equal(KfswCapabilities.None, CapabilityGating.GetRequiredCapabilityForEnvImport("not_a_host_import"));
        }

        // =====================================================================
        // CheckControlModeAllowed
        // =====================================================================

        [Fact]
        public void CheckControlModeAllowed_EnforcesCookedAndRawControlBits()
        {
            // CookedSteering is unlocked at Tier 1.
            Assert.True(CapabilityGating.CheckControlModeAllowed(ControlModeFlags.CookedSteering, KfswCapabilities.Tier1, out KfswCapabilities missing));
            Assert.Equal(KfswCapabilities.None, missing);

            // CookedSteering denied when missing.
            Assert.False(CapabilityGating.CheckControlModeAllowed(ControlModeFlags.CookedSteering, KfswCapabilities.RawControl, out missing));
            Assert.Equal(KfswCapabilities.CookedSteering, missing);

            // Each raw control flag requires RawControl.
            ControlModeFlags[] rawModes =
            {
                ControlModeFlags.RawAttitude,
                ControlModeFlags.Throttle,
                ControlModeFlags.Translation,
                ControlModeFlags.Wheel,
                ControlModeFlags.OverrideSas,
            };

            foreach (ControlModeFlags mode in rawModes)
            {
                Assert.True(CapabilityGating.CheckControlModeAllowed(mode, KfswCapabilities.RawControl, out missing));
                Assert.Equal(KfswCapabilities.None, missing);

                Assert.False(CapabilityGating.CheckControlModeAllowed(mode, KfswCapabilities.CookedSteering, out missing));
                Assert.Equal(KfswCapabilities.RawControl, missing);
            }

            // Partial mask: CookedSteering + Throttle requires both CookedSteering and RawControl.
            ControlModeFlags combined = ControlModeFlags.CookedSteering | ControlModeFlags.Throttle;
            Assert.False(CapabilityGating.CheckControlModeAllowed(combined, KfswCapabilities.RawControl, out missing));
            Assert.Equal(KfswCapabilities.CookedSteering, missing);

            Assert.False(CapabilityGating.CheckControlModeAllowed(combined, KfswCapabilities.CookedSteering, out missing));
            Assert.Equal(KfswCapabilities.RawControl, missing);

            Assert.True(CapabilityGating.CheckControlModeAllowed(combined, KfswCapabilities.Tier1, out missing));
            Assert.Equal(KfswCapabilities.None, missing);

            // ModeFlags.None is permitted even with zero capabilities.
            Assert.True(CapabilityGating.CheckControlModeAllowed(ControlModeFlags.None, KfswCapabilities.None, out missing));
            Assert.Equal(KfswCapabilities.None, missing);
        }

        // =====================================================================
        // Real .wasm Load-Time Import Inspection Tests
        // =====================================================================

        [Fact]
        public void RealWasmFixtures_LoadTimeImportInspection_MatchesCareerTiers()
        {
            using var engine = TestFixtures.CreateEngine();

            // 1. telemetry_hello.wasm: ungated imports only -> passes Tier 1.
            using (IKwasmModule telemetryHello = engine.CompileModule(TestFixtures.LoadWasm("telemetry_hello.wasm")))
            {
                string[] imports = telemetryHello.GetImportedEnvFunctions();
                Assert.Contains("host_log", imports);
                Assert.Contains("host_set_status", imports);
                Assert.True(
                    CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier1, "telemetry_hello.wasm", out KfswCapabilities missing, out string err),
                    err);
                Assert.Equal(KfswCapabilities.None, missing);
                Assert.Equal(string.Empty, err);
            }

            // 2. mun_transfer_m5.wasm: imports PartReflection, OrbitSolver, ManeuverNodes, Timewarp (Tier 2).
            using (IKwasmModule munTransfer = engine.CompileModule(TestFixtures.LoadWasm("mun_transfer_m5.wasm")))
            {
                string[] imports = munTransfer.GetImportedEnvFunctions();
                Assert.Contains("host_orbit_predict_pos_vel", imports);
                Assert.Contains("host_node_create", imports);
                Assert.Contains("host_warp_to", imports);
                Assert.Contains("host_part_get_module", imports);

                Assert.False(CapabilityGating.CheckModuleImports(
                    imports,
                    KfswCapabilities.Tier1,
                    "mun_transfer_m5.wasm",
                    out KfswCapabilities missingT1,
                    out string errT1));
                Assert.Equal(
                    KfswCapabilities.OrbitSolver | KfswCapabilities.ManeuverNodes | KfswCapabilities.Timewarp | KfswCapabilities.PartReflection,
                    missingT1);
                Assert.Contains("Cannot load", errT1);
                Assert.Contains("Tier 2", errT1);
                Assert.Contains("ORBIT_SOLVER", errT1);
                Assert.Contains("MANEUVER_NODES", errT1);
                Assert.Contains("TIMEWARP", errT1);
                Assert.Contains("PART_REFLECTION", errT1);

                Assert.True(
                    CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier2, "mun_transfer_m5.wasm", out KfswCapabilities missingT2, out string errT2),
                    errT2);
                Assert.Equal(KfswCapabilities.None, missingT2);

                KfswCapabilities unlockedT1 = CapabilityGating.ResolveEffective(KfswCapabilities.Tier1, unlockAllCapabilities: true);
                Assert.True(
                    CapabilityGating.CheckModuleImports(imports, unlockedT1, "mun_transfer_m5.wasm", out KfswCapabilities missingUnlocked, out string errUnlocked),
                    errUnlocked);
                Assert.Equal(KfswCapabilities.None, missingUnlocked);
            }

            // 3. flight_full.wasm: imports host_log & host_fuel_remaining -> passes Tier 2 and Tier 3.
            using (IKwasmModule flightFull = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm")))
            {
                string[] imports = flightFull.GetImportedEnvFunctions();
                Assert.Contains("host_log", imports);
                Assert.Contains("host_fuel_remaining", imports);
                Assert.True(CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier2, "flight_full.wasm", out _, out _));
                Assert.True(CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier3, "flight_full.wasm", out _, out _));
            }

            // 4. upper_m6.wasm & booster_m6.wasm: same-vessel IPC + FS imports are NOT load-time gated on Tier 1/2.
            using (IKwasmModule upperM6 = engine.CompileModule(TestFixtures.LoadWasm("upper_m6.wasm")))
            {
                string[] imports = upperM6.GetImportedEnvFunctions();
                Assert.Contains("host_ipc_send", imports);
                Assert.Contains("host_fs_read", imports);
                Assert.Contains("host_fs_write", imports);

                Assert.True(
                    CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier1, "upper_m6.wasm", out KfswCapabilities missingT1, out string errT1),
                    errT1);
                Assert.Equal(KfswCapabilities.None, missingT1);
                Assert.True(
                    CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier2, "upper_m6.wasm", out KfswCapabilities missingT2, out string errT2),
                    errT2);
                Assert.Equal(KfswCapabilities.None, missingT2);
            }

            using (IKwasmModule boosterM6 = engine.CompileModule(TestFixtures.LoadWasm("booster_m6.wasm")))
            {
                string[] imports = boosterM6.GetImportedEnvFunctions();
                Assert.Contains("host_ipc_recv", imports);
                Assert.Contains("host_fs_read", imports);
                Assert.Contains("host_fs_write", imports);

                Assert.True(
                    CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier1, "booster_m6.wasm", out KfswCapabilities missingT1, out string errT1),
                    errT1);
                Assert.Equal(KfswCapabilities.None, missingT1);
                Assert.True(
                    CapabilityGating.CheckModuleImports(imports, KfswCapabilities.Tier2, "booster_m6.wasm", out KfswCapabilities missingT2, out string errT2),
                    errT2);
                Assert.Equal(KfswCapabilities.None, missingT2);
            }
        }

        // =====================================================================
        // CommNetPolicy
        // =====================================================================

        [Theory]
        [InlineData(true, true, AbiError.Ok)]
        [InlineData(true, false, AbiError.NoCommNet)]
        [InlineData(false, false, AbiError.Ok)]
        [InlineData(false, true, AbiError.Ok)]
        public void CommNetPolicy_CheckArchiveAccess(bool commNetEnabled, bool isConnectedHome, AbiError expected)
        {
            Assert.Equal(expected, CommNetPolicy.CheckArchiveAccess(commNetEnabled, isConnectedHome));
        }

        [Theory]
        // Same-vessel wired bus: always Ok regardless of radio capability or CommNet blackout.
        [InlineData(true, false, true, false, false, false, AbiError.Ok)]
        [InlineData(true, true, true, false, false, false, AbiError.Ok)]
        [InlineData(true, false, false, false, false, false, AbiError.Ok)]
        // Cross-vessel without IpcRadio capability: CapabilityUnsupported even when connected or CommNet off.
        [InlineData(false, false, true, true, true, true, AbiError.CapabilityUnsupported)]
        [InlineData(false, false, false, false, false, false, AbiError.CapabilityUnsupported)]
        // Cross-vessel with IpcRadio + CommNet blackout: NoCommNet.
        [InlineData(false, true, true, false, false, false, AbiError.NoCommNet)]
        [InlineData(false, true, true, true, false, false, AbiError.NoCommNet)]
        [InlineData(false, true, true, false, true, false, AbiError.NoCommNet)]
        // Cross-vessel with IpcRadio + direct link (even without home connection): Ok.
        [InlineData(false, true, true, false, false, true, AbiError.Ok)]
        // Cross-vessel with IpcRadio + both connected home: Ok.
        [InlineData(false, true, true, true, true, false, AbiError.Ok)]
        // Cross-vessel with IpcRadio + CommNet disabled: Ok.
        [InlineData(false, true, false, false, false, false, AbiError.Ok)]
        public void CommNetPolicy_CheckIpcSend(
            bool isSameVessel,
            bool hasIpcRadioCapability,
            bool commNetEnabled,
            bool sourceConnectedHome,
            bool targetConnectedHome,
            bool hasDirectLink,
            AbiError expected)
        {
            AbiError actual = CommNetPolicy.CheckIpcSend(
                isSameVessel,
                hasIpcRadioCapability,
                commNetEnabled,
                sourceConnectedHome,
                targetConnectedHome,
                hasDirectLink);
            Assert.Equal(expected, actual);
        }
    }
}
