using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using kWASM.Abi;
using kWASM.Abstractions;
using Xunit;

namespace kWASM.Tests
{
    [Collection("KwasmRuntime")]
    public sealed class StarterFixturesTests
    {
        private sealed class RecordingDispatcher : IKwasmHostDispatcher
        {
            public List<(uint Level, string Message)> Logs { get; } = new List<(uint, string)>();
            public List<string> StatusUpdates { get; } = new List<string>();
            public string LastStatus => StatusUpdates.Count > 0 ? StatusUpdates[StatusUpdates.Count - 1] : string.Empty;

            public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (importId == KwasmImportId.HostLog)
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

                if (importId == KwasmImportId.HostSetStatus)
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

                return (long)AbiError.Unsupported;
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
            byte[] respBuf = new byte[256];
            int respLen = instance.OnCommand(
                cmdBytes,
                cmdBytes.Length,
                respBuf,
                KwasmAbiConstants.DefaultFuelBudget,
                out _);
            Assert.True(respLen >= 0, $"OnCommand('{command}') failed with {respLen}: {instance.LastError}");
            return Encoding.UTF8.GetString(respBuf, 0, respLen);
        }

        [Fact]
        public void TelemetryHelloLogsStatusCommandsManifestAbortAndStateRoundTrip()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("telemetry_hello.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains(dispatcher.Logs, entry => entry.Message == "telemetry_hello initialized");
            Assert.Equal("HELLO: waiting", dispatcher.LastStatus);

            // Manifest is valid JSON array containing ping and status.
            byte[] manifestBuf = new byte[1024];
            int manifestLen = instance.GetCommandManifest(manifestBuf, KwasmAbiConstants.DefaultFuelBudget);
            Assert.True(manifestLen > 0);
            string manifestJson = Encoding.UTF8.GetString(manifestBuf, 0, manifestLen);
            using (JsonDocument doc = JsonDocument.Parse(manifestJson))
            {
                Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
                var names = new List<string>();
                foreach (JsonElement elem in doc.RootElement.EnumerateArray())
                {
                    names.Add(elem.GetProperty("name").GetString()!);
                }
                Assert.Contains("ping", names);
                Assert.Contains("info", names);
                Assert.DoesNotContain("status", names);
            }

            // Tick 1 emits immediate telemetry log and status.
            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.AltitudeAsl = 72.8;
            tlm.VelSrf = new Vec3d(3.0, 4.0, 0.0); // speed = 5 m/s
            tlm.Situation = (uint)Situation.Prelaunch;
            tlm.CurrentStage = 2;

            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Contains(dispatcher.Logs, entry => entry.Message == "t=1 alt=72m vel=5m/s sit=PRELAUNCH stg=2");
            Assert.Equal("T1 ALT 72m V 5m/s PINGS 0", dispatcher.LastStatus);

            // Ticks 2..49 do not emit telemetry log lines; tick 50 does.
            int logsBefore = dispatcher.Logs.Count;
            for (int i = 2; i <= 49; i++)
            {
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            }
            Assert.Equal(logsBefore, dispatcher.Logs.Count);

            tlm.AltitudeAsl = 1250.2;
            tlm.VelSrf = new Vec3d(0.0, 60.0, 80.0); // speed = 100 m/s
            tlm.Situation = (uint)Situation.Flying;
            tlm.CurrentStage = 1;
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(logsBefore + 1, dispatcher.Logs.Count);
            Assert.Equal("t=50 alt=1250m vel=100m/s sit=FLYING stg=1", dispatcher.Logs[dispatcher.Logs.Count - 1].Message);
            Assert.Equal("T50 ALT 1250m V 100m/s PINGS 0", dispatcher.LastStatus);

            // Commands: ping increments count, info returns summary with fuel, unknown reports clearly.
            Assert.Equal("pong (count=1)", SendCommand(instance, "ping"));
            Assert.Equal("pong (count=2)", SendCommand(instance, "PING"));

            // Too-small response buffer returns ERR_BUFFER_TOO_SMALL without mutating ping_count or status.
            byte[] pingCmdBytes = Encoding.UTF8.GetBytes("ping");
            string statusBeforeFailedPing = dispatcher.LastStatus;
            Assert.Equal(
                (int)KwasmStatus.ErrBufferTooSmall,
                instance.OnCommand(pingCmdBytes, pingCmdBytes.Length, new byte[2], KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(statusBeforeFailedPing, dispatcher.LastStatus);

            string infoReply = SendCommand(instance, "info");
            Assert.Contains("t=50", infoReply);
            Assert.Contains("alt=1250m", infoReply);
            Assert.Contains("vel=100m/s", infoReply);
            Assert.Contains("sit=FLYING", infoReply);
            Assert.Contains("stg=1", infoReply);
            Assert.Contains("pings=2", infoReply);
            Assert.Contains("fuel=", infoReply);
            Assert.StartsWith("unknown command:", SendCommand(instance, "bogus"));

            // Long multi-byte UTF-8 unknown command truncates cleanly on a valid char boundary.
            string longUtf8Cmd = new string('\u00E9', 200);
            string utf8Reply = SendCommand(instance, longUtf8Cmd);
            Assert.StartsWith("unknown command: ", utf8Reply);
            Assert.DoesNotContain('\uFFFD', utf8Reply);

            // OnAbort returns 0 (host stock fallback).
            byte[] abortReason = Encoding.UTF8.GetBytes("test abort");
            Assert.Equal(
                KwasmAbiConstants.AbortUnhandled,
                instance.OnAbort(abortReason, abortReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));

            // SaveState -> LoadState into a fresh instance preserves tick count, ping count, and last telemetry fields.
            byte[] stateBuf = new byte[64];
            int stateLen = instance.SaveState(stateBuf, out uint schemaVer, KwasmAbiConstants.DefaultFuelBudget);
            Assert.Equal(32, stateLen);
            Assert.Equal(2u, schemaVer);

            var restoredDispatcher = new RecordingDispatcher();
            using var restored = engine.Instantiate(module, restoredDispatcher);
            Assert.Equal(KwasmStatus.ErrInvalidArg, restored.LoadState(stateBuf, stateLen, 1u, KwasmAbiConstants.DefaultFuelBudget));
            Assert.Equal(KwasmStatus.Ok, restored.LoadState(stateBuf, stateLen, schemaVer, KwasmAbiConstants.DefaultFuelBudget));
            Assert.Equal("pong (count=3)", SendCommand(restored, "ping"));
            string restoredInfo = SendCommand(restored, "info");
            Assert.Contains("t=50", restoredInfo);
            Assert.Contains("alt=1250m", restoredInfo);
            Assert.Contains("vel=100m/s", restoredInfo);
            Assert.Contains("sit=FLYING", restoredInfo);
            Assert.Contains("stg=1", restoredInfo);
            Assert.Contains("pings=3", restoredInfo);
        }

        [Fact]
        public void LaunchpadSignTestCyclesAllAxesRcsThrottleStopAndManifest()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("launchpad_sign_test.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal("SIGN TEST: idle", dispatcher.LastStatus);

            // Manifest is valid JSON array containing all expected commands.
            byte[] manifestBuf = new byte[1024];
            int manifestLen = instance.GetCommandManifest(manifestBuf, KwasmAbiConstants.DefaultFuelBudget);
            Assert.True(manifestLen > 0);
            using (JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(manifestBuf, 0, manifestLen)))
            {
                Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
                var names = new List<string>();
                foreach (JsonElement elem in doc.RootElement.EnumerateArray())
                {
                    names.Add(elem.GetProperty("name").GetString()!);
                }
                Assert.Contains("test pitch", names);
                Assert.Contains("test yaw", names);
                Assert.Contains("test roll", names);
                Assert.Contains("test rcs", names);
                Assert.Contains("test throttle", names);
                Assert.Contains("stop", names);
            }

            VerifyAttitudeAxis(instance, "TEST PITCH", c => c.Pitch);
            VerifyAttitudeAxis(instance, "test yaw", c => c.Yaw);
            VerifyAttitudeAxis(instance, "Test Roll", c => c.Roll);

            // RCS cycle: +X (50), 0 (25), -X (50), 0 (25), +Y (50), 0 (25), -Y (50), 0 (25), +Z (50), 0 (25), -Z (50), done.
            SendCommand(instance, "test rcs");
            TelemetryFrame tlm = TelemetryFrame.Create();
            ControlCommand cmd = ControlCommand.Create();

            (float X, float Y, float Z, int Ticks)[] rcsPhases =
            {
                ( 1f,  0f,  0f, 50), (0f, 0f, 0f, 25),
                (-1f,  0f,  0f, 50), (0f, 0f, 0f, 25),
                ( 0f,  1f,  0f, 50), (0f, 0f, 0f, 25),
                ( 0f, -1f,  0f, 50), (0f, 0f, 0f, 25),
                ( 0f,  0f,  1f, 50), (0f, 0f, 0f, 25),
                ( 0f,  0f, -1f, 50),
            };
            foreach (var phase in rcsPhases)
            {
                for (int i = 0; i < phase.Ticks; i++)
                {
                    cmd = ControlCommand.Create();
                    Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                    Assert.Equal((uint)ControlModeFlags.Translation, cmd.ModeFlags);
                    Assert.Equal((uint)ToggleMask.Rcs, cmd.ToggleMask);
                    Assert.Equal((uint)ToggleMask.Rcs, cmd.ToggleValues);
                    Assert.Equal(phase.X, cmd.TranslateX);
                    Assert.Equal(phase.Y, cmd.TranslateY);
                    Assert.Equal(phase.Z, cmd.TranslateZ);
                }
            }
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0u, cmd.ModeFlags);
            Assert.Equal("SIGN TEST: idle", dispatcher.LastStatus);

            Assert.Contains(dispatcher.Logs, entry => entry.Message == "RCS +X FORE");
            Assert.Contains(dispatcher.Logs, entry => entry.Message == "RCS +Y STBD");
            Assert.Contains(dispatcher.Logs, entry => entry.Message == "RCS +Z DOWN");

            // Throttle cycle: 0.25 (100 ticks), 0.0 (25 ticks), done.
            SendCommand(instance, "test throttle");
            for (int i = 0; i < 100; i++)
            {
                cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                Assert.Equal((uint)ControlModeFlags.Throttle, cmd.ModeFlags);
                Assert.Equal(0.25f, cmd.Throttle);
            }
            for (int i = 0; i < 25; i++)
            {
                cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                Assert.Equal((uint)ControlModeFlags.Throttle, cmd.ModeFlags);
                Assert.Equal(0.0f, cmd.Throttle);
            }
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0u, cmd.ModeFlags);

            // Too-small response buffer must NOT start a test or cancel an active test.
            byte[] pitchCmdBytes = Encoding.UTF8.GetBytes("test pitch");
            Assert.Equal(
                (int)KwasmStatus.ErrBufferTooSmall,
                instance.OnCommand(pitchCmdBytes, pitchCmdBytes.Length, new byte[2], KwasmAbiConstants.DefaultFuelBudget, out _));
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            TestFixtures.AssertCommandZeroed(in cmd);

            // Stop cancels active test immediately and clears controls.
            SendCommand(instance, "test pitch");
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.5f, cmd.Pitch);

            byte[] stopCmdBytes = Encoding.UTF8.GetBytes("stop");
            string statusBeforeFailedStop = dispatcher.LastStatus;
            Assert.Equal(
                (int)KwasmStatus.ErrBufferTooSmall,
                instance.OnCommand(stopCmdBytes, stopCmdBytes.Length, new byte[2], KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(statusBeforeFailedStop, dispatcher.LastStatus);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.5f, cmd.Pitch);

            Assert.Equal("stopped", SendCommand(instance, "stop"));
            Assert.Equal("SIGN TEST: idle", dispatcher.LastStatus);
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            TestFixtures.AssertCommandZeroed(in cmd);

            // OnAbort returns 0 (host fallback).
            byte[] abortReason = Encoding.UTF8.GetBytes("pad abort");
            Assert.Equal(
                KwasmAbiConstants.AbortUnhandled,
                instance.OnAbort(abortReason, abortReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));
        }

        private static void VerifyAttitudeAxis(
            IKwasmInstance instance,
            string command,
            Func<ControlCommand, float> selector)
        {
            const uint expectedFlags = (uint)(ControlModeFlags.OverrideSas | ControlModeFlags.RawAttitude);
            TelemetryFrame tlm = TelemetryFrame.Create();

            SendCommand(instance, command);
            for (int i = 0; i < 75; i++)
            {
                ControlCommand cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                Assert.Equal(expectedFlags, cmd.ModeFlags);
                Assert.Equal(0.5f, selector(cmd));
            }
            for (int i = 0; i < 25; i++)
            {
                ControlCommand cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                Assert.Equal(expectedFlags, cmd.ModeFlags);
                Assert.Equal(0.0f, selector(cmd));
            }
            for (int i = 0; i < 75; i++)
            {
                ControlCommand cmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
                Assert.Equal(expectedFlags, cmd.ModeFlags);
                Assert.Equal(-0.5f, selector(cmd));
            }

            // Completion tick clears controls.
            ControlCommand doneCmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref doneCmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0u, doneCmd.ModeFlags);
            Assert.Equal(0.0f, selector(doneCmd));
        }

        [Fact]
        public void InfiniteLoopTestTrapsOutOfFuelZeroesCommandAndOmitsAbort()
        {
            const ulong fuelBudget = 100_000UL;

            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("infinite_loop_test.wasm"));
            var dispatcher = new RecordingDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            // Warm up runtime with a fast fixture tick so Stopwatch measures execution, not cold JIT.
            using (var warmMod = engine.CompileModule(TestFixtures.LoadWasm("minimal_no_optional.wasm")))
            using (var warmInst = engine.Instantiate(warmMod, new RecordingDispatcher()))
            {
                Assert.Equal(KwasmStatus.Ok, warmInst.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
                TelemetryFrame warmTlm = TelemetryFrame.Create();
                ControlCommand warmCmd = ControlCommand.Create();
                Assert.Equal(KwasmStatus.Ok, warmInst.Tick(ref warmTlm, ref warmCmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            }

            TelemetryFrame tlm = TelemetryFrame.Create();
            ControlCommand cmd = ControlCommand.Create();
            cmd.Throttle = 0.77f;

            long start = Stopwatch.GetTimestamp();
            KwasmStatus status = instance.Tick(ref tlm, ref cmd, fuelBudget, out ulong fuelConsumed);
            double elapsedMs = ((Stopwatch.GetTimestamp() - start) * 1000.0) / Stopwatch.Frequency;

            Assert.Equal(KwasmStatus.OutOfFuel, status);
            Assert.True(fuelConsumed > 0 && fuelConsumed <= fuelBudget, $"Unexpected fuelConsumed={fuelConsumed}.");
            Assert.True(elapsedMs < 5.0, $"Out-of-fuel trap took {elapsedMs:F3} ms (expected < 5 ms).");

            // Host fail-safe zeroes ControlCommand even though guest wrote Throttle=1.0 before looping.
            TestFixtures.AssertCommandZeroed(in cmd);

            Assert.Contains(dispatcher.Logs, entry => entry.Message.Contains("infinite loop", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("LOOPING...", dispatcher.LastStatus);

            // Optional kfsw_on_abort is intentionally omitted so stock abort fallback is exercised.
            byte[] abortReason = Encoding.UTF8.GetBytes("runaway");
            Assert.Equal(
                (int)KwasmStatus.MissingExport,
                instance.OnAbort(abortReason, abortReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));
        }
    }
}
