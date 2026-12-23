using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using kFSW.Core;
using kWASM.Abi;
using kWASM.Abstractions;
using Xunit;

namespace kWASM.Tests
{
    [Collection("KwasmRuntime")]
    public sealed class KrustIntegrationTests
    {
        private sealed class RecordingDispatcher : IKwasmHostDispatcher
        {
            public List<(uint Level, string Message)> Logs { get; } = new List<(uint, string)>();
            public List<string> StatusUpdates { get; } = new List<string>();
            public List<(string Message, float DurationS, uint Style, uint Rgba)> HudMessages { get; } =
                new List<(string, float, uint, uint)>();

            public string LastStatus => StatusUpdates.Count > 0 ? StatusUpdates[StatusUpdates.Count - 1] : string.Empty;

            public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                switch (importId)
                {
                    case KwasmImportId.HostLog:
                    {
                        uint level = args.GetU32(0);
                        uint ptr = args.GetU32(1);
                        uint len = args.GetU32(2);
                        string? msg = ReadUtf8(memory, ptr, len, out AbiError err);
                        if (err != AbiError.Ok)
                        {
                            return (long)err;
                        }

                        Logs.Add((level, msg!));
                        return (long)AbiError.Ok;
                    }

                    case KwasmImportId.HostSetStatus:
                    {
                        uint ptr = args.GetU32(0);
                        uint len = args.GetU32(1);
                        string? status = ReadUtf8(memory, ptr, len, out AbiError err);
                        if (err != AbiError.Ok)
                        {
                            return (long)err;
                        }

                        StatusUpdates.Add(status!);
                        return (long)AbiError.Ok;
                    }

                    case KwasmImportId.HostHudText:
                    {
                        uint ptr = args.GetU32(0);
                        uint len = args.GetU32(1);
                        float durationS = args.GetF32(2);
                        uint style = args.GetU32(3);
                        uint rgba = args.GetU32(4);
                        string? text = ReadUtf8(memory, ptr, len, out AbiError err);
                        if (err != AbiError.Ok)
                        {
                            return (long)err;
                        }

                        HudMessages.Add((text!, durationS, style, rgba));
                        return (long)AbiError.Ok;
                    }

                    default:
                        return (long)AbiError.Unsupported;
                }
            }

            private static string? ReadUtf8(IKwasmCallerMemory memory, uint ptr, uint len, out AbiError err)
            {
                if (len == 0)
                {
                    err = AbiError.Ok;
                    return string.Empty;
                }

                byte[] buf = new byte[len];
                err = memory.Read(ptr, buf, 0, buf.Length);
                return err == AbiError.Ok ? Encoding.UTF8.GetString(buf) : null;
            }
        }

        private static string SendCommand(IKwasmInstance instance, string command)
        {
            byte[] cmdBytes = Encoding.UTF8.GetBytes(command);
            byte[] respBuf = new byte[KwasmAbiConstants.ScratchSize];
            int respLen = instance.OnCommand(
                cmdBytes,
                cmdBytes.Length,
                respBuf,
                KwasmAbiConstants.DefaultFuelBudget,
                out _);
            Assert.True(respLen >= 0, $"OnCommand('{command}') failed with {respLen}: {instance.LastError}");
            return Encoding.UTF8.GetString(respBuf, 0, respLen);
        }

        private static TelemetryFrame MakeTelemetry(double altitudeAsl, Situation situation, uint tickCount)
        {
            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.TickCount = tickCount;
            tlm.Ut = tickCount * 0.02;
            tlm.Dt = 0.02;
            tlm.AltitudeAsl = altitudeAsl;
            tlm.PosEci = new Vec3d(600_000.0 + altitudeAsl, 0.0, 0.0);
            tlm.CurrentStage = 2;
            tlm.Situation = (uint)situation;
            return tlm;
        }

        [Fact]
        public void AscentM3_InitTickAndFullMissionPhases()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("ascent_m3.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains(dispatcher.Logs, entry => entry.Message.Contains("AscentComputer M3 initialized", StringComparison.Ordinal));
            Assert.Equal("PRELAUNCH: ready", dispatcher.LastStatus);

            // Prelaunch -> Ascent
            TelemetryFrame tlm = MakeTelemetry(70.0, Situation.Prelaunch, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.ModeFlags & (uint)ControlModeFlags.Throttle) != 0);
            Assert.Equal(1.0f, cmd.Throttle);
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) != 0);
            Assert.Equal("PRELAUNCH: Igniting", dispatcher.LastStatus);

            // Ascent (nominal) sets unit CookedSteering quaternion and full throttle.
            tlm = MakeTelemetry(10_000.0, Situation.Flying, 1u);
            tlm.Apoapsis = 25_000.0;
            tlm.DynamicPressure = 12_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0);
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);
            Assert.Equal(1.0f, cmd.Throttle);
            double qNorm = Math.Sqrt(
                (cmd.CookedTargetEci.X * cmd.CookedTargetEci.X) +
                (cmd.CookedTargetEci.Y * cmd.CookedTargetEci.Y) +
                (cmd.CookedTargetEci.Z * cmd.CookedTargetEci.Z) +
                (cmd.CookedTargetEci.W * cmd.CookedTargetEci.W));
            Assert.InRange(qNorm, 0.999999, 1.000001);

            // Ascent (high dynamic pressure + flameout) throttles back and stages.
            tlm = MakeTelemetry(12_000.0, Situation.Flying, 2u);
            tlm.Apoapsis = 32_000.0;
            tlm.DynamicPressure = 42_000.0;
            tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) != 0);
            Assert.InRange(cmd.Throttle, 0.35f, 0.99f);

            // MECO -> CoastToAp
            tlm = MakeTelemetry(55_000.0, Situation.SubOrbital, 3u);
            tlm.Apoapsis = 86_000.0;
            tlm.TimeToAp = 45.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);

            // CoastToAp holds SAS Prograde at zero throttle.
            tlm = MakeTelemetry(75_000.0, Situation.SubOrbital, 4u);
            tlm.Apoapsis = 86_000.0;
            tlm.TimeToAp = 30.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal((uint)SasMode.Prograde, cmd.SasMode);
            Assert.True((cmd.ToggleMask & (uint)ToggleMask.Sas) != 0);
            Assert.True((cmd.ToggleValues & (uint)ToggleMask.Sas) != 0);
            Assert.Equal(0.0f, cmd.Throttle);

            // CoastToAp -> Circularize
            tlm.TickCount = 5u;
            tlm.TimeToAp = 10.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal((uint)SasMode.Prograde, cmd.SasMode);

            // Circularize full throttle far from target Pe.
            tlm = MakeTelemetry(84_500.0, Situation.SubOrbital, 6u);
            tlm.Apoapsis = 86_000.0;
            tlm.Periapsis = 40_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal((uint)SasMode.Prograde, cmd.SasMode);
            Assert.True((cmd.ToggleMask & (uint)ToggleMask.Sas) != 0);
            Assert.True((cmd.ToggleValues & (uint)ToggleMask.Sas) != 0);
            Assert.Equal(1.0f, cmd.Throttle);

            // Circularize tapers throttle near target Pe.
            tlm.TickCount = 7u;
            tlm.Periapsis = 80_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.InRange(cmd.Throttle, 0.35f, 0.99f);

            // Circularize -> Orbit posts HUD text and cuts throttle.
            tlm.TickCount = 8u;
            tlm.Periapsis = 83_500.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains(dispatcher.HudMessages, entry => entry.Message == "Orbit achieved!");
            Assert.Equal("ORBIT ACHIEVED", dispatcher.LastStatus);

            // Orbit releases controls cleanly.
            tlm = MakeTelemetry(85_000.0, Situation.Orbiting, 50u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            TestFixtures.AssertCommandZeroed(in cmd);
        }

        [Fact]
        public void AscentM3_ManifestIntegratesWithCommandProcessor()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("ascent_m3.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            byte[] manifestBuf = new byte[KwasmAbiConstants.ScratchSize];
            int manifestLen = instance.GetCommandManifest(manifestBuf, KwasmAbiConstants.DefaultFuelBudget);
            Assert.True(manifestLen > 0, $"GetCommandManifest failed with {manifestLen}: {instance.LastError}");
            string manifestJson = Encoding.UTF8.GetString(manifestBuf, 0, manifestLen);

            List<string> names = CommandProcessor.ExtractManifestCommandNames(manifestJson);
            Assert.Contains("set_ap", names);
            Assert.Contains("mission_status", names);
            Assert.Contains("set_note", names);

            // Verify descriptions and args are present in the emitted JSON manifest.
            using (JsonDocument doc = JsonDocument.Parse(manifestJson))
            {
                JsonElement array = doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement
                    : doc.RootElement.GetProperty("commands");

                bool sawSetApWithArgs = false;
                foreach (JsonElement elem in array.EnumerateArray())
                {
                    if (elem.GetProperty("name").GetString() == "set_ap")
                    {
                        bool hasDesc = elem.TryGetProperty("summary", out JsonElement descEl) ||
                                       elem.TryGetProperty("description", out descEl);
                        Assert.True(hasDesc && !string.IsNullOrWhiteSpace(descEl.GetString()));

                        Assert.True(elem.TryGetProperty("args", out JsonElement argsEl));
                        Assert.True(argsEl.ValueKind == JsonValueKind.Array || argsEl.ValueKind == JsonValueKind.String);
                        sawSetApWithArgs = true;
                    }
                }

                Assert.True(sawSetApWithArgs);
            }

            string help = CommandProcessor.FormatHelp(null, manifestJson);
            Assert.Contains("Layer 2 Guest Commands:", help);
            Assert.Contains("set_ap", help);
            Assert.Contains("mission_status", help);
            Assert.Contains("set_note", help);
            Assert.Contains("apoapsis", help, StringComparison.OrdinalIgnoreCase);

            string completed = CommandProcessor.Complete("set_a", Array.Empty<string>(), names, out IReadOnlyList<string> matches);
            Assert.Equal("set_ap", completed);
            Assert.Equal(new[] { "set_ap" }, matches);
        }

        [Fact]
        public void AscentM3_CommandsSaveRestoreAndForwardCompat()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("ascent_m3.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            // Valid commands update state.
            string setApReply = SendCommand(instance, "set_ap 100 28.5");
            Assert.Contains("100.0", setApReply);
            Assert.Contains("28.5", setApReply);

            string setNoteReply = SendCommand(instance, "set_note \"KSP M3\"");
            Assert.Contains("KSP M3", setNoteReply);

            // Invalid command returns guest error text (>= 0) without trapping or corrupting VM state.
            string invalidReply = SendCommand(instance, "set_ap 50");
            Assert.Contains("70", invalidReply);
            string statusAfterError = SendCommand(instance, "mission_status");
            Assert.Contains("ap_km=100.0", statusAfterError);
            Assert.Contains("inc_deg=28.5", statusAfterError);

            // OnAbort returns AbortUnhandled (0) and logs a warning.
            byte[] abortReason = Encoding.UTF8.GetBytes("test");
            Assert.Equal(
                KwasmAbiConstants.AbortUnhandled,
                instance.OnAbort(abortReason, abortReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));
            Assert.Contains(
                dispatcher.Logs,
                entry => entry.Level == (uint)LogLevel.Warn &&
                         entry.Message.Contains("abort", StringComparison.OrdinalIgnoreCase));

            // SaveState with 0-byte output buffer returns ErrBufferTooSmall.
            int zeroCapResult = instance.SaveState(Array.Empty<byte>(), out _, KwasmAbiConstants.EmergencyFuelBudget);
            Assert.Equal((int)KwasmStatus.ErrBufferTooSmall, zeroCapResult);

            // SaveState -> Base64 round-trip -> fresh instance LoadState.
            byte[] stateBuf = new byte[KwasmAbiConstants.ScratchSize];
            int savedLen = instance.SaveState(stateBuf, out uint schemaVer, KwasmAbiConstants.EmergencyFuelBudget);
            Assert.True(savedLen > 0, $"SaveState failed with {savedLen}: {instance.LastError}");
            Assert.Equal(1u, schemaVer);

            Assert.True(StatePersistence.EncodeStateBase64(stateBuf, savedLen, out string base64));
            Assert.True(StatePersistence.TryDecodeStateBase64(base64, out byte[] decodedState, out string decodeErr), decodeErr);

            var restoredDispatcher = new RecordingDispatcher();
            using var restored = engine.Instantiate(module, restoredDispatcher);
            Assert.Equal(
                KwasmStatus.ErrInvalidArg,
                restored.LoadState(decodedState, decodedState.Length, schemaVer + 1u, KwasmAbiConstants.EmergencyFuelBudget));
            Assert.Equal(
                KwasmStatus.Ok,
                restored.LoadState(decodedState, decodedState.Length, schemaVer, KwasmAbiConstants.EmergencyFuelBudget));

            string restoredStatus = SendCommand(restored, "mission_status");
            Assert.Contains("ap_km=100.0", restoredStatus);
            Assert.Contains("inc_deg=28.5", restoredStatus);
            Assert.Contains("abort=true", restoredStatus);
            Assert.Contains("KSP M3", restoredStatus);

            // Forward-compatibility: JSON missing #[serde(default)] fields restores cleanly with defaults.
            byte[] minimalJson = Encoding.UTF8.GetBytes("{\"phase\":\"Ascent\"}");
            var forwardDispatcher = new RecordingDispatcher();
            using var forward = engine.Instantiate(module, forwardDispatcher);
            Assert.Equal(
                KwasmStatus.Ok,
                forward.LoadState(minimalJson, minimalJson.Length, 1u, KwasmAbiConstants.EmergencyFuelBudget));

            string forwardStatus = SendCommand(forward, "mission_status");
            Assert.Contains("phase=Ascent", forwardStatus);
            Assert.Contains("ap_km=85.0", forwardStatus);
            Assert.Contains("inc_deg=0.0", forwardStatus);
            Assert.Contains("abort=false", forwardStatus);
        }

        [Fact]
        public void AscentM3_FailedLoadStatePreservesInitializedState()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("ascent_m3.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.DoesNotContain("ERR:", SendCommand(instance, "set_ap 100 28.5"), StringComparison.Ordinal);

            // Advance Prelaunch -> Ascent so phase differs from default.
            TelemetryFrame tlm = MakeTelemetry(70.0, Situation.Prelaunch, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            byte[] stateBuf = new byte[KwasmAbiConstants.ScratchSize];
            int savedLen = instance.SaveState(stateBuf, out uint schemaVer, KwasmAbiConstants.EmergencyFuelBudget);
            Assert.True(savedLen > 0);

            // Wrong schema version must fail without overwriting live state.
            Assert.Equal(
                KwasmStatus.ErrInvalidArg,
                instance.LoadState(stateBuf, savedLen, schemaVer + 1u, KwasmAbiConstants.EmergencyFuelBudget));
            string statusAfterBadSchema = SendCommand(instance, "mission_status");
            Assert.Contains("phase=Ascent", statusAfterBadSchema);
            Assert.Contains("ap_km=100.0", statusAfterBadSchema);
            Assert.Contains("inc_deg=28.5", statusAfterBadSchema);

            // Truncated JSON must fail without overwriting live state.
            int truncatedLen = savedLen / 2;
            Assert.Equal(
                KwasmStatus.ErrInvalidArg,
                instance.LoadState(stateBuf, truncatedLen, schemaVer, KwasmAbiConstants.EmergencyFuelBudget));
            string statusAfterTruncated = SendCommand(instance, "mission_status");
            Assert.Contains("phase=Ascent", statusAfterTruncated);
            Assert.Contains("ap_km=100.0", statusAfterTruncated);
            Assert.Contains("inc_deg=28.5", statusAfterTruncated);

            // Garbage non-UTF8 bytes must fail without overwriting live state.
            byte[] garbage = { 0xFF, 0xFE, 0x00, 0x01, 0x7B };
            Assert.Equal(
                KwasmStatus.ErrInvalidArg,
                instance.LoadState(garbage, garbage.Length, schemaVer, KwasmAbiConstants.EmergencyFuelBudget));
            string statusAfterGarbage = SendCommand(instance, "mission_status");
            Assert.Contains("phase=Ascent", statusAfterGarbage);
            Assert.Contains("ap_km=100.0", statusAfterGarbage);
            Assert.Contains("inc_deg=28.5", statusAfterGarbage);
        }

        [Fact]
        public void AscentM3_CommandEdgeCasesReturnErrorsWithoutFaulting()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("ascent_m3.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK:", SendCommand(instance, "set_ap 100 28.5"), StringComparison.Ordinal);

            // Missing required arg, extra arg, NaN/Inf, and unknown command all return ERR: text (>= 0).
            Assert.StartsWith("ERR:", SendCommand(instance, "set_ap"), StringComparison.Ordinal);
            Assert.StartsWith("ERR:", SendCommand(instance, "set_ap 100 28.5 999"), StringComparison.Ordinal);
            Assert.StartsWith("ERR:", SendCommand(instance, "set_ap NaN 0"), StringComparison.Ordinal);
            Assert.StartsWith("ERR:", SendCommand(instance, "set_ap inf 0"), StringComparison.Ordinal);
            Assert.StartsWith("ERR:", SendCommand(instance, "set_ap 100 NaN"), StringComparison.Ordinal);
            Assert.StartsWith("ERR:", SendCommand(instance, "set_ap 100 inf"), StringComparison.Ordinal);
            Assert.StartsWith("ERR:", SendCommand(instance, "does_not_exist foo"), StringComparison.Ordinal);

            // Quoted string with spaces and escaped quotes succeeds.
            string noteReply = SendCommand(instance, "set_note \"hello \\\"orbit\\\"\"");
            Assert.StartsWith("OK:", noteReply, StringComparison.Ordinal);
            Assert.Contains("hello \"orbit\"", noteReply, StringComparison.Ordinal);

            // VM remained healthy and prior numeric settings were untouched.
            string status = SendCommand(instance, "mission_status");
            Assert.Contains("ap_km=100.0", status);
            Assert.Contains("inc_deg=28.5", status);
        }

        [Fact]
        public void AscentM3_TickEdgeCases()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("ascent_m3.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            // 1. Prelaunch -> Ascent at MET=0.0.
            uint tick = 0u;
            TelemetryFrame tlm = MakeTelemetry(70.0, Situation.Prelaunch, tick++);
            tlm.Met = 0.0;
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) != 0);

            // 2. dt == 0 during high-Q Ascent yields finite throttle and unit steering quaternion.
            tlm = MakeTelemetry(10_000.0, Situation.Flying, tick++);
            tlm.Met = 0.02;
            tlm.Dt = 0.0;
            tlm.Apoapsis = 25_000.0;
            tlm.DynamicPressure = 42_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.False(float.IsNaN(cmd.Throttle) || float.IsInfinity(cmd.Throttle));
            Assert.InRange(cmd.Throttle, 0.35f, 1.0f);
            double qNorm = Math.Sqrt(
                (cmd.CookedTargetEci.X * cmd.CookedTargetEci.X) +
                (cmd.CookedTargetEci.Y * cmd.CookedTargetEci.Y) +
                (cmd.CookedTargetEci.Z * cmd.CookedTargetEci.Z) +
                (cmd.CookedTargetEci.W * cmd.CookedTargetEci.W));
            Assert.False(double.IsNaN(qNorm) || double.IsInfinity(qNorm));
            Assert.InRange(qNorm, 0.999999, 1.000001);

            // 3. Repeated FLAMEOUT_DETECTED only stages once per 1.5 s cooldown (advancing both Met and Dt).
            double met = 0.02;
            for (int i = 0; i < 80; i++)
            {
                met += 0.02;
                tlm = MakeTelemetry(12_000.0, Situation.Flying, tick++);
                tlm.Met = met;
                tlm.Dt = 0.02;
                tlm.Apoapsis = 30_000.0;
                tlm.Flags = 0u;
                cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);
            }

            met += 0.02;
            tlm = MakeTelemetry(12_000.0, Situation.Flying, tick++);
            tlm.Met = met;
            tlm.Dt = 0.02;
            tlm.Apoapsis = 30_000.0;
            tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) != 0);

            for (int i = 0; i < 70; i++)
            {
                met += 0.02;
                tlm = MakeTelemetry(12_000.0, Situation.Flying, tick++);
                tlm.Met = met;
                tlm.Dt = 0.02;
                tlm.Apoapsis = 30_000.0;
                tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
                cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0, $"Unexpected re-stage during cooldown at step {i}");
            }

            int reStages = 0;
            for (int i = 0; i < 10; i++)
            {
                met += 0.02;
                tlm = MakeTelemetry(12_000.0, Situation.Flying, tick++);
                tlm.Met = met;
                tlm.Dt = 0.02;
                tlm.Apoapsis = 30_000.0;
                tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
                cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                if ((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) != 0)
                {
                    reStages++;
                }
            }

            Assert.Equal(1, reStages);

            // 4. CoastToAp ignores zero/negative time_to_ap and hyperbolic eccentricity >= 1.0.
            met += 0.02;
            tlm = MakeTelemetry(55_000.0, Situation.SubOrbital, tick++);
            tlm.Met = met;
            tlm.Apoapsis = 86_000.0;
            tlm.TimeToAp = 45.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=CoastToAp", SendCommand(instance, "mission_status"));

            met += 0.02;
            tlm = MakeTelemetry(75_000.0, Situation.SubOrbital, tick++);
            tlm.Met = met;
            tlm.Apoapsis = 86_000.0;
            tlm.TimeToAp = 0.0;
            tlm.Eccentricity = 0.2;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=CoastToAp", SendCommand(instance, "mission_status"));

            met += 0.02;
            tlm.TickCount = tick++;
            tlm.Met = met;
            tlm.TimeToAp = -5.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=CoastToAp", SendCommand(instance, "mission_status"));

            met += 0.02;
            tlm.TickCount = tick++;
            tlm.Met = met;
            tlm.TimeToAp = 5.0;
            tlm.Eccentricity = 1.05;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=CoastToAp", SendCommand(instance, "mission_status"));

            // 5. Initializing while already Orbiting must not stage or ignite.
            var orbitDispatcher = new RecordingDispatcher();
            using var orbitInstance = engine.Instantiate(module, orbitDispatcher);
            Assert.Equal(KwasmStatus.Ok, orbitInstance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            tlm = MakeTelemetry(85_000.0, Situation.Orbiting, 0u);
            tlm.Apoapsis = 90_000.0;
            tlm.Periapsis = 82_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, orbitInstance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=Orbit", SendCommand(orbitInstance, "mission_status"));
        }

        [Fact]
        public void GravityTurnM4_WasmSizeManifestMissionAndSaveRestore()
        {
            byte[] wasm = TestFixtures.LoadWasm("gravity_turn_m4.wasm");
            Assert.True(wasm.Length < 512 * 1024, $"gravity_turn_m4.wasm exceeded 512 KiB: {wasm.Length} B");

            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(wasm);
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains(dispatcher.Logs, entry => entry.Message.Contains("GravityTurnM4 ready", StringComparison.Ordinal));

            byte[] manifestBuf = new byte[KwasmAbiConstants.ScratchSize];
            int manifestLen = instance.GetCommandManifest(manifestBuf, KwasmAbiConstants.DefaultFuelBudget);
            Assert.True(manifestLen > 0);
            List<string> names = CommandProcessor.ExtractManifestCommandNames(Encoding.UTF8.GetString(manifestBuf, 0, manifestLen));
            Assert.Contains("set_ap", names);
            Assert.Contains("set_stopping_time", names);
            Assert.Contains("mission_status", names);

            Assert.StartsWith("OK:", SendCommand(instance, "set_ap 95 5"), StringComparison.Ordinal);
            Assert.StartsWith("OK:", SendCommand(instance, "set_stopping_time 1.5"), StringComparison.Ordinal);

            // Prelaunch -> VerticalAscent
            TelemetryFrame tlm = MakeTelemetry(70.0, Situation.Prelaunch, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0);
            Assert.Equal((uint)SasMode.Unchanged, cmd.SasMode);
            Assert.Equal(1.5f, cmd.CookedMaxStoppingTime);
            Assert.Equal(1.0f, cmd.Throttle);
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) != 0);

            // VerticalAscent -> GravityTurn
            tlm = MakeTelemetry(500.0, Situation.Flying, 1u);
            tlm.VelSrf = new Vec3d(75.0, 0.0, 0.0);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=GravityTurn", SendCommand(instance, "mission_status"));

            // MECO -> CoastToAp
            tlm = MakeTelemetry(55_000.0, Situation.SubOrbital, 2u);
            tlm.Apoapsis = 96_000.0;
            tlm.TimeToAp = 45.0;
            tlm.Eccentricity = 0.4;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=CoastToAp", SendCommand(instance, "mission_status"));

            // Save/restore into fresh instance preserves state.
            byte[] stateBuf = new byte[KwasmAbiConstants.ScratchSize];
            int savedLen = instance.SaveState(stateBuf, out uint schemaVer, KwasmAbiConstants.EmergencyFuelBudget);
            Assert.True(savedLen > 0);
            using var restored = engine.Instantiate(module, new RecordingDispatcher());
            Assert.Equal(KwasmStatus.Ok, restored.LoadState(stateBuf, savedLen, schemaVer, KwasmAbiConstants.EmergencyFuelBudget));
            string restoredStatus = SendCommand(restored, "mission_status");
            Assert.Contains("phase=CoastToAp", restoredStatus);
            Assert.Contains("ap_km=95.0", restoredStatus);
            Assert.Contains("inc_deg=5.0", restoredStatus);
            Assert.Contains("stop_s=1.50", restoredStatus);

            // Circularize alignment gate holds throttle at zero until aligned.
            tlm = MakeTelemetry(85_000.0, Situation.SubOrbital, 3u);
            tlm.VelEci = new Vec3d(0.0, 2_100.0, 0.0);
            tlm.Apoapsis = 96_000.0;
            tlm.Periapsis = 30_000.0;
            tlm.TimeToAp = 10.0;
            tlm.Eccentricity = 0.3;
            tlm.SteeringErrorRad = 0.5; // > 15 deg
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, restored.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=Circularize", SendCommand(restored, "mission_status"));
            tlm.TickCount = 4u;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, restored.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.True((cmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0);

            // Aligned -> full burn -> reach orbit -> release.
            tlm.TickCount = 5u;
            tlm.SteeringErrorRad = 0.02;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, restored.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(1.0f, cmd.Throttle);

            tlm.TickCount = 6u;
            tlm.Periapsis = 94_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, restored.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=Orbit", SendCommand(restored, "mission_status"));

            // Hyperbolic overshoot (ecc >= 1.0, negative ApA) in Circularize must cut throttle immediately.
            using var hyp = engine.Instantiate(module, new RecordingDispatcher());
            byte[] circJson = Encoding.UTF8.GetBytes("{\"phase\":\"Circularize\",\"target_ap_m\":85000.0}");
            Assert.Equal(KwasmStatus.Ok, hyp.LoadState(circJson, circJson.Length, 1u, KwasmAbiConstants.EmergencyFuelBudget));
            tlm = MakeTelemetry(90_000.0, Situation.Escaping, 0u);
            tlm.Apoapsis = -400_000.0;
            tlm.Periapsis = 65_000.0;
            tlm.Eccentricity = 1.08;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, hyp.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=Orbit", SendCommand(hyp, "mission_status"));
        }

        private sealed class M5MockDispatcher : IKwasmHostDispatcher
        {
            public sealed class MockModule
            {
                public string Name { get; }
                public HashSet<string> SupportedEvents { get; } = new HashSet<string>(StringComparer.Ordinal);
                public List<string> EventsTriggered { get; } = new List<string>();

                public MockModule(string name, params string[] supportedEvents)
                {
                    Name = name;
                    foreach (string ev in supportedEvents)
                    {
                        SupportedEvents.Add(ev);
                    }
                }
            }

            public sealed class MockPart
            {
                public string Tag { get; }
                public Dictionary<string, MockModule> Modules { get; } = new Dictionary<string, MockModule>(StringComparer.OrdinalIgnoreCase);

                public MockPart(string tag)
                {
                    Tag = tag;
                }
            }

            public sealed class MockBody
            {
                public string Name { get; }
                public BodyInfo Info;
                public Vec3d PosEci;
                public Vec3d VelEci;

                public MockBody(string name, BodyInfo info, Vec3d posEci, Vec3d velEci)
                {
                    Name = name;
                    Info = info;
                    PosEci = posEci;
                    VelEci = velEci;
                }
            }

            public sealed class MockNode
            {
                public double Ut;
                public double Radial;
                public double Normal;
                public double Prograde;
                public Vec3d? OverrideBurnVector;
                public bool Removed;
            }

            public sealed class MockVecDraw
            {
                public uint Frame;
                public Vec3d Start;
                public Vec3d Vec;
                public uint Rgba;
                public float Width;
                public string Label = string.Empty;
                public bool Visible = true;
                public bool Destroyed;
            }

            public HandleTable Handles { get; }
            public RecordingDispatcher BaseLog { get; } = new RecordingDispatcher();
            public List<MockPart> Parts { get; } = new List<MockPart>();
            public List<MockBody> Bodies { get; } = new List<MockBody>();
            public MockBody? CurrentBody { get; set; }
            public MockBody? TargetBody { get; set; }
            public Vec3d VesselPosEci { get; set; }
            public Vec3d VesselVelEci { get; set; }
            public List<OrbitPatchInfo> VesselPatches { get; } = new List<OrbitPatchInfo>();
            public List<MockNode> Nodes { get; } = new List<MockNode>();
            public List<MockVecDraw> VecDraws { get; } = new List<MockVecDraw>();
            public List<double> WarpToTargets { get; } = new List<double>();
            public Queue<AbiError> WarpToErrorQueue { get; } = new Queue<AbiError>();
            public bool WarpToKeepRateOne { get; set; }
            public int WarpCancelCount { get; private set; }
            public double WarpRate { get; set; } = 1.0;
            public bool IsPhysicsWarp { get; set; }
            public int NodeUpdateCount { get; private set; }
            public Action<MockNode, List<OrbitPatchInfo>>? OnNodeUpdated { get; set; }

            public M5MockDispatcher()
            {
                Handles = new HandleTable(HandleTable.DefaultCapacity, (kind, target) =>
                {
                    if (kind == HandleKind.VecDraw && target is MockVecDraw vd)
                    {
                        vd.Destroyed = true;
                    }
                });
            }

            public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                switch (importId)
                {
                    case KwasmImportId.HostLog:
                    case KwasmImportId.HostHudText:
                    case KwasmImportId.HostSetStatus:
                        return BaseLog.Dispatch(importId, memory, ref args);

                    case KwasmImportId.HostHandleRelease:
                        return Handles.Release(args.GetU64(0)) ? (long)AbiError.Ok : (long)AbiError.InvalidHandle;

                    case KwasmImportId.HostHandleIsValid:
                        return Handles.IsValid(args.GetU64(0)) ? 1L : 0L;

                    case KwasmImportId.HostPartList:
                    {
                        uint outPtr = args.GetU32(0);
                        uint cap = args.GetU32(1);
                        if (cap == 0u)
                        {
                            return Parts.Count;
                        }
                        if (cap < (uint)Parts.Count)
                        {
                            return (long)AbiError.BufferTooSmall;
                        }
                        for (int i = 0; i < Parts.Count; i++)
                        {
                            ulong h = Handles.Allocate(HandleKind.Part, Parts[i]);
                            AbiError err = WriteStruct(memory, outPtr + (uint)(i * sizeof(ulong)), h);
                            if (err != AbiError.Ok)
                            {
                                return (long)err;
                            }
                        }
                        return Parts.Count;
                    }

                    case KwasmImportId.HostPartGetModule:
                    {
                        ulong partH = args.GetU64(0);
                        uint namePtr = args.GetU32(1);
                        uint nameLen = args.GetU32(2);
                        if (!Handles.TryGet<MockPart>(partH, HandleKind.Part, out MockPart? part) || part == null)
                        {
                            return 0L;
                        }
                        string? name = ReadUtf8(memory, namePtr, nameLen, out AbiError err);
                        if (err != AbiError.Ok || name == null || !part.Modules.TryGetValue(name, out MockModule? mod))
                        {
                            return 0L;
                        }
                        return unchecked((long)Handles.Allocate(HandleKind.PartModule, mod));
                    }

                    case KwasmImportId.HostModuleDoEvent:
                    {
                        ulong modH = args.GetU64(0);
                        uint evPtr = args.GetU32(1);
                        uint evLen = args.GetU32(2);
                        if (!Handles.TryGet<MockModule>(modH, HandleKind.PartModule, out MockModule? mod) || mod == null)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        string? ev = ReadUtf8(memory, evPtr, evLen, out AbiError err);
                        if (err != AbiError.Ok || ev == null)
                        {
                            return (long)err;
                        }
                        if (!mod.SupportedEvents.Contains(ev))
                        {
                            return (long)AbiError.NotFound;
                        }
                        mod.EventsTriggered.Add(ev);
                        return (long)AbiError.Ok;
                    }

                    case KwasmImportId.HostBodyCurrent:
                        return CurrentBody == null ? 0L : unchecked((long)Handles.Allocate(HandleKind.Body, CurrentBody));

                    case KwasmImportId.HostBodyFind:
                    {
                        string? name = ReadUtf8(memory, args.GetU32(0), args.GetU32(1), out AbiError err);
                        if (err != AbiError.Ok || string.IsNullOrEmpty(name))
                        {
                            return 0L;
                        }
                        for (int i = 0; i < Bodies.Count; i++)
                        {
                            if (string.Equals(Bodies[i].Name, name, StringComparison.OrdinalIgnoreCase))
                            {
                                return unchecked((long)Handles.Allocate(HandleKind.Body, Bodies[i]));
                            }
                        }
                        return 0L;
                    }

                    case KwasmImportId.HostBodyGetInfo:
                    {
                        ulong bodyH = args.GetU64(0);
                        uint outPtr = args.GetU32(1);
                        if (!Handles.TryGet<MockBody>(bodyH, HandleKind.Body, out MockBody? body) || body == null)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        return (long)WriteStruct(memory, outPtr, body.Info);
                    }

                    case KwasmImportId.HostOrbitPredictPosVel:
                    {
                        ulong targetH = args.GetU64(0);
                        uint outPosPtr = args.GetU32(2);
                        uint outVelPtr = args.GetU32(3);
                        Vec3d pos;
                        Vec3d vel;
                        if (targetH == 0UL)
                        {
                            pos = VesselPosEci;
                            vel = VesselVelEci;
                        }
                        else if (Handles.TryGet<MockBody>(targetH, HandleKind.Body, out MockBody? body) && body != null)
                        {
                            pos = body.PosEci;
                            vel = body.VelEci;
                        }
                        else
                        {
                            return (long)AbiError.InvalidHandle;
                        }

                        AbiError posErr = WriteStruct(memory, outPosPtr, pos);
                        if (posErr != AbiError.Ok)
                        {
                            return (long)posErr;
                        }
                        return (long)WriteStruct(memory, outVelPtr, vel);
                    }

                    case KwasmImportId.HostOrbitGetPatchCount:
                        return VesselPatches.Count;

                    case KwasmImportId.HostOrbitGetPatchInfo:
                    {
                        uint idx = args.GetU32(1);
                        uint outPtr = args.GetU32(2);
                        if (idx >= (uint)VesselPatches.Count)
                        {
                            return (long)AbiError.InvalidArg;
                        }
                        return (long)WriteStruct(memory, outPtr, VesselPatches[(int)idx]);
                    }

                    case KwasmImportId.HostNodeCreate:
                    {
                        var node = new MockNode
                        {
                            Ut = args.GetF64(0),
                            Radial = args.GetF64(1),
                            Normal = args.GetF64(2),
                            Prograde = args.GetF64(3),
                        };
                        Nodes.Add(node);
                        return unchecked((long)Handles.Allocate(HandleKind.ManeuverNode, node));
                    }

                    case KwasmImportId.HostNodeUpdate:
                    {
                        ulong nodeH = args.GetU64(0);
                        if (!Handles.TryGet<MockNode>(nodeH, HandleKind.ManeuverNode, out MockNode? node) || node == null || node.Removed)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        node.Ut = args.GetF64(1);
                        node.Radial = args.GetF64(2);
                        node.Normal = args.GetF64(3);
                        node.Prograde = args.GetF64(4);
                        NodeUpdateCount++;
                        OnNodeUpdated?.Invoke(node, VesselPatches);
                        return (long)AbiError.Ok;
                    }

                    case KwasmImportId.HostNodeRemove:
                    {
                        ulong nodeH = args.GetU64(0);
                        if (!Handles.TryGet<MockNode>(nodeH, HandleKind.ManeuverNode, out MockNode? node) || node == null || node.Removed)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        node.Removed = true;
                        Handles.Release(nodeH);
                        return (long)AbiError.Ok;
                    }

                    case KwasmImportId.HostNodeGetNext:
                    {
                        MockNode? earliest = null;
                        double bestUt = double.PositiveInfinity;
                        for (int i = 0; i < Nodes.Count; i++)
                        {
                            MockNode n = Nodes[i];
                            if (!n.Removed && n.Ut < bestUt)
                            {
                                bestUt = n.Ut;
                                earliest = n;
                            }
                        }
                        return earliest == null ? 0L : unchecked((long)Handles.Allocate(HandleKind.ManeuverNode, earliest));
                    }

                    case KwasmImportId.HostNodeGetBurnVector:
                    {
                        ulong nodeH = args.GetU64(0);
                        uint outVecPtr = args.GetU32(1);
                        uint outUtPtr = args.GetU32(2);
                        if (!Handles.TryGet<MockNode>(nodeH, HandleKind.ManeuverNode, out MockNode? node) || node == null || node.Removed)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        Vec3d burnVec = node.OverrideBurnVector ?? new Vec3d(node.Prograde, node.Normal, node.Radial);
                        AbiError vecErr = WriteStruct(memory, outVecPtr, burnVec);
                        if (vecErr != AbiError.Ok)
                        {
                            return (long)vecErr;
                        }
                        return (long)WriteStruct(memory, outUtPtr, node.Ut);
                    }

                    case KwasmImportId.HostWarpSetRate:
                        return (long)AbiError.Ok;

                    case KwasmImportId.HostWarpTo:
                        WarpToTargets.Add(args.GetF64(0));
                        if (WarpToErrorQueue.Count > 0)
                        {
                            AbiError err = WarpToErrorQueue.Dequeue();
                            if (err != AbiError.Ok)
                            {
                                return (long)err;
                            }
                        }
                        if (!WarpToKeepRateOne)
                        {
                            WarpRate = 100.0;
                        }
                        return (long)AbiError.Ok;

                    case KwasmImportId.HostWarpCancel:
                        WarpCancelCount++;
                        WarpRate = 1.0;
                        return (long)AbiError.Ok;

                    case KwasmImportId.HostWarpGetStatus:
                    {
                        AbiError rateErr = WriteStruct(memory, args.GetU32(0), WarpRate);
                        if (rateErr != AbiError.Ok)
                        {
                            return (long)rateErr;
                        }
                        return (long)WriteStruct(memory, args.GetU32(1), IsPhysicsWarp ? 1u : 0u);
                    }

                    case KwasmImportId.HostTargetCurrent:
                        return TargetBody == null ? 0L : unchecked((long)Handles.Allocate(HandleKind.Body, TargetBody));

                    case KwasmImportId.HostTargetSet:
                    {
                        ulong targetH = args.GetU64(0);
                        if (!Handles.TryGet<MockBody>(targetH, HandleKind.Body, out MockBody? body) || body == null)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        TargetBody = body;
                        return (long)AbiError.Ok;
                    }

                    case KwasmImportId.HostTargetClear:
                        TargetBody = null;
                        return (long)AbiError.Ok;

                    case KwasmImportId.HostVecdrawCreate:
                    {
                        if (ReadStruct(memory, args.GetU32(1), out Vec3d start) != AbiError.Ok ||
                            ReadStruct(memory, args.GetU32(2), out Vec3d vec) != AbiError.Ok)
                        {
                            return 0L;
                        }
                        string? label = ReadUtf8(memory, args.GetU32(5), args.GetU32(6), out AbiError lblErr);
                        if (lblErr != AbiError.Ok)
                        {
                            return 0L;
                        }
                        var vd = new MockVecDraw
                        {
                            Frame = args.GetU32(0),
                            Start = start,
                            Vec = vec,
                            Rgba = args.GetU32(3),
                            Width = args.GetF32(4),
                            Label = label ?? string.Empty,
                        };
                        VecDraws.Add(vd);
                        return unchecked((long)Handles.Allocate(HandleKind.VecDraw, vd));
                    }

                    case KwasmImportId.HostVecdrawUpdate:
                    {
                        ulong vdH = args.GetU64(0);
                        if (!Handles.TryGet<MockVecDraw>(vdH, HandleKind.VecDraw, out MockVecDraw? vd) || vd == null || vd.Destroyed)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        AbiError startErr = ReadStruct(memory, args.GetU32(2), out Vec3d start);
                        if (startErr != AbiError.Ok)
                        {
                            return (long)startErr;
                        }
                        AbiError vecErr = ReadStruct(memory, args.GetU32(3), out Vec3d vec);
                        if (vecErr != AbiError.Ok)
                        {
                            return (long)vecErr;
                        }
                        vd.Frame = args.GetU32(1);
                        vd.Start = start;
                        vd.Vec = vec;
                        vd.Rgba = args.GetU32(4);
                        vd.Visible = args.GetU32(5) != 0u;
                        return (long)AbiError.Ok;
                    }

                    case KwasmImportId.HostVecdrawDestroy:
                    {
                        ulong vdH = args.GetU64(0);
                        if (!Handles.TryGet<MockVecDraw>(vdH, HandleKind.VecDraw, out MockVecDraw? vd) || vd == null || vd.Destroyed)
                        {
                            return (long)AbiError.InvalidHandle;
                        }
                        vd.Destroyed = true;
                        Handles.Release(vdH);
                        return (long)AbiError.Ok;
                    }

                    default:
                        return (long)AbiError.Unsupported;
                }
            }

            private static string? ReadUtf8(IKwasmCallerMemory memory, uint ptr, uint len, out AbiError err)
            {
                if (len == 0u)
                {
                    err = AbiError.Ok;
                    return string.Empty;
                }

                byte[] buf = new byte[len];
                err = memory.Read(ptr, buf, 0, buf.Length);
                return err == AbiError.Ok ? Encoding.UTF8.GetString(buf) : null;
            }

            private static unsafe AbiError WriteStruct<T>(IKwasmCallerMemory memory, uint guestPtr, T value) where T : unmanaged
            {
                int size = sizeof(T);
                byte[] buf = new byte[size];
                MemoryMarshal.Write(buf.AsSpan(), in value);
                return memory.Write(guestPtr, buf, 0, size);
            }

            private static unsafe AbiError ReadStruct<T>(IKwasmCallerMemory memory, uint guestPtr, out T value) where T : unmanaged
            {
                int size = sizeof(T);
                byte[] buf = new byte[size];
                AbiError err = memory.Read(guestPtr, buf, 0, size);
                value = err == AbiError.Ok ? MemoryMarshal.Read<T>(buf.AsSpan()) : default;
                return err;
            }
        }

        private static M5MockDispatcher CreateKerbinMunDispatcher(string solarEventName = "Extend")
        {
            const double kerbinMu = 3.5316e12;
            const double kerbinRadius = 600_000.0;
            const double munMu = 6.5138398e10;
            const double munRadius = 200_000.0;
            const double munSma = 12_000_000.0;

            var dispatcher = new M5MockDispatcher();
            var kerbin = new M5MockDispatcher.MockBody(
                "Kerbin",
                new BodyInfo
                {
                    Mu = kerbinMu,
                    RadiusM = kerbinRadius,
                    AtmHeightM = 70_000.0,
                    SoiRadiusM = 84_159_286.0,
                    BodyId = 1,
                    ParentBodyId = 0,
                    Flags = (uint)BodyInfoFlags.HasAtmosphere,
                },
                new Vec3d(0.0, 0.0, 0.0),
                new Vec3d(0.0, 0.0, 0.0));

            double munAngle = 115.0 * Math.PI / 180.0;
            double munV = Math.Sqrt(kerbinMu / munSma);
            var mun = new M5MockDispatcher.MockBody(
                "Mun",
                new BodyInfo
                {
                    Mu = munMu,
                    RadiusM = munRadius,
                    SoiRadiusM = 2_429_559.0,
                    BodyId = 2,
                    ParentBodyId = 1,
                },
                new Vec3d(munSma * Math.Cos(munAngle), munSma * Math.Sin(munAngle), 0.0),
                new Vec3d(-munV * Math.Sin(munAngle), munV * Math.Cos(munAngle), 0.0));

            dispatcher.Bodies.Add(kerbin);
            dispatcher.Bodies.Add(mun);
            dispatcher.CurrentBody = kerbin;

            double kerbinOrbV = Math.Sqrt(kerbinMu / 680_000.0);
            dispatcher.VesselPosEci = new Vec3d(680_000.0, 0.0, 0.0);
            dispatcher.VesselVelEci = new Vec3d(0.0, kerbinOrbV, 0.0);

            dispatcher.VesselPatches.Add(new OrbitPatchInfo
            {
                BodyId = 1,
                EndTransition = (uint)OrbitEndTransition.Encounter,
                StartUt = 100.0,
                EndUt = 26_785.0,
            });
            dispatcher.VesselPatches.Add(new OrbitPatchInfo
            {
                BodyId = 2,
                PeriapsisM = 50_000.0,
                SemiMajorAxisM = -180_000.0,
                StartUt = 26_785.0,
                EndUt = 28_785.0,
            });

            var solarPart = new M5MockDispatcher.MockPart("solar_1");
            solarPart.Modules["ModuleDeployableSolarPanel"] = new M5MockDispatcher.MockModule(
                "ModuleDeployableSolarPanel",
                solarEventName);
            dispatcher.Parts.Add(solarPart);

            return dispatcher;
        }

        private static TelemetryFrame MakeMunTelemetry(double ut, uint tickCount, int bodyId = 1)
        {
            TelemetryFrame tlm = MakeTelemetry(80_000.0, Situation.Orbiting, tickCount);
            tlm.Ut = ut;
            tlm.MainBodyId = bodyId;
            tlm.BodyMu = bodyId == 2 ? 6.5138398e10 : 3.5316e12;
            tlm.BodyRadius = bodyId == 2 ? 200_000.0 : 600_000.0;
            tlm.PosEci = bodyId == 2 ? new Vec3d(250_000.0, 0.0, 0.0) : new Vec3d(680_000.0, 0.0, 0.0);
            tlm.VelEci = bodyId == 2 ? new Vec3d(0.0, 800.0, 0.0) : new Vec3d(0.0, 2278.9, 0.0);
            tlm.AttitudeEci = bodyId == 2 ? new Quatd(0.0, 0.0, 1.0, 0.0) : Quatd.Identity;
            tlm.Periapsis = bodyId == 2 ? 50_000.0 : 80_000.0;
            tlm.SemiMajorAxis = bodyId == 2 ? -180_000.0 : 680_000.0;
            tlm.Mass = 5_000.0;
            tlm.MaxThrust = 60_000.0;
            tlm.SteeringErrorRad = 0.01;
            return tlm;
        }

        private static double ExtractMetricDouble(string status, string key)
        {
            string prefix = key + "=";
            foreach (string part in status.Split(' '))
            {
                if (part.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return double.Parse(part.Substring(prefix.Length), System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            throw new Xunit.Sdk.XunitException($"Missing '{key}' in status '{status}'");
        }

        [Fact]
        public void MunTransferM5_WasmSizeManifestFullMissionAndZeroLeakedHandles()
        {
            byte[] wasm = TestFixtures.LoadWasm("mun_transfer_m5.wasm");
            Assert.True(wasm.Length < 512 * 1024, $"mun_transfer_m5.wasm exceeded 512 KiB: {wasm.Length} B");

            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(wasm);
            var dispatcher = CreateKerbinMunDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains(dispatcher.BaseLog.Logs, entry => entry.Message.Contains("MunTransferM5 ready", StringComparison.Ordinal));

            byte[] manifestBuf = new byte[KwasmAbiConstants.ScratchSize];
            int manifestLen = instance.GetCommandManifest(manifestBuf, KwasmAbiConstants.DefaultFuelBudget);
            Assert.True(manifestLen > 0, $"GetCommandManifest failed: {instance.LastError}");
            List<string> names = CommandProcessor.ExtractManifestCommandNames(Encoding.UTF8.GetString(manifestBuf, 0, manifestLen));
            Assert.Contains("start_transfer", names);
            Assert.Contains("mun_status", names);
            Assert.Contains("deploy_solar", names);

            Assert.StartsWith("OK:", SendCommand(instance, "start_transfer 50000"), StringComparison.Ordinal);

            // 1. Planning -> WarpingToTransfer
            TelemetryFrame tlm = MakeMunTelemetry(100.0, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.NotNull(dispatcher.TargetBody);
            Assert.Equal("Mun", dispatcher.TargetBody!.Name);
            Assert.Single(dispatcher.Nodes);
            Assert.False(dispatcher.Nodes[0].Removed);
            Assert.Single(dispatcher.VecDraws);
            Assert.False(dispatcher.VecDraws[0].Destroyed);

            string status = SendCommand(instance, "mun_status");
            Assert.Contains("phase=WarpingToTransfer", status);
            Assert.Contains("encounter=true", status);
            double transferUt = ExtractMetricDouble(status, "transfer_ut");
            double transferDv = ExtractMetricDouble(status, "transfer_dv");
            Assert.True(transferUt >= 130.0);
            double expectedTransferLead = Math.Clamp(0.5 * transferDv / 12.0, 5.0, 300.0);
            Assert.True(expectedTransferLead > 30.0);

            // 2. WarpingToTransfer triggers WarpTo with half-lead + 60s slew margin
            tlm = MakeMunTelemetry(101.0, 1u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.NotEmpty(dispatcher.WarpToTargets);
            Assert.InRange(
                dispatcher.WarpToTargets[0],
                transferUt - expectedTransferLead - 60.5,
                transferUt - expectedTransferLead - 59.5);

            // 3. Reached warp target -> WarpCancel & AligningTransfer
            tlm = MakeMunTelemetry(transferUt - expectedTransferLead - 59.0, 2u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(1, dispatcher.WarpCancelCount);
            Assert.Contains("phase=AligningTransfer", SendCommand(instance, "mun_status"));

            // 4. AligningTransfer steers with zero throttle
            tlm = MakeMunTelemetry(transferUt - expectedTransferLead - 30.0, 3u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0);
            Assert.Equal(0.0f, cmd.Throttle);

            // 5. BurningTransfer gates throttle when unaligned (> 25 deg), applies throttle when aligned
            tlm = MakeMunTelemetry(transferUt - 1.0, 4u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            tlm = MakeMunTelemetry(transferUt, 5u);
            tlm.AttitudeEci = new Quatd(0.0, 0.0, Math.Sin(Math.PI / 8.0), Math.Cos(Math.PI / 8.0)); // 45 deg off
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);

            tlm = MakeMunTelemetry(transferUt + 0.5, 6u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True(cmd.Throttle > 0.05f);

            // 6. Transfer burn complete -> removes node, destroys VecDraw, deploys solar, enters WarpingToMunPe
            dispatcher.Nodes[0].OverrideBurnVector = new Vec3d(0.4, 0.0, 0.0);
            tlm = MakeMunTelemetry(transferUt + 10.0, 7u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.True(dispatcher.Nodes[0].Removed);
            Assert.True(dispatcher.VecDraws[0].Destroyed);
            Assert.Equal(new[] { "Extend" }, dispatcher.Parts[0].Modules["ModuleDeployableSolarPanel"].EventsTriggered);
            Assert.Contains("phase=WarpingToMunPe", SendCommand(instance, "mun_status"));
            Assert.Contains("solar=true", SendCommand(instance, "mun_status"));

            // 7. WarpingToMunPe respects 1.0s post-burn settle + thrust < 1.0 N, does NOT create capture node in Kerbin SOI, and warps to Mun SOI start - 60s
            int warpCountBeforeSoi = dispatcher.WarpToTargets.Count;
            tlm = MakeMunTelemetry(transferUt + 10.5, 8u, bodyId: 1);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCountBeforeSoi, dispatcher.WarpToTargets.Count);
            Assert.Contains("warp=false", SendCommand(instance, "mun_status"));

            tlm = MakeMunTelemetry(transferUt + 11.2, 9u, bodyId: 1);
            tlm.CurrentThrust = 10.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCountBeforeSoi, dispatcher.WarpToTargets.Count);
            Assert.Contains("warp=false", SendCommand(instance, "mun_status"));

            tlm = MakeMunTelemetry(transferUt + 20.0, 10u, bodyId: 1);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Single(dispatcher.Nodes);
            Assert.Single(dispatcher.VecDraws);
            Assert.True(dispatcher.WarpToTargets.Count > warpCountBeforeSoi);
            Assert.Equal(26_785.0 - 60.0, dispatcher.WarpToTargets[dispatcher.WarpToTargets.Count - 1], 3);
            Assert.Contains("warp=true warp_rate=100", SendCommand(instance, "mun_status"));

            // 8. Enter Mun SOI -> cancels SOI warp, creates capture node, amber VecDraw, and warps toward Pe
            tlm = MakeMunTelemetry(26_790.0, 11u, bodyId: 2);
            tlm.TimeToPe = 1_000.0;
            tlm.Eccentricity = 1.4;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(2, dispatcher.WarpCancelCount);
            Assert.Equal(2, dispatcher.Nodes.Count);
            Assert.False(dispatcher.Nodes[1].Removed);
            Assert.Equal(27_790.0, dispatcher.Nodes[1].Ut, 3);
            Assert.Equal(2, dispatcher.VecDraws.Count);
            Assert.False(dispatcher.VecDraws[1].Destroyed);

            // 9. TimeToPe shift > 1s updates capture node UT
            tlm = MakeMunTelemetry(26_800.0, 12u, bodyId: 2);
            tlm.TimeToPe = 995.0;
            tlm.Eccentricity = 1.4;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            double captureUt = ExtractMetricDouble(SendCommand(instance, "mun_status"), "capture_ut");
            Assert.Equal(27_795.0, captureUt, 3);
            Assert.Equal(27_795.0, dispatcher.Nodes[1].Ut, 3);

            // 10. Reach Mun Pe warp target -> WarpCancel & AligningCapture
            tlm = MakeMunTelemetry(captureUt - 19.0, 13u, bodyId: 2);
            tlm.TimeToPe = 19.0;
            tlm.Eccentricity = 1.4;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(3, dispatcher.WarpCancelCount);
            Assert.Contains("phase=AligningCapture", SendCommand(instance, "mun_status"));

            tlm = MakeMunTelemetry(captureUt - 1.0, 14u, bodyId: 2);
            tlm.TimeToPe = 1.0;
            tlm.Eccentricity = 1.4;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            // 11. BurningCapture gates throttle when unaligned, requires periapsis > 5_000 m, then completes
            tlm = MakeMunTelemetry(captureUt, 15u, bodyId: 2);
            tlm.TimeToPe = 0.0;
            tlm.Eccentricity = 1.2;
            tlm.AttitudeEci = Quatd.Identity; // +X vs -X burn = 180 deg off
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);

            tlm = MakeMunTelemetry(captureUt + 1.0, 16u, bodyId: 2);
            tlm.TimeToPe = 0.0;
            tlm.Eccentricity = 1.2;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True(cmd.Throttle > 0.05f);

            tlm = MakeMunTelemetry(captureUt + 2.0, 17u, bodyId: 2);
            tlm.Eccentricity = 0.05;
            tlm.Periapsis = 2_000.0; // <= 5_000 m must not complete
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=BurningCapture", SendCommand(instance, "mun_status"));

            dispatcher.Nodes[1].OverrideBurnVector = new Vec3d(-0.2, 0.0, 0.0);
            tlm = MakeMunTelemetry(captureUt + 5.0, 18u, bodyId: 2);
            tlm.Eccentricity = 0.02;
            tlm.Periapsis = 50_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.True(dispatcher.Nodes[1].Removed);
            Assert.True(dispatcher.VecDraws[1].Destroyed);
            Assert.Contains(dispatcher.BaseLog.HudMessages, h => h.Message == "Mun orbit achieved!");

            string finalStatus = SendCommand(instance, "mun_status");
            Assert.Contains("phase=Complete", finalStatus);
            Assert.Contains("solar=true", finalStatus);
            Assert.Contains("encounter=true", finalStatus);
            Assert.Equal(0, dispatcher.Handles.Count);
        }

        [Fact]
        public void MunTransferM5_SaveRestoreDeploySolarAndAbortCleanup()
        {
            byte[] wasm = TestFixtures.LoadWasm("mun_transfer_m5.wasm");
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(wasm);

            // 1. deploy_solar command fallback event & zero leaked handles
            var fallbackDispatcher = CreateKerbinMunDispatcher("Extend Solar Panel");
            using var solarInstance = engine.Instantiate(module, fallbackDispatcher);
            Assert.Equal(KwasmStatus.Ok, solarInstance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK:", SendCommand(solarInstance, "deploy_solar"), StringComparison.Ordinal);
            Assert.Equal(
                new[] { "Extend Solar Panel" },
                fallbackDispatcher.Parts[0].Modules["ModuleDeployableSolarPanel"].EventsTriggered);
            Assert.Contains("solar=true", SendCommand(solarInstance, "mun_status"));
            Assert.Equal(0, fallbackDispatcher.Handles.Count);

            // 1b. deploy_solar with 0 panels keeps solar=false
            var noSolarDispatcher = CreateKerbinMunDispatcher();
            noSolarDispatcher.Parts.Clear();
            using var noSolarInstance = engine.Instantiate(module, noSolarDispatcher);
            Assert.Equal(KwasmStatus.Ok, noSolarInstance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK: extended 0 solar panel", SendCommand(noSolarInstance, "deploy_solar"), StringComparison.Ordinal);
            Assert.Contains("solar=false", SendCommand(noSolarInstance, "mun_status"));
            Assert.Equal(0, noSolarDispatcher.Handles.Count);

            // 2. SaveState / LoadState round-trip mid-mission
            var dispatcher = CreateKerbinMunDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK:", SendCommand(instance, "start_transfer 75000"), StringComparison.Ordinal);

            TelemetryFrame tlm = MakeMunTelemetry(100.0, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            byte[] stateBuf = new byte[KwasmAbiConstants.ScratchSize];
            int savedLen = instance.SaveState(stateBuf, out uint schemaVer, KwasmAbiConstants.EmergencyFuelBudget);
            Assert.True(savedLen > 0);
            Assert.Equal(1u, schemaVer);

            var restoredDispatcher = CreateKerbinMunDispatcher();
            restoredDispatcher.Nodes.Add(new M5MockDispatcher.MockNode
            {
                Ut = 500.0,
                Prograde = 856.0,
            });
            using var restored = engine.Instantiate(module, restoredDispatcher);
            Assert.Equal(KwasmStatus.Ok, restored.LoadState(stateBuf, savedLen, schemaVer, KwasmAbiConstants.EmergencyFuelBudget));
            string restoredStatus = SendCommand(restored, "mun_status");
            Assert.Contains("phase=WarpingToTransfer", restoredStatus);
            Assert.Contains("alt_km=75.0", restoredStatus);

            // 3. OnAbort cleans up active maneuver node & vecdraw and leaks 0 handles
            byte[] abortReason = Encoding.UTF8.GetBytes("manual_abort");
            Assert.Equal(
                KwasmAbiConstants.AbortUnhandled,
                instance.OnAbort(abortReason, abortReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));
            Assert.True(dispatcher.Nodes[0].Removed);
            Assert.True(dispatcher.VecDraws[0].Destroyed);
            Assert.Contains("phase=Failed", SendCommand(instance, "mun_status"));
            Assert.Equal(0, dispatcher.Handles.Count);

            Assert.Equal(
                KwasmAbiConstants.AbortUnhandled,
                restored.OnAbort(abortReason, abortReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));
            Assert.Equal(0, restoredDispatcher.Handles.Count);
        }

        [Fact]
        public void MunTransferM5_PostBurnWarpSettleAndRetryWhenRejectedOrStuckAt1x()
        {
            byte[] wasm = TestFixtures.LoadWasm("mun_transfer_m5.wasm");
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(wasm);
            var dispatcher = CreateKerbinMunDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK:", SendCommand(instance, "start_transfer 50000"), StringComparison.Ordinal);

            TelemetryFrame tlm = MakeMunTelemetry(100.0, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            double transferUt = ExtractMetricDouble(SendCommand(instance, "mun_status"), "transfer_ut");

            // Enter AligningTransfer -> BurningTransfer -> cut off burn at transferUt + 10.0
            tlm = MakeMunTelemetry(transferUt - 1.0, 1u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            tlm = MakeMunTelemetry(transferUt, 2u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            dispatcher.Nodes[0].OverrideBurnVector = new Vec3d(0.2, 0.0, 0.0);
            int warpCallsAtCutoff = dispatcher.WarpToTargets.Count;
            tlm = MakeMunTelemetry(transferUt + 10.0, 3u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=WarpingToMunPe", SendCommand(instance, "mun_status"));

            // 1. Inside 1.0s settle window -> no warp_to
            tlm = MakeMunTelemetry(transferUt + 10.5, 4u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsAtCutoff, dispatcher.WarpToTargets.Count);

            // 2. Past 1.0s settle, but thrust >= 1.0 N -> no warp_to
            tlm = MakeMunTelemetry(transferUt + 11.2, 5u);
            tlm.CurrentThrust = 2.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsAtCutoff, dispatcher.WarpToTargets.Count);

            // 3. First warp_to rejected by host (Err) -> warp remains false, does not stall
            dispatcher.WarpToErrorQueue.Enqueue(AbiError.Unsupported);
            tlm = MakeMunTelemetry(transferUt + 11.4, 6u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsAtCutoff + 1, dispatcher.WarpToTargets.Count);
            Assert.Contains("warp=false warp_rate=1", SendCommand(instance, "mun_status"));

            // 4. Within 2.0s cooldown -> does not retry yet
            tlm = MakeMunTelemetry(transferUt + 12.5, 7u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsAtCutoff + 1, dispatcher.WarpToTargets.Count);

            // 5. Retry succeeds with Ok, but KSP warp_rate stays 1.0 -> warp=true warp_rate=1 transiently
            dispatcher.WarpToKeepRateOne = true;
            tlm = MakeMunTelemetry(transferUt + 13.5, 8u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsAtCutoff + 2, dispatcher.WarpToTargets.Count);
            Assert.Contains("warp=true warp_rate=1", SendCommand(instance, "mun_status"));

            // 6. Within 2.0s cooldown while rate == 1 -> waits
            tlm = MakeMunTelemetry(transferUt + 14.5, 9u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsAtCutoff + 2, dispatcher.WarpToTargets.Count);

            // 7. After 2.0s cooldown with > 30s remaining -> retries warp_to and reaches rate=100
            dispatcher.WarpToKeepRateOne = false;
            tlm = MakeMunTelemetry(transferUt + 15.6, 10u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsAtCutoff + 3, dispatcher.WarpToTargets.Count);
            Assert.Contains("warp=true warp_rate=100", SendCommand(instance, "mun_status"));
        }

        [Fact]
        public void MunTransferM5_PlanningSweepAvoidsImpactAndZeroSweepWhenAlreadySafe()
        {
            byte[] wasm = TestFixtures.LoadWasm("mun_transfer_m5.wasm");
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(wasm);

            // 1. Safe initial Mun Pe (50 km) performs 0 node updates.
            var safeDispatcher = CreateKerbinMunDispatcher();
            using var safeInstance = engine.Instantiate(module, safeDispatcher);
            Assert.Equal(KwasmStatus.Ok, safeInstance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK:", SendCommand(safeInstance, "start_transfer 50000"), StringComparison.Ordinal);

            TelemetryFrame tlm = MakeMunTelemetry(100.0, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, safeInstance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0, safeDispatcher.NodeUpdateCount);
            Assert.Contains("phase=WarpingToTransfer", SendCommand(safeInstance, "mun_status"));

            // 2. Impact initial Mun Pe (-192 km) sweeps <= 24 candidates and selects safe ~50 km node.
            const double kerbinMu = 3.5316e12;
            const double r1 = 680_000.0;
            const double r2 = 12_000_000.0;
            double aT = 0.5 * (r1 + r2);
            double nominalDv = Math.Sqrt(kerbinMu * (2.0 / r1 - 1.0 / aT)) - Math.Sqrt(kerbinMu / r1);

            var sweepDispatcher = CreateKerbinMunDispatcher();
            sweepDispatcher.VesselPatches[1] = new OrbitPatchInfo
            {
                BodyId = 2,
                PeriapsisM = -192_000.0,
                SemiMajorAxisM = -180_000.0,
                StartUt = 26_785.0,
                EndUt = 28_785.0,
            };
            sweepDispatcher.OnNodeUpdated = (node, patches) =>
            {
                double peM = -150_000.0;
                if (Math.Abs(node.Prograde - nominalDv) < 0.25)
                {
                    peM = -192_000.0;
                }
                else if (Math.Abs(node.Prograde - (nominalDv + 4.0)) < 0.25)
                {
                    peM = 50_000.0;
                }
                else if (Math.Abs(node.Prograde - (nominalDv + 8.0)) < 0.25)
                {
                    peM = 180_000.0;
                }

                OrbitPatchInfo munPatch = patches[1];
                munPatch.PeriapsisM = peM;
                patches[1] = munPatch;
            };

            using var sweepInstance = engine.Instantiate(module, sweepDispatcher);
            Assert.Equal(KwasmStatus.Ok, sweepInstance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK:", SendCommand(sweepInstance, "start_transfer 50000"), StringComparison.Ordinal);

            tlm = MakeMunTelemetry(100.0, 0u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, sweepInstance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            Assert.InRange(sweepDispatcher.NodeUpdateCount, 1, 25);
            Assert.Single(sweepDispatcher.Nodes);
            Assert.Equal(nominalDv + 4.0, sweepDispatcher.Nodes[0].Prograde, 1);

            string status = SendCommand(sweepInstance, "mun_status");
            Assert.Contains("phase=WarpingToTransfer", status);
            Assert.Contains("encounter=true", status);
            double plannedDv = ExtractMetricDouble(status, "transfer_dv");
            Assert.Equal(nominalDv + 4.0, plannedDv, 1);
        }

        [Fact]
        public void MunTransferM5_MunSoiNegativePeriapsisCorrectionAndCapture()
        {
            byte[] wasm = TestFixtures.LoadWasm("mun_transfer_m5.wasm");
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(wasm);
            var dispatcher = CreateKerbinMunDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.StartsWith("OK:", SendCommand(instance, "start_transfer 50000"), StringComparison.Ordinal);

            // Advance through Planning -> BurningTransfer -> WarpingToMunPe
            TelemetryFrame tlm = MakeMunTelemetry(100.0, 0u);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            double transferUt = ExtractMetricDouble(SendCommand(instance, "mun_status"), "transfer_ut");

            tlm = MakeMunTelemetry(transferUt - 1.0, 1u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            tlm = MakeMunTelemetry(transferUt, 2u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            dispatcher.Nodes[0].OverrideBurnVector = new Vec3d(0.2, 0.0, 0.0);
            tlm = MakeMunTelemetry(transferUt + 10.0, 3u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=WarpingToMunPe", SendCommand(instance, "mun_status"));

            // Engage SOI warp in Kerbin SOI
            tlm = MakeMunTelemetry(transferUt + 20.0, 4u);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            int warpCallsBeforeSoi = dispatcher.WarpToTargets.Count;
            int warpCancelsBeforeSoi = dispatcher.WarpCancelCount;

            // Enter Mun SOI with Pe = -192,298 m (impact trajectory!)
            Vec3d rMun = new Vec3d(755_475.0, 0.0, 0.0);
            Vec3d vMun = new Vec3d(-420.0, 60.0, 0.0);
            tlm = MakeMunTelemetry(26_790.0, 5u, bodyId: 2);
            tlm.AltitudeAsl = 555_475.0;
            tlm.PosEci = rMun;
            tlm.VelEci = vMun;
            tlm.Periapsis = -192_298.0;
            tlm.TimeToPe = 1_900.0;
            tlm.Eccentricity = 1.4;
            tlm.AttitudeEci = Quatd.Identity;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            // Must NOT warp into the ground, must cancel warp, create no node, and enter CorrectingMunPe
            Assert.Equal(warpCallsBeforeSoi, dispatcher.WarpToTargets.Count);
            Assert.Equal(warpCancelsBeforeSoi + 1, dispatcher.WarpCancelCount);
            Assert.Single(dispatcher.Nodes); // Only the removed TMI node
            Assert.True(dispatcher.Nodes[0].Removed);
            Assert.Contains("phase=CorrectingMunPe", SendCommand(instance, "mun_status"));
            Assert.Contains("warp=false", SendCommand(instance, "mun_status"));

            // Tick in CorrectingMunPe (unaligned) -> transverse steering + PE_FIX VecDraw + zero throttle
            tlm.Ut = 26_791.0;
            tlm.TickCount = 6u;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0);
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains(dispatcher.VecDraws, vd => !vd.Destroyed && vd.Label == "PE_FIX" && vd.Rgba == 0x00CC_FFFFu);

            // Verify nose direction x (+X rotated by CookedTargetEci) has r x dir aligned with +h = r x v
            Quatd q = cmd.CookedTargetEci;
            Vec3d cmdDir = new Vec3d(
                1.0 - 2.0 * (q.Y * q.Y + q.Z * q.Z),
                2.0 * (q.X * q.Y + q.W * q.Z),
                2.0 * (q.X * q.Z - q.W * q.Y));
            double rCrossDirZ = rMun.X * cmdDir.Y - rMun.Y * cmdDir.X;
            double hZ = rMun.X * vMun.Y - rMun.Y * vMun.X;
            Assert.True(rCrossDirZ > 0.0 && hZ > 0.0, $"Expected +h alignment, got rCrossDirZ={rCrossDirZ}, hZ={hZ}");

            // Aligned -> conservative proportional throttle [0.05, 0.5]
            tlm.Ut = 26_792.0;
            tlm.TickCount = 7u;
            tlm.AttitudeEci = cmd.CookedTargetEci;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.InRange(cmd.Throttle, 0.05f, 0.5f);

            // Emergency low altitude (< 25 km) even unaligned -> full throttle 1.0
            tlm.Ut = 26_793.0;
            tlm.TickCount = 8u;
            tlm.AltitudeAsl = 20_000.0;
            tlm.AttitudeEci = Quatd.Identity;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(1.0f, cmd.Throttle);

            // Reach target_pe (40 km) -> cuts throttle, destroys PE_FIX, sets 1.0s settle, returns to WarpingToMunPe
            tlm.Ut = 26_800.0;
            tlm.TickCount = 9u;
            tlm.AltitudeAsl = 540_000.0;
            tlm.Periapsis = 40_000.0;
            tlm.TimeToPe = 1_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=WarpingToMunPe", SendCommand(instance, "mun_status"));
            Assert.All(dispatcher.VecDraws.FindAll(vd => vd.Label == "PE_FIX"), vd => Assert.True(vd.Destroyed));

            // Inside 1.0s settle window -> creates capture node, does NOT engage warp_to yet
            tlm.Ut = 26_800.5;
            tlm.TickCount = 10u;
            tlm.TimeToPe = 999.5;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(2, dispatcher.Nodes.Count);
            Assert.False(dispatcher.Nodes[1].Removed);
            Assert.Equal(warpCallsBeforeSoi, dispatcher.WarpToTargets.Count);

            // Past 1.0s settle window -> engages warp_to to safe Mun Pe
            tlm.Ut = 26_801.5;
            tlm.TickCount = 11u;
            tlm.TimeToPe = 998.5;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(warpCallsBeforeSoi + 1, dispatcher.WarpToTargets.Count);

            // Complete capture burn
            double captureUt = ExtractMetricDouble(SendCommand(instance, "mun_status"), "capture_ut");
            tlm.Ut = captureUt - 15.0;
            tlm.TickCount = 12u;
            tlm.TimeToPe = 15.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=AligningCapture", SendCommand(instance, "mun_status"));

            tlm.Ut = captureUt - 1.0;
            tlm.TickCount = 13u;
            tlm.TimeToPe = 1.0;
            tlm.AttitudeEci = new Quatd(0.0, 0.0, 1.0, 0.0);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains("phase=BurningCapture", SendCommand(instance, "mun_status"));

            dispatcher.Nodes[1].OverrideBurnVector = new Vec3d(-0.2, 0.0, 0.0);
            tlm.Ut = captureUt + 2.0;
            tlm.TickCount = 14u;
            tlm.Eccentricity = 0.02;
            tlm.Periapsis = 40_000.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.0f, cmd.Throttle);
            Assert.Contains("phase=Complete", SendCommand(instance, "mun_status"));
            Assert.Equal(0, dispatcher.Handles.Count);
        }

        private sealed class M6FsIpcDispatcher : IKwasmHostDispatcher
        {
            private const uint FsVolFlash = 0u;
            private const uint FsVolArchive = 1u;
            private const int MaxPathBytes = 1024;

            private static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(
                encoderShouldEmitUTF8Identifier: false,
                throwOnInvalidBytes: true);

            private readonly byte[] _pathScratch = new byte[MaxPathBytes];
            private readonly byte[] _tagScratch = new byte[IpcRouter.MaxTagBytes];
            private readonly byte[] _ipcSenderScratch = new byte[IpcRouter.MaxTagBytes];
            private readonly byte[] _ipcDataScratch = new byte[IpcRouter.DefaultMaxPayloadBytes];
            private readonly byte[] _u32Scratch = new byte[4];

            public FlashVolume Flash { get; }
            public FlashVolume? Archive { get; }
            public IpcRouter Router { get; }
            public ulong CoreId { get; }
            public Guid VesselId { get; set; }
            public Func<Guid, Guid, bool>? CanReachVessel { get; set; }
            public RecordingDispatcher BaseLog { get; } = new RecordingDispatcher();

            public M6FsIpcDispatcher(
                FlashVolume flash,
                IpcRouter router,
                ulong coreId,
                Guid vesselId,
                Func<Guid, Guid, bool>? canReachVessel = null,
                FlashVolume? archive = null)
            {
                Flash = flash ?? throw new ArgumentNullException(nameof(flash));
                Router = router ?? throw new ArgumentNullException(nameof(router));
                CoreId = coreId;
                VesselId = vesselId;
                CanReachVessel = canReachVessel;
                Archive = archive;
            }

            public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (memory == null)
                {
                    return (long)AbiError.InvalidArg;
                }

                switch (importId)
                {
                    case KwasmImportId.HostLog:
                    case KwasmImportId.HostSetStatus:
                    case KwasmImportId.HostHudText:
                        return BaseLog.Dispatch(importId, memory, ref args);

                    case KwasmImportId.HostFsRead:
                        return HandleFsRead(memory, ref args);

                    case KwasmImportId.HostFsWrite:
                        return HandleFsWrite(memory, ref args);

                    case KwasmImportId.HostFsDelete:
                        return HandleFsDelete(memory, ref args);

                    case KwasmImportId.HostFsList:
                        return HandleFsList(memory, ref args);

                    case KwasmImportId.HostIpcSend:
                        return HandleIpcSend(memory, ref args);

                    case KwasmImportId.HostIpcRecv:
                        return HandleIpcRecv(memory, ref args);

                    default:
                        return (long)AbiError.Unsupported;
                }
            }

            private long HandleFsRead(IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (args.Count < 5)
                {
                    return (long)AbiError.InvalidArg;
                }

                uint vol = args.GetU32(0);
                uint pathPtr = args.GetU32(1);
                uint pathLen = args.GetU32(2);
                uint outPtr = args.GetU32(3);
                uint outCap = args.GetU32(4);

                if ((outCap > 0u && outPtr == 0u) || (ulong)outPtr + outCap > uint.MaxValue)
                {
                    return (long)AbiError.InvalidArg;
                }

                AbiError volErr = ResolveVolume(vol, out FlashVolume? volume);
                if (volErr != AbiError.Ok || volume == null)
                {
                    return (long)volErr;
                }

                AbiError pathErr = ReadUtf8(memory, pathPtr, pathLen, _pathScratch, allowEmpty: false, out string rawPath);
                if (pathErr != AbiError.Ok)
                {
                    return (long)pathErr;
                }

                AbiError readErr = volume.Read(rawPath, out byte[] data);
                if (readErr != AbiError.Ok)
                {
                    return (long)readErr;
                }

                if ((uint)data.Length > outCap)
                {
                    return (long)AbiError.BufferTooSmall;
                }

                if (data.Length > 0)
                {
                    AbiError writeErr = memory.Write(outPtr, data, 0, data.Length);
                    if (writeErr != AbiError.Ok)
                    {
                        return (long)writeErr;
                    }
                }

                return data.Length;
            }

            private long HandleFsWrite(IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (args.Count < 5)
                {
                    return (long)AbiError.InvalidArg;
                }

                uint vol = args.GetU32(0);
                uint pathPtr = args.GetU32(1);
                uint pathLen = args.GetU32(2);
                uint dataPtr = args.GetU32(3);
                uint dataLen = args.GetU32(4);

                if ((dataLen > 0u && dataPtr == 0u) || (ulong)dataPtr + dataLen > uint.MaxValue)
                {
                    return (long)AbiError.InvalidArg;
                }

                AbiError volErr = ResolveVolume(vol, out FlashVolume? volume);
                if (volErr != AbiError.Ok || volume == null)
                {
                    return (long)volErr;
                }

                AbiError pathErr = ReadUtf8(memory, pathPtr, pathLen, _pathScratch, allowEmpty: false, out string rawPath);
                if (pathErr != AbiError.Ok)
                {
                    return (long)pathErr;
                }

                if (!FlashVolume.TryNormalizePath(rawPath, out _))
                {
                    return (long)AbiError.InvalidArg;
                }

                if (dataLen > (uint)volume.QuotaBytes)
                {
                    return (long)AbiError.StorageFull;
                }

                byte[] payload;
                if (dataLen == 0u)
                {
                    payload = Array.Empty<byte>();
                }
                else
                {
                    payload = new byte[dataLen];
                    AbiError readErr = memory.Read(dataPtr, payload, 0, (int)dataLen);
                    if (readErr != AbiError.Ok)
                    {
                        return (long)readErr;
                    }
                }

                return (long)volume.Write(rawPath, payload);
            }

            private long HandleFsDelete(IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (args.Count < 3)
                {
                    return (long)AbiError.InvalidArg;
                }

                uint vol = args.GetU32(0);
                uint pathPtr = args.GetU32(1);
                uint pathLen = args.GetU32(2);

                AbiError volErr = ResolveVolume(vol, out FlashVolume? volume);
                if (volErr != AbiError.Ok || volume == null)
                {
                    return (long)volErr;
                }

                AbiError pathErr = ReadUtf8(memory, pathPtr, pathLen, _pathScratch, allowEmpty: false, out string rawPath);
                if (pathErr != AbiError.Ok)
                {
                    return (long)pathErr;
                }

                return (long)volume.Delete(rawPath);
            }

            private long HandleFsList(IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (args.Count < 3)
                {
                    return (long)AbiError.InvalidArg;
                }

                uint vol = args.GetU32(0);
                uint outJsonPtr = args.GetU32(1);
                uint outCap = args.GetU32(2);

                if ((outCap > 0u && outJsonPtr == 0u) || (ulong)outJsonPtr + outCap > uint.MaxValue)
                {
                    return (long)AbiError.InvalidArg;
                }

                AbiError volErr = ResolveVolume(vol, out FlashVolume? volume);
                if (volErr != AbiError.Ok || volume == null)
                {
                    return (long)volErr;
                }

                byte[] jsonBytes = Encoding.UTF8.GetBytes(volume.ListJson());
                if ((uint)jsonBytes.Length > outCap)
                {
                    return (long)AbiError.BufferTooSmall;
                }

                if (jsonBytes.Length > 0)
                {
                    AbiError writeErr = memory.Write(outJsonPtr, jsonBytes, 0, jsonBytes.Length);
                    if (writeErr != AbiError.Ok)
                    {
                        return (long)writeErr;
                    }
                }

                return jsonBytes.Length;
            }

            private long HandleIpcSend(IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (args.Count < 5)
                {
                    return (long)AbiError.InvalidArg;
                }

                uint targetTagPtr = args.GetU32(0);
                uint targetTagLen = args.GetU32(1);
                uint channel = args.GetU32(2);
                uint dataPtr = args.GetU32(3);
                uint dataLen = args.GetU32(4);

                if ((dataLen > 0u && dataPtr == 0u) || (ulong)dataPtr + dataLen > uint.MaxValue)
                {
                    return (long)AbiError.InvalidArg;
                }

                AbiError tagErr = ReadUtf8(memory, targetTagPtr, targetTagLen, _tagScratch, allowEmpty: true, out string targetTag);
                if (tagErr != AbiError.Ok)
                {
                    return (long)tagErr;
                }

                if (dataLen > (uint)IpcRouter.DefaultMaxPayloadBytes)
                {
                    return (long)AbiError.InvalidArg;
                }

                byte[] payload;
                if (dataLen == 0u)
                {
                    payload = Array.Empty<byte>();
                }
                else
                {
                    payload = new byte[dataLen];
                    AbiError readErr = memory.Read(dataPtr, payload, 0, (int)dataLen);
                    if (readErr != AbiError.Ok)
                    {
                        return (long)readErr;
                    }
                }

                return (long)Router.Send(CoreId, targetTag, channel, payload, CanReachVessel);
            }

            private long HandleIpcRecv(IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (args.Count < 6)
                {
                    return (long)AbiError.InvalidArg;
                }

                uint outSenderPtr = args.GetU32(0);
                uint outSenderCap = args.GetU32(1);
                uint outSenderLenPtr = args.GetU32(2);
                uint outChannelPtr = args.GetU32(3);
                uint outDataPtr = args.GetU32(4);
                uint outDataCap = args.GetU32(5);

                if (outSenderLenPtr == 0u || outChannelPtr == 0u)
                {
                    return (long)AbiError.InvalidArg;
                }

                if ((outSenderCap > 0u && outSenderPtr == 0u) || (outDataCap > 0u && outDataPtr == 0u))
                {
                    return (long)AbiError.InvalidArg;
                }

                if ((ulong)outSenderPtr + outSenderCap > uint.MaxValue ||
                    (ulong)outSenderLenPtr + 4UL > uint.MaxValue ||
                    (ulong)outChannelPtr + 4UL > uint.MaxValue ||
                    (ulong)outDataPtr + outDataCap > uint.MaxValue)
                {
                    return (long)AbiError.InvalidArg;
                }

                if (memory.Read(outSenderLenPtr, _u32Scratch, 0, 4) != AbiError.Ok ||
                    memory.Read(outChannelPtr, _u32Scratch, 0, 4) != AbiError.Ok)
                {
                    return (long)AbiError.InvalidArg;
                }

                if (outSenderCap > 0u && memory.Read(outSenderPtr, _u32Scratch, 0, 1) != AbiError.Ok)
                {
                    return (long)AbiError.InvalidArg;
                }

                if (outDataCap > 0u && memory.Read(outDataPtr, _u32Scratch, 0, 1) != AbiError.Ok)
                {
                    return (long)AbiError.InvalidArg;
                }

                int effectiveSenderCap = (int)Math.Min(outSenderCap, (uint)IpcRouter.MaxTagBytes);
                int effectiveDataCap = (int)Math.Min(outDataCap, (uint)IpcRouter.DefaultMaxPayloadBytes);

                int rc = Router.ReceiveInto(
                    CoreId,
                    _ipcSenderScratch,
                    0,
                    effectiveSenderCap,
                    out int senderLen,
                    out uint channel,
                    _ipcDataScratch,
                    0,
                    effectiveDataCap);

                if (rc < 0)
                {
                    return rc;
                }

                if (senderLen > 0)
                {
                    AbiError errSender = memory.Write(outSenderPtr, _ipcSenderScratch, 0, senderLen);
                    if (errSender != AbiError.Ok)
                    {
                        return (long)errSender;
                    }
                }

                if (rc > 0)
                {
                    AbiError errData = memory.Write(outDataPtr, _ipcDataScratch, 0, rc);
                    if (errData != AbiError.Ok)
                    {
                        return (long)errData;
                    }
                }

                AbiError errSenderLen = WriteU32(memory, outSenderLenPtr, unchecked((uint)senderLen));
                if (errSenderLen != AbiError.Ok)
                {
                    return (long)errSenderLen;
                }

                AbiError errChannel = WriteU32(memory, outChannelPtr, channel);
                if (errChannel != AbiError.Ok)
                {
                    return (long)errChannel;
                }

                return rc;
            }

            private AbiError ResolveVolume(uint vol, out FlashVolume? volume)
            {
                if (vol == FsVolFlash)
                {
                    volume = Flash;
                    return AbiError.Ok;
                }

                if (vol == FsVolArchive)
                {
                    volume = Archive;
                    return Archive != null ? AbiError.Ok : AbiError.Unsupported;
                }

                volume = null;
                return AbiError.InvalidArg;
            }

            private static AbiError ReadUtf8(
                IKwasmCallerMemory memory,
                uint ptr,
                uint len,
                byte[] scratch,
                bool allowEmpty,
                out string result)
            {
                if (len == 0u)
                {
                    result = string.Empty;
                    return allowEmpty ? AbiError.Ok : AbiError.InvalidArg;
                }

                if (ptr == 0u || len > (uint)scratch.Length || (ulong)ptr + len > uint.MaxValue)
                {
                    result = string.Empty;
                    return AbiError.InvalidArg;
                }

                AbiError readErr = memory.Read(ptr, scratch, 0, (int)len);
                if (readErr != AbiError.Ok)
                {
                    result = string.Empty;
                    return readErr;
                }

                try
                {
                    result = Utf8Strict.GetString(scratch, 0, (int)len);
                    return AbiError.Ok;
                }
                catch (DecoderFallbackException)
                {
                    result = string.Empty;
                    return AbiError.InvalidArg;
                }
            }

            private AbiError WriteU32(IKwasmCallerMemory memory, uint guestPtr, uint value)
            {
                _u32Scratch[0] = (byte)value;
                _u32Scratch[1] = (byte)(value >> 8);
                _u32Scratch[2] = (byte)(value >> 16);
                _u32Scratch[3] = (byte)(value >> 24);
                return memory.Write(guestPtr, _u32Scratch, 0, 4);
            }
        }

        private static TelemetryFrame MakeM6FlightTelemetry(double ut, double altitudeAsl, uint tickCount)
        {
            TelemetryFrame tlm = MakeTelemetry(altitudeAsl, Situation.Flying, tickCount);
            tlm.Ut = ut;
            tlm.Met = ut;
            tlm.PosEci = new Vec3d(600_000.0 + altitudeAsl, 0.0, 0.0);
            tlm.VelEci = new Vec3d(0.0, 575.0, 0.0);
            tlm.VelSrf = new Vec3d(0.0, 400.0, 0.0);
            tlm.MaxThrust = 100_000.0;
            tlm.CurrentThrust = 90_000.0;
            return tlm;
        }

        [Fact]
        public void M6DualCpu_AutoStagerIpcHandoffFlashPersistenceAndSaveRestore()
        {
            byte[] upperWasm = TestFixtures.LoadWasm("upper_m6.wasm");
            byte[] boosterWasm = TestFixtures.LoadWasm("booster_m6.wasm");
            Assert.True(upperWasm.Length < 512 * 1024, $"upper_m6.wasm exceeded 512 KiB: {upperWasm.Length} B");
            Assert.True(boosterWasm.Length < 512 * 1024, $"booster_m6.wasm exceeded 512 KiB: {boosterWasm.Length} B");

            using var engine = TestFixtures.CreateEngine();
            using var upperModule = engine.CompileModule(upperWasm);
            using var boosterModule = engine.CompileModule(boosterWasm);

            Guid upperVesselId = Guid.NewGuid();
            Guid boosterVesselId = Guid.NewGuid();
            var router = new IpcRouter();
            router.RegisterCore(101UL, upperVesselId, "upper", enabled: true);
            router.RegisterCore(202UL, upperVesselId, "booster", enabled: true);

            var upperFlash = new FlashVolume();
            var boosterFlash = new FlashVolume();
            var upperDispatcher = new M6FsIpcDispatcher(upperFlash, router, 101UL, upperVesselId, (_, _) => true);
            var boosterDispatcher = new M6FsIpcDispatcher(boosterFlash, router, 202UL, upperVesselId, (_, _) => true);

            using var upper = engine.Instantiate(upperModule, upperDispatcher);
            using var booster = engine.Instantiate(boosterModule, boosterDispatcher);

            Assert.Equal(KwasmStatus.Ok, upper.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(KwasmStatus.Ok, booster.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            Assert.Equal(AbiError.Ok, upperFlash.Read("upper_log.txt", out byte[] upperBootBytes));
            Assert.Equal("UPPER_BOOT\n", Encoding.UTF8.GetString(upperBootBytes));
            Assert.Equal(AbiError.Ok, boosterFlash.Read("booster_log.txt", out byte[] boosterBootBytes));
            Assert.Equal("BOOSTER_BOOT\n", Encoding.UTF8.GetString(boosterBootBytes));

            using (JsonDocument statusDoc = JsonDocument.Parse(SendCommand(upper, "upper_status")))
            {
                Assert.Equal("Ascent", statusDoc.RootElement.GetProperty("phase").GetString());
                Assert.Equal(2, statusDoc.RootElement.GetProperty("active_tasks").GetInt32());
                Assert.True(statusDoc.RootElement.GetProperty("flash_logged").GetBoolean());
            }

            // Nominal flight tick above 500 m, then 0.3 s flameout flicker + 0.1 s clear resets wait_for_duration.
            uint upperTick = 0u;
            TelemetryFrame tlm = MakeM6FlightTelemetry(10.0, 12_000.0, upperTick++);
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, upper.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);

            tlm = MakeM6FlightTelemetry(10.2, 12_200.0, upperTick++);
            tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
            tlm.CurrentThrust = 0.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, upper.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);

            tlm = MakeM6FlightTelemetry(10.5, 12_500.0, upperTick++);
            tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
            tlm.CurrentThrust = 0.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, upper.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);

            tlm = MakeM6FlightTelemetry(10.6, 12_600.0, upperTick++);
            tlm.Flags = 0u;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, upper.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);

            using (JsonDocument preSaveDoc = JsonDocument.Parse(SendCommand(upper, "upper_status")))
            {
                Assert.False(preSaveDoc.RootElement.GetProperty("staged").GetBoolean());
                Assert.Equal("Ascent", preSaveDoc.RootElement.GetProperty("phase").GetString());
                Assert.Equal(2, preSaveDoc.RootElement.GetProperty("active_tasks").GetInt32());
            }

            // Save & restore upper_m6 state + round-trip FlashVolume Base64 into a fresh instance.
            byte[] stateBuf = new byte[KwasmAbiConstants.ScratchSize];
            int savedLen = upper.SaveState(stateBuf, out uint schemaVer, KwasmAbiConstants.EmergencyFuelBudget);
            Assert.True(savedLen > 0, $"SaveState failed with {savedLen}: {upper.LastError}");
            Assert.True(StatePersistence.EncodeStateBase64(stateBuf, savedLen, out string stateB64));
            Assert.True(StatePersistence.TryDecodeStateBase64(stateB64, out byte[] decodedState, out string decodeErr), decodeErr);

            var upperFlash2 = new FlashVolume();
            foreach (KeyValuePair<string, string> entry in upperFlash.ExportBase64())
            {
                Assert.True(upperFlash2.TryImportBase64(entry.Key, entry.Value, out AbiError importErr), $"Flash import failed: {importErr}");
            }

            Assert.Equal(AbiError.Ok, upperFlash2.Read("upper_log.txt", out byte[] restoredFlashBytes));
            Assert.Equal("UPPER_BOOT\n", Encoding.UTF8.GetString(restoredFlashBytes));

            var upper2Dispatcher = new M6FsIpcDispatcher(upperFlash2, router, 101UL, upperVesselId, (_, _) => true);
            using var upper2 = engine.Instantiate(upperModule, upper2Dispatcher);
            Assert.Equal(
                KwasmStatus.Ok,
                upper2.LoadState(decodedState, decodedState.Length, schemaVer, KwasmAbiConstants.EmergencyFuelBudget));

            using (JsonDocument restoredDoc = JsonDocument.Parse(SendCommand(upper2, "upper_status")))
            {
                Assert.Equal("Ascent", restoredDoc.RootElement.GetProperty("phase").GetString());
                Assert.False(restoredDoc.RootElement.GetProperty("staged").GetBoolean());
                Assert.Equal(2, restoredDoc.RootElement.GetProperty("active_tasks").GetInt32());
            }

            // Simulate staging split onto separate booster vessel with CommNet reachability enabled.
            boosterDispatcher.VesselId = boosterVesselId;
            router.UpdateCore(202UL, boosterVesselId, "booster", enabled: true);

            // Hold FLAMEOUT_DETECTED continuously for >= 0.5 s on restored upper2 -> stage + IPC + Flash!
            tlm = MakeM6FlightTelemetry(11.0, 13_000.0, upperTick++);
            tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
            tlm.CurrentThrust = 0.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, upper2.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);

            tlm = MakeM6FlightTelemetry(11.3, 13_300.0, upperTick++);
            tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
            tlm.CurrentThrust = 0.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, upper2.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) == 0);

            tlm = MakeM6FlightTelemetry(11.55, 13_550.0, upperTick++);
            tlm.Flags = (uint)TelemetryFlags.FlameoutDetected;
            tlm.CurrentThrust = 0.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, upper2.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Stage) != 0);

            using (JsonDocument stagedDoc = JsonDocument.Parse(SendCommand(upper2, "upper_status")))
            {
                Assert.Equal("Staged", stagedDoc.RootElement.GetProperty("phase").GetString());
                Assert.True(stagedDoc.RootElement.GetProperty("staged").GetBoolean());
                Assert.True(stagedDoc.RootElement.GetProperty("ipc_sent").GetBoolean());
                Assert.True(stagedDoc.RootElement.GetProperty("flash_logged").GetBoolean());
                Assert.Equal(1, stagedDoc.RootElement.GetProperty("active_tasks").GetInt32());
                Assert.Equal(JsonValueKind.Null, stagedDoc.RootElement.GetProperty("last_error").ValueKind);
            }

            Assert.Equal(AbiError.Ok, upperFlash2.Read("upper_log.txt", out byte[] upperStagedLogBytes));
            string upperStagedLog = Encoding.UTF8.GetString(upperStagedLogBytes);
            Assert.Contains("UPPER_BOOT", upperStagedLog, StringComparison.Ordinal);
            Assert.Contains("STAGE_SEP ut=11.55", upperStagedLog, StringComparison.Ordinal);

            // Tick booster -> receives IPC handoff, logs to Flash, commands ~0.25 throttle + retrograde steering.
            uint boosterTick = 0u;
            TelemetryFrame boosterTlm = MakeM6FlightTelemetry(11.6, 13_550.0, boosterTick++);
            ControlCommand boosterCmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, booster.Tick(ref boosterTlm, ref boosterCmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            Assert.True((boosterCmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0);
            Assert.True((boosterCmd.ModeFlags & (uint)ControlModeFlags.Throttle) != 0);
            Assert.InRange(boosterCmd.Throttle, 0.249f, 0.251f);
            Quatd q = boosterCmd.CookedTargetEci;
            Vec3d noseDir = new Vec3d(
                1.0 - 2.0 * (q.Y * q.Y + q.Z * q.Z),
                2.0 * (q.X * q.Y + q.W * q.Z),
                2.0 * (q.X * q.Z - q.W * q.Y));
            Assert.True(noseDir.Y < -0.99, $"Expected surface retrograde (-Y), got ({noseDir.X}, {noseDir.Y}, {noseDir.Z})");

            using (JsonDocument boosterActiveDoc = JsonDocument.Parse(SendCommand(booster, "booster_status")))
            {
                Assert.Equal("Active", boosterActiveDoc.RootElement.GetProperty("phase").GetString());
                Assert.True(boosterActiveDoc.RootElement.GetProperty("handoff_received").GetBoolean());
                Assert.Equal("upper", boosterActiveDoc.RootElement.GetProperty("handoff_sender").GetString());
                Assert.Equal(1u, boosterActiveDoc.RootElement.GetProperty("handoff_channel").GetUInt32());
                Assert.True(boosterActiveDoc.RootElement.GetProperty("flash_logged").GetBoolean());
                Assert.Equal(JsonValueKind.Null, boosterActiveDoc.RootElement.GetProperty("last_error").ValueKind);
            }

            Assert.Equal(AbiError.Ok, boosterFlash.Read("booster_log.txt", out byte[] boosterLogBytes));
            string boosterLog = Encoding.UTF8.GetString(boosterLogBytes);
            Assert.Contains("BOOSTER_BOOT", boosterLog, StringComparison.Ordinal);
            Assert.Contains("HANDOFF", boosterLog, StringComparison.Ordinal);
            Assert.Contains("sender=upper ch=1", boosterLog, StringComparison.Ordinal);

            // Advance booster UT by >= 3.0 s -> BurnComplete with throttle == 0.0 and retrograde hold active.
            boosterTlm = MakeM6FlightTelemetry(14.6, 12_000.0, boosterTick++);
            boosterCmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, booster.Tick(ref boosterTlm, ref boosterCmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            Assert.Equal(0.0f, boosterCmd.Throttle);
            Assert.True((boosterCmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0);
            using (JsonDocument boosterDoneDoc = JsonDocument.Parse(SendCommand(booster, "booster_status")))
            {
                Assert.Equal("BurnComplete", boosterDoneDoc.RootElement.GetProperty("phase").GetString());
            }
        }

        [Fact]
        public void M6Upper_TumbleWatchdogAbortsAfterSustainedTumble()
        {
            byte[] upperWasm = TestFixtures.LoadWasm("upper_m6.wasm");
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(upperWasm);

            Guid vesselId = Guid.NewGuid();
            var router = new IpcRouter();
            router.RegisterCore(101UL, vesselId, "upper", enabled: true);

            var flash = new FlashVolume();
            var dispatcher = new M6FsIpcDispatcher(flash, router, 101UL, vesselId);
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            // Hold excessive SteeringErrorRad (1.0 rad > 35 deg) at 1000 m for 1.5 s, then clear briefly -> must reset.
            uint tick = 0u;
            TelemetryFrame tlm = MakeM6FlightTelemetry(20.0, 1_000.0, tick++);
            tlm.SteeringErrorRad = 1.0;
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Abort) == 0);

            tlm = MakeM6FlightTelemetry(21.5, 1_000.0, tick++);
            tlm.SteeringErrorRad = 1.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Abort) == 0);

            tlm = MakeM6FlightTelemetry(21.6, 1_000.0, tick++);
            tlm.SteeringErrorRad = 0.05;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Abort) == 0);

            using (JsonDocument midDoc = JsonDocument.Parse(SendCommand(instance, "upper_status")))
            {
                Assert.False(midDoc.RootElement.GetProperty("watchdog_tripped").GetBoolean());
                Assert.Equal("Ascent", midDoc.RootElement.GetProperty("phase").GetString());
            }

            // Hold excessive SteeringErrorRad continuously for >= 2.0 s -> WatchdogTriggered + Abort + Flash log.
            tlm = MakeM6FlightTelemetry(22.0, 1_000.0, tick++);
            tlm.SteeringErrorRad = 1.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Abort) == 0);

            tlm = MakeM6FlightTelemetry(23.5, 1_000.0, tick++);
            tlm.SteeringErrorRad = 1.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Abort) == 0);

            tlm = MakeM6FlightTelemetry(24.05, 1_000.0, tick++);
            tlm.SteeringErrorRad = 1.0;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.True((cmd.DiscreteTriggers & (uint)DiscreteTriggers.Abort) != 0);
            Assert.Equal(0.0f, cmd.Throttle);

            using (JsonDocument abortedDoc = JsonDocument.Parse(SendCommand(instance, "upper_status")))
            {
                Assert.True(abortedDoc.RootElement.GetProperty("watchdog_tripped").GetBoolean());
                Assert.Equal("WatchdogTriggered", abortedDoc.RootElement.GetProperty("phase").GetString());
                Assert.Equal(0, abortedDoc.RootElement.GetProperty("active_tasks").GetInt32());
            }

            Assert.Equal(AbiError.Ok, flash.Read("upper_log.txt", out byte[] logBytes));
            string log = Encoding.UTF8.GetString(logBytes);
            Assert.Contains("WATCHDOG_ABORT", log, StringComparison.Ordinal);
        }
    }
}
