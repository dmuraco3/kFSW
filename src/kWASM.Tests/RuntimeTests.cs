using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using kWASM.Abi;
using kWASM.Abstractions;
using kWASM.Native;
using Xunit;

namespace kWASM.Tests
{
    [Collection("KwasmRuntime")]
    public sealed class RuntimeTests
    {
        private sealed class TestDispatcher : IKwasmHostDispatcher
        {
            public List<(uint Level, string Message)> Logs { get; } = new List<(uint, string)>();
            public int GrowAckCount { get; private set; }
            public IKwasmInstance? ReentrantTarget { get; set; }
            public KwasmStatus? ObservedReentrantStatus { get; private set; }
            public bool ThrowOnLevel98 { get; set; }

            public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (importId == KwasmImportId.HostLog)
                {
                    uint level = args.GetU32(0);
                    uint ptr = args.GetU32(1);
                    uint len = args.GetU32(2);

                    if (level == 99 && ReentrantTarget != null)
                    {
                        TelemetryFrame reTlm = TelemetryFrame.Create();
                        ControlCommand reCmd = ControlCommand.Create();
                        KwasmStatus status = ReentrantTarget.Tick(ref reTlm, ref reCmd, KwasmAbiConstants.DefaultFuelBudget, out _);
                        ObservedReentrantStatus = status;
                        return (long)status;
                    }

                    if (level == 98 && ThrowOnLevel98)
                    {
                        throw new InvalidOperationException("Simulated managed dispatcher exception.");
                    }

                    byte[] buf = new byte[len];
                    AbiError readErr = memory.Read(ptr, buf, 0, buf.Length);
                    if (readErr != AbiError.Ok)
                    {
                        return (long)readErr;
                    }

                    string msg = Encoding.UTF8.GetString(buf);
                    Logs.Add((level, msg));

                    if (msg == "hello from wasm")
                    {
                        byte[] ack = Encoding.ASCII.GetBytes("ACK!");
                        AbiError writeErr = memory.Write(ptr, ack, 0, ack.Length);
                        if (writeErr != AbiError.Ok)
                        {
                            return (long)writeErr;
                        }
                    }
                    else if (msg == "grow?")
                    {
                        byte[] grown = Encoding.ASCII.GetBytes("GROWN");
                        AbiError writeErr = memory.Write(ptr, grown, 0, grown.Length);
                        if (writeErr != AbiError.Ok)
                        {
                            return (long)writeErr;
                        }
                        GrowAckCount++;
                    }

                    return (long)AbiError.Ok;
                }

                return (long)AbiError.Unsupported;
            }
        }

        [Fact]
        public void TickAndHostImportRoundTrip()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out ulong initFuel));
            Assert.True(initFuel > 0);
            Assert.Contains(dispatcher.Logs, entry => entry.Level == 2 && entry.Message == "init ok");

            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.ActionGroups = 0;
            tlm.AltitudeAsl = 50000.0;
            tlm.Mass = 12345.0;
            tlm.SteeringErrorRad = 0.15;

            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out ulong tickFuel));
            Assert.True(tickFuel > 0);
            Assert.Equal(ControlCommand.ExpectedSize, cmd.StructSize);
            Assert.Equal((uint)(ControlModeFlags.RawAttitude | ControlModeFlags.Throttle), cmd.ModeFlags);
            Assert.Equal((float)(0.15 * 2.0), cmd.Pitch, 5);
            Assert.Equal(-0.25f, cmd.Yaw);
            Assert.Equal(0.75f, cmd.Throttle);
            Assert.Equal(1u, cmd.CustomAgValues);
            Assert.Equal(string.Empty, instance.LastError);

            tlm.ActionGroups = 1;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out ulong mode1Fuel));
            Assert.True(mode1Fuel > 0 && mode1Fuel < KwasmAbiConstants.DefaultFuelBudget, $"Unexpected mode1Fuel={mode1Fuel}.");
            Assert.Contains(dispatcher.Logs, entry => entry.Level == 2 && entry.Message == "hello from wasm");
            Assert.Equal(0.75f, cmd.Roll);
            Assert.Equal(1.0f, cmd.WheelSteer);
            Assert.Equal(0xAAu, cmd.CustomAgValues);
            Assert.Equal(1u, cmd.CustomAgMask);
        }

        [Fact]
        public void InfiniteLoopTrapsOutOfFuelUnder5Ms()
        {
            const ulong fuelBudget = 100_000UL;

            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            // Warm up JIT and execution caches before timing.
            TelemetryFrame warmupTlm = TelemetryFrame.Create();
            warmupTlm.ActionGroups = 0;
            ControlCommand warmupCmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref warmupTlm, ref warmupCmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.ActionGroups = 2;
            ControlCommand cmd = ControlCommand.Create();
            cmd.Throttle = 0.99f;

            long start = Stopwatch.GetTimestamp();
            KwasmStatus status = instance.Tick(ref tlm, ref cmd, fuelBudget, out ulong fuelConsumed);
            long elapsedTicks = Stopwatch.GetTimestamp() - start;
            double elapsedMs = (elapsedTicks * 1000.0) / Stopwatch.Frequency;

            Assert.Equal(KwasmStatus.OutOfFuel, status);
            Assert.True(fuelConsumed > 0 && fuelConsumed <= fuelBudget, $"Unexpected fuelConsumed={fuelConsumed} for budget={fuelBudget}.");
            Assert.True(elapsedMs < 5.0, $"Out-of-fuel trap took {elapsedMs:F3} ms (expected < 5 ms).");
            TestFixtures.AssertCommandZeroed(in cmd);
        }

        [Fact]
        public void MemoryGrowStressNoUaf()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.ActionGroups = 3;
            tlm.AltitudeAsl = 42123.5;
            tlm.SteeringErrorRad = -0.375;
            ControlCommand cmd = ControlCommand.Create();

            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(3, dispatcher.GrowAckCount);
            Assert.Equal(0.5f, cmd.Throttle);
            Assert.Equal(0.25f, cmd.Pitch);
            Assert.True(cmd.CustomAgValues >= 12u, $"Expected >= 12 linear memory pages after 3x 4-page grows, got {cmd.CustomAgValues}.");

            // Subsequent normal tick still reads/writes TelemetryFrame and ControlCommand cleanly.
            tlm.ActionGroups = 0;
            tlm.SteeringErrorRad = 0.25;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.75f, cmd.Throttle);
            Assert.Equal(-0.25f, cmd.Yaw);
            Assert.Equal((float)(0.25 * 2.0), cmd.Pitch, 5);
        }

        [Fact]
        public void MemoryBombDynamicGrowTrapsCleanly()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.ActionGroups = 4;
            ControlCommand cmd = ControlCommand.Create();
            cmd.Throttle = 0.42f;

            KwasmStatus status = instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _);
            Assert.Equal(KwasmStatus.Trap, status);
            TestFixtures.AssertCommandZeroed(in cmd);
            Assert.False(string.IsNullOrEmpty(instance.LastError));
            Assert.DoesNotContain("unreachable", instance.LastError, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void MemoryBombInitialExceedsCapRejected()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("mem_bomb_init.wasm"));
            var dispatcher = new TestDispatcher();

            Assert.Throws<KwasmException>(() =>
                engine.Instantiate(module, dispatcher, KwasmAbiConstants.DefaultMaxMemoryBytes));
        }

        [Fact]
        public void ExplicitTrapAndNegativeReturnFailSafe()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            ControlCommand cmd = ControlCommand.Create();

            // Mode 5: explicit WASM unreachable trap.
            tlm.ActionGroups = 5;
            cmd.Throttle = 0.8f;
            Assert.Equal(KwasmStatus.Trap, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            TestFixtures.AssertCommandZeroed(in cmd);
            Assert.False(string.IsNullOrEmpty(instance.LastError));

            // Mode 6: negative return fail-safe (ERR_NO_COMMNET).
            tlm.ActionGroups = 6;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.ErrNoCommNet, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            TestFixtures.AssertCommandZeroed(in cmd);

            // Mode 10: guest tampers with cmd.struct_size and _pad0 -> host resets them to 112 and 0.
            tlm.ActionGroups = 10;
            cmd = ControlCommand.Create();
            cmd.Pad0 = 0x12345678u;
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(ControlCommand.ExpectedSize, cmd.StructSize);
            Assert.Equal(0u, cmd.Pad0);
            Assert.Equal(0.5f, cmd.Throttle);
        }

        [Fact]
        public void ReentrancyGuardReturnsReentrant()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            dispatcher.ReentrantTarget = instance;

            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.ActionGroups = 7;
            ControlCommand cmd = ControlCommand.Create();

            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(KwasmStatus.Reentrant, dispatcher.ObservedReentrantStatus);
            Assert.Equal((int)KwasmStatus.Reentrant, unchecked((int)cmd.CustomAgValues));
        }

        [Fact]
        public void ManagedCallbackExceptionCaughtSafely()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher { ThrowOnLevel98 = true };
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.ActionGroups = 8;
            ControlCommand cmd = ControlCommand.Create();

            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal((int)AbiError.Internal, unchecked((int)cmd.CustomAgValues));

            var concrete = Assert.IsType<KwasmInstance>(instance);
            Assert.IsType<InvalidOperationException>(concrete.LastCallbackException);
        }

        [Fact]
        public void LifecycleCommandsAbortAndStatePersistence()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new TestDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            // Command manifest: empty/too small then valid JSON.
            Assert.Equal((int)KwasmStatus.ErrBufferTooSmall, instance.GetCommandManifest(Array.Empty<byte>(), KwasmAbiConstants.DefaultFuelBudget));
            Assert.Equal((int)KwasmStatus.ErrBufferTooSmall, instance.GetCommandManifest(new byte[4], KwasmAbiConstants.DefaultFuelBudget));
            byte[] manifestBuf = new byte[1024];
            int manifestLen = instance.GetCommandManifest(manifestBuf, KwasmAbiConstants.DefaultFuelBudget);
            Assert.True(manifestLen > 0);
            string manifestJson = Encoding.UTF8.GetString(manifestBuf, 0, manifestLen);
            using (JsonDocument doc = JsonDocument.Parse(manifestJson))
            {
                Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
                Assert.Equal("set_gain", doc.RootElement[0].GetProperty("name").GetString());
            }

            // Advance tick_seen to 2 before saving state.
            TelemetryFrame tlm = TelemetryFrame.Create();
            tlm.ActionGroups = 0;
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(KwasmStatus.Ok, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));

            // OnCommand: gain=5 -> ok, ping -> echo:ping, too small buffer -> -4.
            byte[] gainCmd = Encoding.UTF8.GetBytes("gain=5");
            byte[] respBuf = new byte[128];
            int respLen = instance.OnCommand(gainCmd, gainCmd.Length, respBuf, KwasmAbiConstants.DefaultFuelBudget, out ulong cmdFuel);
            Assert.Equal(2, respLen);
            Assert.Equal("ok", Encoding.UTF8.GetString(respBuf, 0, respLen));
            Assert.True(cmdFuel > 0);

            byte[] pingCmd = Encoding.UTF8.GetBytes("ping");
            respLen = instance.OnCommand(pingCmd, pingCmd.Length, respBuf, KwasmAbiConstants.DefaultFuelBudget, out _);
            Assert.Equal("echo:ping", Encoding.UTF8.GetString(respBuf, 0, respLen));
            Assert.Equal(
                (int)KwasmStatus.ErrBufferTooSmall,
                instance.OnCommand(pingCmd, pingCmd.Length, Array.Empty<byte>(), KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(
                (int)KwasmStatus.ErrBufferTooSmall,
                instance.OnCommand(pingCmd, pingCmd.Length, new byte[1], KwasmAbiConstants.DefaultFuelBudget, out _));

            // OnAbort: handle -> 1, other -> 0.
            byte[] handleReason = Encoding.UTF8.GetBytes("handle");
            byte[] otherReason = Encoding.UTF8.GetBytes("other");
            Assert.Equal(KwasmAbiConstants.AbortHandled, instance.OnAbort(handleReason, handleReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));
            Assert.Equal(KwasmAbiConstants.AbortUnhandled, instance.OnAbort(otherReason, otherReason.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));

            // SaveState: empty/too small -> -4, valid -> 16 bytes & schemaVersion 42.
            Assert.Equal((int)KwasmStatus.ErrBufferTooSmall, instance.SaveState(Array.Empty<byte>(), out uint emptySchema, KwasmAbiConstants.DefaultFuelBudget));
            Assert.Equal(0u, emptySchema);
            Assert.Equal((int)KwasmStatus.ErrBufferTooSmall, instance.SaveState(new byte[4], out _, KwasmAbiConstants.DefaultFuelBudget));
            byte[] stateBuf = new byte[256];
            int stateLen = instance.SaveState(stateBuf, out uint schemaVersion, KwasmAbiConstants.DefaultFuelBudget);
            Assert.Equal(16, stateLen);
            Assert.Equal(42u, schemaVersion);

            // Restore into a brand-new instance without calling Init.
            using var restored = engine.Instantiate(module, new TestDispatcher());
            Assert.Equal(KwasmStatus.Ok, restored.LoadState(stateBuf, stateLen, schemaVersion, KwasmAbiConstants.DefaultFuelBudget));

            tlm.ActionGroups = 9;
            cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, restored.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(5.0f, cmd.Pitch);
            Assert.Equal(2u, cmd.CustomAgValues); // tick_seen
            Assert.Equal(1u, cmd.CustomAgMask);   // init_count

            // Wrong schema version fails cleanly.
            Assert.Equal(KwasmStatus.ErrInvalidArg, restored.LoadState(stateBuf, stateLen, 99u, KwasmAbiConstants.DefaultFuelBudget));
        }

        [Fact]
        public void AbiVersionMajorRejectedAndMinorAccepted()
        {
            using var engine = TestFixtures.CreateEngine();
            using var badModule = engine.CompileModule(TestFixtures.LoadWasm("bad_abi.wasm"));
            Assert.Throws<KwasmException>(() => engine.Instantiate(badModule, new TestDispatcher()));

            using var minimalModule = engine.CompileModule(TestFixtures.LoadWasm("minimal_no_optional.wasm"));
            using var minimal = engine.Instantiate(minimalModule, new TestDispatcher());
            Assert.Equal(KwasmStatus.Ok, minimal.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.Ok, minimal.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(0.25f, cmd.Throttle);

            byte[] buf = new byte[64];
            byte[] msg = Encoding.UTF8.GetBytes("test");
            Assert.Equal((int)KwasmStatus.MissingExport, minimal.GetCommandManifest(buf, KwasmAbiConstants.DefaultFuelBudget));
            Assert.Equal((int)KwasmStatus.MissingExport, minimal.OnCommand(msg, msg.Length, buf, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal((int)KwasmStatus.MissingExport, minimal.OnAbort(msg, msg.Length, KwasmAbiConstants.EmergencyFuelBudget, out _));
            Assert.Equal((int)KwasmStatus.MissingExport, minimal.SaveState(buf, out _, KwasmAbiConstants.DefaultFuelBudget));
            Assert.Equal(KwasmStatus.MissingExport, minimal.LoadState(buf, 16, 42u, KwasmAbiConstants.DefaultFuelBudget));
        }

        [Fact]
        public void InvalidTelemetryStructSizeRejected()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            using var instance = engine.Instantiate(module, new TestDispatcher());
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = default; // StructSize = 0
            ControlCommand cmd = ControlCommand.Create();
            Assert.Equal(KwasmStatus.ErrInvalidArg, instance.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
        }

        [Fact]
        public void MultipleInstancesAndDisposeSafety()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));

            var instA = engine.Instantiate(module, new TestDispatcher());
            var instB = engine.Instantiate(module, new TestDispatcher());
            var instC = engine.Instantiate(module, new TestDispatcher());

            Assert.Equal(KwasmStatus.Ok, instA.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(KwasmStatus.Ok, instB.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(KwasmStatus.Ok, instC.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame tlm = TelemetryFrame.Create();
            ControlCommand cmd = ControlCommand.Create();

            // Each instance maintains independent state.
            Assert.Equal(KwasmStatus.Ok, instA.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(1u, cmd.CustomAgValues);
            Assert.Equal(KwasmStatus.Ok, instA.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(2u, cmd.CustomAgValues);

            Assert.Equal(KwasmStatus.Ok, instB.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(1u, cmd.CustomAgValues);

            // Repeated Dispose is idempotent and subsequent calls throw ObjectDisposedException.
            instA.Dispose();
            instA.Dispose();

            byte[] buf = new byte[32];
            Assert.Throws<ObjectDisposedException>(() => instA.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Throws<ObjectDisposedException>(() => instA.Init(KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Throws<ObjectDisposedException>(() => instA.GetCommandManifest(buf, KwasmAbiConstants.DefaultFuelBudget));
            Assert.Throws<ObjectDisposedException>(() => instA.OnCommand(buf, 0, buf, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Throws<ObjectDisposedException>(() => instA.OnAbort(buf, 0, KwasmAbiConstants.EmergencyFuelBudget, out _));
            Assert.Throws<ObjectDisposedException>(() => instA.SaveState(buf, out _, KwasmAbiConstants.DefaultFuelBudget));
            Assert.Throws<ObjectDisposedException>(() => instA.LoadState(buf, 0, 42u, KwasmAbiConstants.DefaultFuelBudget));

            // Surviving instances remain completely unaffected.
            Assert.Equal(KwasmStatus.Ok, instB.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(2u, cmd.CustomAgValues);
            Assert.Equal(KwasmStatus.Ok, instC.Tick(ref tlm, ref cmd, KwasmAbiConstants.DefaultFuelBudget, out _));
            Assert.Equal(1u, cmd.CustomAgValues);

            instB.Dispose();
            instC.Dispose();
        }

        [Fact]
        public void OversizedInputsRejectedWithInvalidArg()
        {
            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            using var instance = engine.Instantiate(module, new TestDispatcher());
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            byte[] oversizedCmd = new byte[KwasmAbiConstants.CommandInputMax + 1];
            byte[] respBuf = new byte[64];
            Assert.Equal(
                (int)KwasmStatus.ErrInvalidArg,
                instance.OnCommand(oversizedCmd, oversizedCmd.Length, respBuf, KwasmAbiConstants.DefaultFuelBudget, out ulong cmdFuel));
            Assert.Equal(0UL, cmdFuel);
            Assert.False(string.IsNullOrEmpty(instance.LastError));

            byte[] oversizedScratch = new byte[KwasmAbiConstants.ScratchSize + 1];
            Assert.Equal(
                (int)KwasmStatus.ErrInvalidArg,
                instance.OnAbort(oversizedScratch, oversizedScratch.Length, KwasmAbiConstants.EmergencyFuelBudget, out ulong abortFuel));
            Assert.Equal(0UL, abortFuel);
            Assert.False(string.IsNullOrEmpty(instance.LastError));

            Assert.Equal(
                KwasmStatus.ErrInvalidArg,
                instance.LoadState(oversizedScratch, oversizedScratch.Length, 42u, KwasmAbiConstants.DefaultFuelBudget));
            Assert.False(string.IsNullOrEmpty(instance.LastError));
        }

        [Fact]
        public void EngineAndModuleDisposeSafety()
        {
            byte[] wasm = TestFixtures.LoadWasm("flight_full.wasm");
            var engine = TestFixtures.CreateEngine();
            var module = engine.CompileModule(wasm);
            var liveModule = engine.CompileModule(wasm);

            module.Dispose();
            module.Dispose();
            Assert.Throws<ObjectDisposedException>(() => engine.Instantiate(module, new TestDispatcher()));

            engine.Dispose();
            engine.Dispose();
            Assert.Throws<ObjectDisposedException>(() => engine.CompileModule(wasm));
            Assert.Throws<ObjectDisposedException>(() => engine.CompileModule(wasm, 0, wasm.Length));
            Assert.Throws<ObjectDisposedException>(() => engine.Instantiate(liveModule, new TestDispatcher()));

            liveModule.Dispose();
        }

        [Fact]
        public void MissingNativeLibraryPathThrowsCleanly()
        {
            string missingPath = Path.Combine(
                Path.GetTempPath(),
                "kwasm_nonexistent_" + Guid.NewGuid().ToString("N") + ".dll");

            if (!NativeLoader.IsLoaded)
            {
                Assert.Throws<DllNotFoundException>(() => new KwasmEngine(missingPath));
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() => new KwasmEngine(missingPath));
            }
        }
    }
}
