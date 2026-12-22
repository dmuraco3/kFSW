using System;
using System.IO;
using kWASM.Abi;
using kWASM.Native;
using Xunit;

namespace kWASM.Tests
{
    [CollectionDefinition("KwasmRuntime", DisableParallelization = true)]
    public sealed class KwasmRuntimeCollection
    {
    }

    internal static class TestFixtures
    {
        public static byte[] LoadWasm(string fileName)
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bin", fileName);
            Assert.True(File.Exists(path), $"Fixture binary not found at '{path}'.");
            return File.ReadAllBytes(path);
        }

        public static KwasmEngine CreateEngine()
        {
            return new KwasmEngine();
        }

        public static void AssertCommandZeroed(in ControlCommand command)
        {
            Assert.Equal(ControlCommand.ExpectedSize, command.StructSize);
            Assert.Equal(0u, command.ModeFlags);
            Assert.Equal(0f, command.Pitch);
            Assert.Equal(0f, command.Yaw);
            Assert.Equal(0f, command.Roll);
            Assert.Equal(0f, command.Throttle);
            Assert.Equal(0f, command.TranslateX);
            Assert.Equal(0f, command.TranslateY);
            Assert.Equal(0f, command.TranslateZ);
            Assert.Equal(0f, command.WheelThrottle);
            Assert.Equal(0f, command.WheelSteer);
            Assert.Equal(0u, command.DiscreteTriggers);
            Assert.Equal(0u, command.ToggleMask);
            Assert.Equal(0u, command.ToggleValues);
            Assert.Equal(0u, command.CustomAgMask);
            Assert.Equal(0u, command.CustomAgValues);
            Assert.Equal(0.0, command.CookedTargetEci.X);
            Assert.Equal(0.0, command.CookedTargetEci.Y);
            Assert.Equal(0.0, command.CookedTargetEci.Z);
            Assert.Equal(0.0, command.CookedTargetEci.W);
            Assert.Equal(0f, command.CookedMaxStoppingTime);
            Assert.Equal(0u, command.CookedFlags);
            Assert.Equal(0u, command.SasMode);
            Assert.Equal(0u, command.Pad0);
        }
    }
}
