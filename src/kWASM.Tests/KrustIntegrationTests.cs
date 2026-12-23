using System;
using System.Collections.Generic;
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
    }
}
