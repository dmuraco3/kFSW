using System;
using System.Diagnostics;
using kWASM.Abi;
using kWASM.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace kWASM.Tests
{
    [Collection("KwasmRuntime")]
    public sealed class BenchmarkTests
    {
        private sealed class ZeroGcCallbackDispatcher : IKwasmHostDispatcher
        {
            private readonly byte[] _readBuf = new byte[4];
            private readonly byte[] _pongBuf = new byte[] { (byte)'P', (byte)'O', (byte)'N', (byte)'G' };

            public int CallbackCount { get; private set; }

            public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
            {
                if (importId != KwasmImportId.HostLog)
                {
                    return (long)AbiError.Unsupported;
                }

                uint len = args.GetU32(2);
                if (len != 4u)
                {
                    return (long)AbiError.Ok;
                }

                uint ptr = args.GetU32(1);
                AbiError readErr = memory.Read(ptr, _readBuf, 0, 4);
                if (readErr != AbiError.Ok)
                {
                    return (long)readErr;
                }

                if (_readBuf[0] != (byte)'P' ||
                    _readBuf[1] != (byte)'I' ||
                    _readBuf[2] != (byte)'N' ||
                    _readBuf[3] != (byte)'G')
                {
                    return (long)AbiError.InvalidArg;
                }

                AbiError writeErr = memory.Write(ptr, _pongBuf, 0, 4);
                if (writeErr != AbiError.Ok)
                {
                    return (long)writeErr;
                }

                CallbackCount++;
                return (long)AbiError.Ok;
            }
        }

        private readonly ITestOutputHelper _output;

        public BenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void FiveThousandTickPerfAndZeroGc()
        {
            const int warmupTicks = 500;
            const int benchTicks = 5000;

            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            using var instance = engine.Instantiate(module, NullHostDispatcher.Instance);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame telemetry = TelemetryFrame.Create();
            telemetry.ActionGroups = 0;
            telemetry.AltitudeAsl = 12345.0;
            telemetry.Mass = 5000.0;
            telemetry.SteeringErrorRad = 0.125;

            ControlCommand command = ControlCommand.Create();
            ulong fuelConsumed = 0;

            for (int i = 0; i < warmupTicks; i++)
            {
                KwasmStatus status = instance.Tick(ref telemetry, ref command, KwasmAbiConstants.DefaultFuelBudget, out fuelConsumed);
                if (status != KwasmStatus.Ok)
                {
                    Assert.Fail($"Warmup tick {i} failed with {status}: {instance.LastError}");
                }
            }

            uint initialTickSeen = command.CustomAgValues;

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long startTimestamp = Stopwatch.GetTimestamp();

            int failedAt = -1;
            KwasmStatus failedStatus = KwasmStatus.Ok;
            for (int i = 0; i < benchTicks; i++)
            {
                KwasmStatus status = instance.Tick(ref telemetry, ref command, KwasmAbiConstants.DefaultFuelBudget, out fuelConsumed);
                if (status != KwasmStatus.Ok)
                {
                    failedAt = i;
                    failedStatus = status;
                    break;
                }
            }

            long elapsedTimestamps = Stopwatch.GetTimestamp() - startTimestamp;
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();

            double totalMs = (elapsedTimestamps * 1000.0) / Stopwatch.Frequency;
            double avgMsPerTick = totalMs / benchTicks;
            long totalBytes = allocAfter - allocBefore;
            double bytesPerTick = (double)totalBytes / benchTicks;

            _output.WriteLine(
                $"5000 ticks: totalMs={totalMs:F3} ms, avgMsPerTick={avgMsPerTick:F6} ms, totalBytes={totalBytes}, bytesPerTick={bytesPerTick:F2}, lastFuel={fuelConsumed}");

            Assert.True(failedAt == -1, $"Benchmark tick {failedAt} failed with {failedStatus}: {instance.LastError}");
            Assert.Equal(0.75f, command.Throttle);
            Assert.Equal((uint)benchTicks, command.CustomAgValues - initialTickSeen);
            Assert.True(avgMsPerTick < 0.5, $"Average tick time {avgMsPerTick:F6} ms exceeded 0.5 ms budget.");
            Assert.Equal(0L, totalBytes);
        }

        [Fact]
        public void FiveThousandTickWithHostCallbackZeroGc()
        {
            const int warmupTicks = 500;
            const int benchTicks = 5000;

            using var engine = TestFixtures.CreateEngine();
            using var module = engine.CompileModule(TestFixtures.LoadWasm("flight_full.wasm"));
            var dispatcher = new ZeroGcCallbackDispatcher();
            using var instance = engine.Instantiate(module, dispatcher);
            Assert.Equal(KwasmStatus.Ok, instance.Init(KwasmAbiConstants.DefaultFuelBudget, out _));

            TelemetryFrame telemetry = TelemetryFrame.Create();
            telemetry.ActionGroups = 11;

            ControlCommand command = ControlCommand.Create();
            ulong fuelConsumed = 0;

            for (int i = 0; i < warmupTicks; i++)
            {
                KwasmStatus status = instance.Tick(ref telemetry, ref command, KwasmAbiConstants.DefaultFuelBudget, out fuelConsumed);
                if (status != KwasmStatus.Ok)
                {
                    Assert.Fail($"Warmup callback tick {i} failed with {status}: {instance.LastError}");
                }
            }

            uint initialTickSeen = command.CustomAgValues;
            int initialCallbacks = dispatcher.CallbackCount;

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long startTimestamp = Stopwatch.GetTimestamp();

            int failedAt = -1;
            KwasmStatus failedStatus = KwasmStatus.Ok;
            for (int i = 0; i < benchTicks; i++)
            {
                KwasmStatus status = instance.Tick(ref telemetry, ref command, KwasmAbiConstants.DefaultFuelBudget, out fuelConsumed);
                if (status != KwasmStatus.Ok)
                {
                    failedAt = i;
                    failedStatus = status;
                    break;
                }
            }

            long elapsedTimestamps = Stopwatch.GetTimestamp() - startTimestamp;
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();

            double totalMs = (elapsedTimestamps * 1000.0) / Stopwatch.Frequency;
            double avgMsPerTick = totalMs / benchTicks;
            long totalBytes = allocAfter - allocBefore;
            double bytesPerTick = (double)totalBytes / benchTicks;

            _output.WriteLine(
                $"5000 callback ticks: totalMs={totalMs:F3} ms, avgMsPerTick={avgMsPerTick:F6} ms, totalBytes={totalBytes}, bytesPerTick={bytesPerTick:F2}, callbacks={dispatcher.CallbackCount - initialCallbacks}, lastFuel={fuelConsumed}");

            Assert.True(failedAt == -1, $"Callback benchmark tick {failedAt} failed with {failedStatus}: {instance.LastError}");
            Assert.Equal(0.5f, command.Throttle);
            Assert.Equal((uint)benchTicks, command.CustomAgValues - initialTickSeen);
            Assert.Equal(benchTicks, dispatcher.CallbackCount - initialCallbacks);
            Assert.True(avgMsPerTick < 0.5, $"Average callback tick time {avgMsPerTick:F6} ms exceeded 0.5 ms budget.");
            Assert.Equal(0L, totalBytes);
        }
    }
}
