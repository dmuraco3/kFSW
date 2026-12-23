using System;
using System.Collections.Generic;
using System.Text;
using kFSW.Core;
using kWASM.Abi;
using Xunit;

namespace kWASM.Tests
{
    public sealed class LifecycleStressTests
    {
        private const int Tier1FlashQuotaBytes = 524_288;
        private const int Tier2FlashQuotaBytes = 2_097_152;
        private const int Tier3FlashQuotaBytes = 8_388_608;

        // =====================================================================
        // 1. Docking & Undocking IPC Stress
        // =====================================================================

        [Fact]
        public void DockingAndUndockingIpcStress_TransitionsBetweenWiredAndCommNetGatedRadio()
        {
            var router = new IpcRouter();
            Guid vesselA = Guid.NewGuid();
            Guid vesselB = Guid.NewGuid();

            router.RegisterCore(1UL, vesselA, "V1_GNC");
            router.RegisterCore(2UL, vesselA, "V1_NAV");
            router.RegisterCore(3UL, vesselB, "V2_GNC");
            router.RegisterCore(4UL, vesselB, "V2_NAV");

            bool commNetEnabled = true;
            bool vesselAConnected = false;
            bool vesselBConnected = false;
            bool hasDirectLink = false;
            bool hasIpcRadioCapability = false;

            AbiError CheckVesselAccess(Guid src, Guid dst)
            {
                if (src == Guid.Empty || dst == Guid.Empty)
                {
                    return AbiError.NotFound;
                }

                return CommNetPolicy.CheckIpcSend(
                    isSameVessel: false,
                    hasIpcRadioCapability: hasIpcRadioCapability,
                    commNetEnabled: commNetEnabled,
                    sourceConnectedHome: vesselAConnected,
                    targetConnectedHome: vesselBConnected,
                    hasDirectLink: hasDirectLink);
            }

            // Pre-docking: cross-vessel targeted send fails with CapabilityUnsupported when IpcRadio is missing.
            byte[] payload = Encoding.UTF8.GetBytes("dock-approach");
            Assert.Equal(
                AbiError.CapabilityUnsupported,
                router.Send(1UL, "V2_GNC", 1u, payload, 0, payload.Length, CheckVesselAccess, out int delivered));
            Assert.Equal(0, delivered);

            // Pre-docking broadcast reaches only same-vessel peer (core 2).
            Assert.Equal(
                AbiError.Ok,
                router.Send(1UL, string.Empty, 2u, payload, 0, payload.Length, CheckVesselAccess, out delivered));
            Assert.Equal(1, delivered);
            Assert.Equal(1, router.GetQueuedCount(2UL));
            Assert.Equal(0, router.GetQueuedCount(3UL));
            Assert.Equal(0, router.GetQueuedCount(4UL));
            Assert.True(router.TryDequeue(2UL, out _));

            // DOCK: cores 3 & 4 merge onto surviving vesselA.
            router.UpdateCore(3UL, vesselA, "V2_GNC", enabled: true);
            router.UpdateCore(4UL, vesselA, "V2_NAV", enabled: true);

            // Even with a cross-vessel delegate that unconditionally denies all cross-vessel links,
            // wired same-vessel targeted & broadcast delivery succeed across all 4 cores.
            AbiError DenyAllCrossVessel(Guid _, Guid __) => AbiError.NoCommNet;

            byte[] dockedMsg = Encoding.UTF8.GetBytes("docked-bus");
            Assert.Equal(
                AbiError.Ok,
                router.Send(1UL, "V2_GNC", 3u, dockedMsg, 0, dockedMsg.Length, DenyAllCrossVessel, out delivered));
            Assert.Equal(1, delivered);
            Assert.Equal(1, router.GetQueuedCount(3UL));

            Assert.Equal(
                AbiError.Ok,
                router.Send(1UL, string.Empty, 4u, dockedMsg, 0, dockedMsg.Length, DenyAllCrossVessel, out delivered));
            Assert.Equal(3, delivered);
            Assert.Equal(0, router.GetQueuedCount(1UL));
            Assert.Equal(1, router.GetQueuedCount(2UL));
            Assert.Equal(2, router.GetQueuedCount(3UL));
            Assert.Equal(1, router.GetQueuedCount(4UL));

            while (router.TryDequeue(2UL, out _)) { }
            while (router.TryDequeue(3UL, out _)) { }
            while (router.TryDequeue(4UL, out _)) { }

            // UNDOCK: cores 3 & 4 split back to vesselB.
            router.UpdateCore(3UL, vesselB, "V2_GNC", enabled: true);
            router.UpdateCore(4UL, vesselB, "V2_NAV", enabled: true);

            // Without IpcRadio capability, cross-vessel returns CapabilityUnsupported.
            byte[] undockedMsg = Encoding.UTF8.GetBytes("undocked-sep");
            Assert.Equal(
                AbiError.CapabilityUnsupported,
                router.Send(1UL, "V2_GNC", 5u, undockedMsg, 0, undockedMsg.Length, CheckVesselAccess, out delivered));
            Assert.Equal(0, delivered);

            // With IpcRadio capability in CommNet blackout, cross-vessel returns NoCommNet.
            hasIpcRadioCapability = true;
            Assert.Equal(
                AbiError.NoCommNet,
                router.Send(1UL, "V2_GNC", 5u, undockedMsg, 0, undockedMsg.Length, CheckVesselAccess, out delivered));
            Assert.Equal(0, delivered);

            // Same-vessel broadcast still delivers to core 2 during blackout.
            Assert.Equal(
                AbiError.Ok,
                router.Send(1UL, string.Empty, 6u, undockedMsg, 0, undockedMsg.Length, CheckVesselAccess, out delivered));
            Assert.Equal(1, delivered);
            Assert.Equal(1, router.GetQueuedCount(2UL));
            Assert.Equal(0, router.GetQueuedCount(3UL));
            Assert.Equal(0, router.GetQueuedCount(4UL));

            // Re-establish direct radio link -> cross-vessel delivery succeeds.
            hasDirectLink = true;
            Assert.Equal(
                AbiError.Ok,
                router.Send(1UL, "V2_NAV", 7u, undockedMsg, 0, undockedMsg.Length, CheckVesselAccess, out delivered));
            Assert.Equal(1, delivered);
            Assert.True(router.TryDequeue(4UL, out IpcMessage? radioMsg));
            Assert.Equal("V1_GNC", radioMsg!.SenderTag);
            Assert.Equal(undockedMsg, radioMsg.Payload);
        }

        // =====================================================================
        // 2. Handle Table Invalidation Stress
        // =====================================================================

        [Fact]
        public void HandleTableInvalidationStress_NeverCollidesAcrossTwoThousandCyclesAndVesselSwitches()
        {
            var table = new HandleTable(32);
            var seenHandles = new HashSet<ulong>();

            ulong bodyHandle = table.Allocate(HandleKind.Body, new object());
            ulong vecHandle = table.Allocate(HandleKind.VecDraw, new object());
            Assert.True(seenHandles.Add(bodyHandle));
            Assert.True(seenHandles.Add(vecHandle));

            for (int cycle = 0; cycle < 2000; cycle++)
            {
                var part = new object();
                var module = new object();
                var vessel = new object();
                var node = new object();

                ulong hPart = table.Allocate(HandleKind.Part, part);
                ulong hMod = table.Allocate(HandleKind.PartModule, module);
                ulong hVessel = table.Allocate(HandleKind.Vessel, vessel);
                ulong hNode = table.Allocate(HandleKind.ManeuverNode, node);

                Assert.NotEqual(HandleTable.InvalidHandle, hPart);
                Assert.NotEqual(HandleTable.InvalidHandle, hMod);
                Assert.NotEqual(HandleTable.InvalidHandle, hVessel);
                Assert.NotEqual(HandleTable.InvalidHandle, hNode);

                Assert.True(seenHandles.Add(hPart));
                Assert.True(seenHandles.Add(hMod));
                Assert.True(seenHandles.Add(hVessel));
                Assert.True(seenHandles.Add(hNode));

                if ((cycle & 1) == 0)
                {
                    // Simulate docking / vessel switch invalidating all vessel-scoped handles.
                    int invalidated = table.InvalidateVesselScoped();
                    Assert.Equal(4, invalidated);
                }
                else
                {
                    Assert.True(table.Release(hPart));
                    Assert.True(table.Release(hMod));
                    Assert.True(table.Release(hVessel));
                    Assert.True(table.Release(hNode));
                }

                // Stale handles always fail every lookup and release.
                Assert.False(table.IsValid(hPart));
                Assert.False(table.TryGet<object>(hPart, HandleKind.Part, out _));
                Assert.False(table.TryGetRaw(hMod, out _, out _));
                Assert.False(table.TryGetKind(hVessel, out _));
                Assert.False(table.Release(hNode));

                // Non-vessel-scoped handles survive vessel switches.
                Assert.True(table.IsValid(bodyHandle));
                Assert.True(table.IsValid(vecHandle));
                Assert.Equal(2, table.Count);
            }

            Assert.Equal(2, table.Clear());
            Assert.False(table.IsValid(bodyHandle));
            Assert.False(table.IsValid(vecHandle));
            Assert.Equal(0, table.Count);
        }

        // =====================================================================
        // 3. Multi-Tier Flash Volume Quotas
        // =====================================================================

        [Theory]
        [InlineData(Tier1FlashQuotaBytes)]
        [InlineData(Tier2FlashQuotaBytes)]
        [InlineData(Tier3FlashQuotaBytes)]
        public void FlashVolume_EnforcesExactTierQuotaAndRoundTripsPersistence(int quotaBytes)
        {
            var volume = new FlashVolume(quotaBytes);
            Assert.Equal(quotaBytes, volume.QuotaBytes);

            int firstChunkSize = quotaBytes - 64;
            byte[] firstChunk = new byte[firstChunkSize];
            firstChunk[0] = 0x11;
            firstChunk[firstChunk.Length - 1] = 0x22;

            byte[] tailChunk = new byte[64];
            for (int i = 0; i < tailChunk.Length; i++)
            {
                tailChunk[i] = (byte)(i + 10);
            }

            Assert.Equal(AbiError.Ok, volume.Write("flight/telemetry.bin", firstChunk));
            Assert.Equal(AbiError.Ok, volume.Write("flight/tail.bin", tailChunk));
            Assert.Equal(quotaBytes, volume.UsedBytes);
            Assert.Equal(2, volume.FileCount);

            // 1 byte over exact quota fails cleanly without mutating UsedBytes or existing files.
            Assert.Equal(AbiError.StorageFull, volume.Write("flight/overflow.bin", new byte[] { 0xFF }));
            Assert.Equal(quotaBytes, volume.UsedBytes);
            Assert.Equal(2, volume.FileCount);

            // Overwriting tail.bin with 65 bytes fails with StorageFull and leaves original 64 bytes intact.
            Assert.Equal(AbiError.StorageFull, volume.Write("flight/tail.bin", new byte[65]));
            Assert.Equal(AbiError.Ok, volume.Read("flight/tail.bin", out byte[] readTail));
            Assert.Equal(tailChunk, readTail);

            // ExportBase64 / TryImportBase64 round-trip preserves exact bytes and quota accounting.
            IReadOnlyList<KeyValuePair<string, string>> exported = volume.ExportBase64();
            Assert.Equal(2, exported.Count);

            var restored = new FlashVolume(quotaBytes);
            foreach (KeyValuePair<string, string> kvp in exported)
            {
                Assert.True(restored.TryImportBase64(kvp.Key, kvp.Value, out AbiError importErr), $"Import failed for {kvp.Key}: {importErr}");
                Assert.Equal(AbiError.Ok, importErr);
            }

            Assert.Equal(quotaBytes, restored.UsedBytes);
            Assert.Equal(volume.ListJson(), restored.ListJson());
            Assert.Equal(AbiError.Ok, restored.Read("flight/telemetry.bin", out byte[] restoredFirst));
            Assert.Equal(0x11, restoredFirst[0]);
            Assert.Equal(0x22, restoredFirst[restoredFirst.Length - 1]);

            // Importing Tier 2/3 archive into a smaller Tier 1 volume rejects excess with StorageFull.
            if (quotaBytes > Tier1FlashQuotaBytes)
            {
                var smaller = new FlashVolume(Tier1FlashQuotaBytes);
                Assert.False(smaller.TryImportBase64(exported[1].Key, exported[1].Value, out AbiError tooBigErr));
                Assert.Equal(AbiError.StorageFull, tooBigErr);
            }
        }

        // =====================================================================
        // 4. StatePersistence Brownout & Fault Round-Trip
        // =====================================================================

        [Fact]
        public void StatePersistence_RoundTripsRunningPausedBrownoutFaultedAndIdle()
        {
            byte[] liveState = { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 };
            Assert.True(StatePersistence.EncodeStateBase64(liveState, liveState.Length, out string liveBase64));

            // Running -> SaveLiveVm, round-trips state & schema version.
            Assert.Equal(SaveAction.SaveLiveVm, StatePersistence.GetSaveAction(isEditorScene: false, VmState.Running));
            var runningNode = new Dictionary<string, string>
            {
                [StatePersistence.KeyVmState] = StatePersistence.FormatVmState(VmState.Running),
                [StatePersistence.KeyStateSchemaVersion] = "7",
                [StatePersistence.KeyStateBase64] = liveBase64,
            };
            Assert.True(StatePersistence.TryParseVmState(runningNode[StatePersistence.KeyVmState], out VmState parsedRunning));
            Assert.Equal(VmState.Running, parsedRunning);
            Assert.True(StatePersistence.TryParseSchemaVersion(runningNode[StatePersistence.KeyStateSchemaVersion], out uint schemaVer));
            Assert.Equal(7u, schemaVer);
            Assert.True(StatePersistence.TryDecodeStateBase64(runningNode[StatePersistence.KeyStateBase64], out byte[] decodedRunning, out _));
            Assert.Equal(liveState, decodedRunning);

            // Paused -> SaveLiveVm, round-trips state & schema version.
            Assert.Equal(SaveAction.SaveLiveVm, StatePersistence.GetSaveAction(isEditorScene: false, VmState.Paused));
            Assert.True(StatePersistence.TryParseVmState(StatePersistence.FormatVmState(VmState.Paused), out VmState parsedPaused));
            Assert.Equal(VmState.Paused, parsedPaused);

            // Brownout with preBrownoutState = Running and Paused -> SaveLiveVm + preserves preBrownoutState.
            foreach (VmState preBrownout in new[] { VmState.Running, VmState.Paused })
            {
                Assert.Equal(SaveAction.SaveLiveVm, StatePersistence.GetSaveAction(isEditorScene: false, VmState.Brownout));
                var brownoutNode = new Dictionary<string, string>
                {
                    [StatePersistence.KeyVmState] = StatePersistence.FormatVmState(VmState.Brownout),
                    [StatePersistence.KeyPreBrownoutState] = StatePersistence.FormatVmState(preBrownout),
                    [StatePersistence.KeyFaultKind] = StatePersistence.FormatFaultKind(FaultKind.Brownout),
                    [StatePersistence.KeyStateSchemaVersion] = "7",
                    [StatePersistence.KeyStateBase64] = liveBase64,
                };

                Assert.True(StatePersistence.TryParseVmState(brownoutNode[StatePersistence.KeyVmState], out VmState parsedBrownout));
                Assert.Equal(VmState.Brownout, parsedBrownout);
                Assert.True(StatePersistence.TryParseVmState(brownoutNode[StatePersistence.KeyPreBrownoutState], out VmState parsedPre));
                Assert.Equal(preBrownout, parsedPre);
                Assert.True(StatePersistence.TryParseFaultKind(brownoutNode[StatePersistence.KeyFaultKind], out FaultKind parsedFault));
                Assert.Equal(FaultKind.Brownout, parsedFault);
                Assert.True(StatePersistence.TryDecodeStateBase64(brownoutNode[StatePersistence.KeyStateBase64], out byte[] decodedBrownout, out _));
                Assert.Equal(liveState, decodedBrownout);
            }

            // Faulted -> UseCachedOnly (host MUST NOT call saveState on a faulted VM) and preserves sanitized fault metadata.
            Assert.Equal(SaveAction.UseCachedOnly, StatePersistence.GetSaveAction(isEditorScene: false, VmState.Faulted));
            string sanitizedErr = StatePersistence.SanitizeConfigNodeValue("Trap in tick:\n{bad}//comment", 64);
            Assert.Equal("Trap in tick: (bad)/ /comment", sanitizedErr);
            var faultedNode = new Dictionary<string, string>
            {
                [StatePersistence.KeyVmState] = StatePersistence.FormatVmState(VmState.Faulted),
                [StatePersistence.KeyFaultKind] = StatePersistence.FormatFaultKind(FaultKind.Trap),
                [StatePersistence.KeyLastError] = sanitizedErr,
                [StatePersistence.KeyStateSchemaVersion] = "7",
                [StatePersistence.KeyStateBase64] = liveBase64,
            };
            Assert.True(StatePersistence.TryParseVmState(faultedNode[StatePersistence.KeyVmState], out VmState parsedFaulted));
            Assert.Equal(VmState.Faulted, parsedFaulted);
            Assert.True(StatePersistence.TryParseFaultKind(faultedNode[StatePersistence.KeyFaultKind], out FaultKind parsedTrap));
            Assert.Equal(FaultKind.Trap, parsedTrap);
            Assert.True(StatePersistence.TryDecodeStateBase64(faultedNode[StatePersistence.KeyStateBase64], out byte[] cachedBytes, out _));
            Assert.Equal(liveState, cachedBytes);

            // Idle -> MetadataOnly (no live VM snapshot).
            Assert.Equal(SaveAction.MetadataOnly, StatePersistence.GetSaveAction(isEditorScene: false, VmState.Idle));
            Assert.True(StatePersistence.TryParseVmState(StatePersistence.FormatVmState(VmState.Idle), out VmState parsedIdle));
            Assert.Equal(VmState.Idle, parsedIdle);
        }

        // =====================================================================
        // 5. Terminal Command Drain Stress (CommandProcessor)
        // =====================================================================

        [Fact]
        public void CommandProcessor_DrainPolicyAndClearHasNoClsAlias()
        {
            // CLEAR parses as Clear; CLS has no alias and falls through to Layer 2 GuestCommand.
            Assert.Equal(CommandKind.Clear, CommandProcessor.Parse("CLEAR").Kind);
            Assert.Equal(CommandKind.Clear, CommandProcessor.Parse("clear").Kind);
            Assert.Equal(CommandKind.GuestCommand, CommandProcessor.Parse("CLS").Kind);
            Assert.Equal(CommandKind.GuestCommand, CommandProcessor.Parse("cls").Kind);
            Assert.DoesNotContain("CLS", CommandProcessor.BuiltInCommands, StringComparer.OrdinalIgnoreCase);

            // Exhaustive state matrix for Update drain vs FixedUpdate drain.
            foreach (bool vesselLoaded in new[] { false, true })
            {
                foreach (bool vesselPacked in new[] { false, true })
                {
                    foreach (bool isPaused in new[] { false, true })
                    {
                        bool drainInUpdate = CommandProcessor.ShouldDrainInUpdate(vesselLoaded, vesselPacked, isPaused);
                        bool allowGuestInUpdate = CommandProcessor.ShouldDrainGuestCommandsInUpdate(vesselLoaded, vesselPacked, isPaused);

                        // Layer 1 always drains in Update whenever paused, unloaded, or packed.
                        Assert.Equal(isPaused || !vesselLoaded || vesselPacked, drainInUpdate);

                        // Layer 2 guest commands are strictly blocked when paused or unloaded,
                        // and allowed in Update when loaded + packed (on-rails timewarp) + unpaused.
                        if (isPaused || !vesselLoaded)
                        {
                            Assert.False(allowGuestInUpdate);
                        }
                        else if (vesselPacked)
                        {
                            Assert.True(allowGuestInUpdate);
                        }
                        else
                        {
                            // Active unpacked flight drains guest commands in FixedUpdate.
                            Assert.False(allowGuestInUpdate);
                        }
                    }
                }
            }

            // Stress parse a mixed command stream cleanly.
            string[] stream =
            {
                "STATUS", "CLEAR", "CLS", "HELP", "TAG GNC_1", "LS flash",
                "CAT config.json --archive", "RM old.log", "RELOAD --clean", "abort emergency"
            };
            CommandKind[] expectedKinds =
            {
                CommandKind.Status, CommandKind.Clear, CommandKind.GuestCommand, CommandKind.Help,
                CommandKind.Tag, CommandKind.Ls, CommandKind.Cat, CommandKind.Rm,
                CommandKind.Reload, CommandKind.Abort
            };

            for (int round = 0; round < 50; round++)
            {
                for (int i = 0; i < stream.Length; i++)
                {
                    Assert.Equal(expectedKinds[i], CommandProcessor.Parse(stream[i]).Kind);
                }
            }
        }

        // =====================================================================
        // 6. Aero Control-Surface Steering (CookedSteeringMath)
        // =====================================================================

        [Fact]
        public void CookedSteeringMath_ControlSurfaceAuthorityAndAeroTorqueCombining()
        {
            // Strictly 0.0 in vacuum (low density OR low dynamic pressure).
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(0.0, 5.0));
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1e-6, 5.0));
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.225, 0.0));
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.225, 1e-4));

            // Below minQPa (100 Pa = 0.1 kPa) -> 0.0.
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(0.5, 0.05));
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(0.5, 0.10));

            // Linear ramp from 100 Pa (0.1 kPa) to 2000 Pa (2.0 kPa).
            double midFactor = CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(0.8, 1.05); // 1050 Pa -> (1050-100)/1900 = 0.5
            Assert.Equal(0.5, midFactor, 12);

            double quarterFactor = CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(0.8, 0.575); // 575 Pa -> 475/1900 = 0.25
            Assert.Equal(0.25, quarterFactor, 12);

            // Clamped at 1.0 above fullQPa.
            Assert.Equal(1.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.225, 2.0));
            Assert.Equal(1.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.225, 50.0));

            // NaN / Infinity safety.
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(double.NaN, 10.0));
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.0, double.NaN));
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(double.PositiveInfinity, 10.0));
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.0, double.PositiveInfinity));

            // Degenerate fullQPa <= minQPa step behavior.
            Assert.Equal(0.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.0, 0.4, minQPa: 500.0, fullQPa: 500.0));
            Assert.Equal(1.0, CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(1.0, 0.5, minQPa: 500.0, fullQPa: 500.0));

            // CombineActuatorTorqueFrdNm: vacuum adds zero aero torque; atmosphere scales cleanly.
            var baseTorque = new Vec3d(100.0, 200.0, 300.0);
            var aeroTorque = new Vec3d(400.0, 800.0, 1200.0);

            Vec3d vacuumCombined = CookedSteeringMath.CombineActuatorTorqueFrdNm(in baseTorque, in aeroTorque, 0.0);
            Assert.Equal(100.0, vacuumCombined.X);
            Assert.Equal(200.0, vacuumCombined.Y);
            Assert.Equal(300.0, vacuumCombined.Z);

            Vec3d halfCombined = CookedSteeringMath.CombineActuatorTorqueFrdNm(in baseTorque, in aeroTorque, 0.5);
            Assert.Equal(300.0, halfCombined.X);
            Assert.Equal(600.0, halfCombined.Y);
            Assert.Equal(900.0, halfCombined.Z);

            // Clamps factor outside [0, 1] and sanitizes negative/NaN torque components.
            Vec3d clampedHigh = CookedSteeringMath.CombineActuatorTorqueFrdNm(in baseTorque, in aeroTorque, 3.0);
            Assert.Equal(500.0, clampedHigh.X);
            Assert.Equal(1000.0, clampedHigh.Y);
            Assert.Equal(1500.0, clampedHigh.Z);

            var badBase = new Vec3d(-10.0, double.NaN, 50.0);
            var badAero = new Vec3d(100.0, -50.0, double.PositiveInfinity);
            Vec3d sanitized = CookedSteeringMath.CombineActuatorTorqueFrdNm(in badBase, in badAero, -2.0);
            Assert.Equal(0.0, sanitized.X);
            Assert.Equal(0.0, sanitized.Y);
            Assert.Equal(50.0, sanitized.Z);
        }
    }
}
