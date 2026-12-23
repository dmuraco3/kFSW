using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using kFSW.Core;
using kWASM.Abi;
using Xunit;

namespace kWASM.Tests
{
    public sealed class AddonRegistryTests
    {
        [Fact]
        public void RegisterOverwriteUnregisterLookupAndClear()
        {
            var registry = new AddonCallRegistry();
            Assert.Equal(0, registry.RegisteredCount);
            Assert.False(registry.IsRegistered(1u));
            Assert.False(registry.TryGetName(1u, out string missingName));
            Assert.Equal(string.Empty, missingName);

            // Null handler is rejected cleanly.
            Assert.False(registry.Register(1u, "bad", null!));
            Assert.Equal(0, registry.RegisteredCount);
            Assert.False(registry.IsRegistered(1u));

            // Null/whitespace name falls back to addon_{id}; valid names are trimmed.
            Assert.True(registry.Register(0u, "  ", (object _, uint _, uint _, byte[] _, int _, byte[] _, int _, out int w) =>
            {
                w = 0;
                return 0;
            }));
            Assert.True(registry.TryGetName(0u, out string fallbackName));
            Assert.Equal("addon_0", fallbackName);

            Assert.True(registry.Register(uint.MaxValue, "  MaxAddon  ", (object _, uint _, uint op, byte[] _, int _, byte[] output, int _, out int w) =>
            {
                output[0] = (byte)(op & 0xFFu);
                w = 1;
                return 0;
            }));
            Assert.Equal(2, registry.RegisteredCount);
            Assert.True(registry.IsRegistered(uint.MaxValue));
            Assert.True(registry.TryGetName(uint.MaxValue, out string trimmedName));
            Assert.Equal("MaxAddon", trimmedName);

            // Overwrite replaces handler and name without increasing RegisteredCount.
            Assert.True(registry.Register(uint.MaxValue, "ReplacedAddon", (object _, uint _, uint _, byte[] _, int _, byte[] output, int _, out int w) =>
            {
                output[0] = 0x7E;
                w = 1;
                return 1;
            }));
            Assert.Equal(2, registry.RegisteredCount);
            Assert.True(registry.TryGetName(uint.MaxValue, out string replacedName));
            Assert.Equal("ReplacedAddon", replacedName);

            byte[] outBuf = new byte[8];
            int rc = registry.Dispatch(null, uint.MaxValue, 42u, null, 0, outBuf, outBuf.Length, out int bytesWritten);
            Assert.Equal(1, rc);
            Assert.Equal(1, bytesWritten);
            Assert.Equal(0x7E, outBuf[0]);

            // Unregister removes entry and returns false on repeat.
            Assert.True(registry.Unregister(uint.MaxValue));
            Assert.False(registry.Unregister(uint.MaxValue));
            Assert.False(registry.IsRegistered(uint.MaxValue));
            Assert.False(registry.TryGetName(uint.MaxValue, out _));
            Assert.Equal(1, registry.RegisteredCount);

            // Dispatch after unregister returns Unsupported (-7).
            rc = registry.Dispatch(null, uint.MaxValue, 42u, null, 0, outBuf, outBuf.Length, out bytesWritten);
            Assert.Equal((int)AbiError.Unsupported, rc);
            Assert.Equal(0, bytesWritten);

            registry.Clear();
            Assert.Equal(0, registry.RegisteredCount);
            Assert.False(registry.IsRegistered(0u));
        }

        [Fact]
        public void Dispatch_UnknownAddonAndInvalidArgumentsReturnExpectedErrors()
        {
            var registry = new AddonCallRegistry();
            int invocations = 0;
            Assert.True(registry.Register(10u, "Echo", (object _, uint _, uint _, byte[] input, int inLen, byte[] output, int _, out int w) =>
            {
                invocations++;
                Buffer.BlockCopy(input, 0, output, 0, inLen);
                w = inLen;
                return 0;
            }));

            byte[] buf = new byte[16];

            // Unknown addon -> Unsupported (-7)
            Assert.Equal((int)AbiError.Unsupported, registry.Dispatch(null, 999u, 0u, buf, 4, buf, 16, out int written));
            Assert.Equal(0, written);

            // Invalid lengths / null non-empty buffers -> InvalidArg (-1) without invoking handler.
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, buf, -1, buf, 16, out written));
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, buf, AddonCallRegistry.MaxPayloadBytes + 1, buf, 16, out written));
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, buf, 4, buf, -1, out written));
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, buf, 4, buf, AddonCallRegistry.MaxPayloadBytes + 1, out written));
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, null, 1, buf, 16, out written));
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, buf, 17, buf, 16, out written));
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, buf, 4, null, 1, out written));
            Assert.Equal((int)AbiError.InvalidArg, registry.Dispatch(null, 10u, 0u, buf, 4, buf, 17, out written));
            Assert.Equal(0, written);
            Assert.Equal(0, invocations);
        }

        [Fact]
        public void Dispatch_AllowsEmptyNullBuffersAndSupportsZeroOrWrittenReturnStyles()
        {
            var registry = new AddonCallRegistry();
            byte[]? seenInput = null;
            byte[]? seenOutput = null;

            // Style A: return 0 (AbiError.Ok) with bytesWritten > 0.
            Assert.True(registry.Register(1u, "StyleOkZero", (object _, uint _, uint _, byte[] input, int inLen, byte[] output, int outCap, out int w) =>
            {
                seenInput = input;
                seenOutput = output;
                Assert.Equal(0, inLen);
                Assert.Equal(0, outCap);
                w = 0;
                return (int)AbiError.Ok;
            }));

            int rc = registry.Dispatch(null, 1u, 7u, null, 0, null, 0, out int written);
            Assert.Equal(0, rc);
            Assert.Equal(0, written);
            Assert.NotNull(seenInput);
            Assert.NotNull(seenOutput);
            Assert.Empty(seenInput!);
            Assert.Empty(seenOutput!);

            // Style A with non-zero bytesWritten and return 0.
            Assert.True(registry.Register(2u, "StyleOkWithBytes", (object _, uint _, uint _, byte[] input, int inLen, byte[] output, int _, out int w) =>
            {
                Buffer.BlockCopy(input, 0, output, 0, inLen);
                w = inLen;
                return 0;
            }));

            byte[] src = Encoding.UTF8.GetBytes("hello");
            byte[] dst = new byte[16];
            rc = registry.Dispatch(null, 2u, 1u, src, src.Length, dst, dst.Length, out written);
            Assert.Equal(5, rc);
            Assert.Equal(5, written);
            Assert.Equal("hello", Encoding.UTF8.GetString(dst, 0, written));

            // Style B: return bytesWritten directly.
            Assert.True(registry.Register(3u, "StyleDirectLen", (object _, uint _, uint _, byte[] _, int _, byte[] output, int _, out int w) =>
            {
                output[0] = 0xAA;
                output[1] = 0xBB;
                output[2] = 0xCC;
                w = 3;
                return 3;
            }));

            rc = registry.Dispatch(null, 3u, 2u, null, 0, dst, dst.Length, out written);
            Assert.Equal(3, rc);
            Assert.Equal(3, written);
            Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC }, new byte[] { dst[0], dst[1], dst[2] });
        }

        [Fact]
        public void Dispatch_PropagatesNegativeErrorsAndGuardsBogusWritesOrExceptions()
        {
            var registry = new AddonCallRegistry();
            byte[] outBuf = new byte[8];

            // Negative AbiError codes pass through with bytesWritten forced to 0.
            Assert.True(registry.Register(100u, "TooSmall", (object _, uint _, uint _, byte[] _, int _, byte[] _, int _, out int w) =>
            {
                w = 99;
                return (int)AbiError.BufferTooSmall;
            }));
            Assert.Equal((int)AbiError.BufferTooSmall, registry.Dispatch(null, 100u, 0u, null, 0, outBuf, outBuf.Length, out int written));
            Assert.Equal(0, written);

            Assert.True(registry.Register(101u, "Denied", (object _, uint _, uint _, byte[] _, int _, byte[] _, int _, out int w) =>
            {
                w = 4;
                return (int)AbiError.PermissionDenied;
            }));
            Assert.Equal((int)AbiError.PermissionDenied, registry.Dispatch(null, 101u, 0u, null, 0, outBuf, outBuf.Length, out written));
            Assert.Equal(0, written);

            // Bogus negative bytesWritten with non-negative status -> Internal (-9).
            Assert.True(registry.Register(102u, "NegativeWritten", (object _, uint _, uint _, byte[] _, int _, byte[] _, int _, out int w) =>
            {
                w = -2;
                return 0;
            }));
            Assert.Equal((int)AbiError.Internal, registry.Dispatch(null, 102u, 0u, null, 0, outBuf, outBuf.Length, out written));
            Assert.Equal(0, written);

            // Bogus bytesWritten > outputCapacity -> Internal (-9).
            Assert.True(registry.Register(103u, "OverflowWritten", (object _, uint _, uint _, byte[] _, int _, byte[] _, int cap, out int w) =>
            {
                w = cap + 1;
                return 0;
            }));
            Assert.Equal((int)AbiError.Internal, registry.Dispatch(null, 103u, 0u, null, 0, outBuf, outBuf.Length, out written));
            Assert.Equal(0, written);

            // Mismatched positive status != bytesWritten -> Internal (-9).
            Assert.True(registry.Register(104u, "Mismatch", (object _, uint _, uint _, byte[] _, int _, byte[] _, int _, out int w) =>
            {
                w = 2;
                return 5;
            }));
            Assert.Equal((int)AbiError.Internal, registry.Dispatch(null, 104u, 0u, null, 0, outBuf, outBuf.Length, out written));
            Assert.Equal(0, written);

            // Handler throwing exception is contained cleanly as Internal (-9), keeping registry healthy.
            Assert.True(registry.Register(105u, "Thrower", (object _, uint _, uint _, byte[] _, int _, byte[] _, int _, out int _) =>
            {
                throw new InvalidOperationException("Simulated addon failure");
            }));
            Assert.Equal((int)AbiError.Internal, registry.Dispatch(null, 105u, 0u, null, 0, outBuf, outBuf.Length, out written));
            Assert.Equal(0, written);

            // Healthy addon still works after earlier exception.
            Assert.True(registry.Register(106u, "Healthy", (object ctx, uint id, uint op, byte[] _, int _, byte[] output, int _, out int w) =>
            {
                Assert.Equal("ctx-ok", ctx);
                Assert.Equal(106u, id);
                Assert.Equal(77u, op);
                output[0] = 0x55;
                w = 1;
                return 0;
            }));
            Assert.Equal(1, registry.Dispatch("ctx-ok", 106u, 77u, null, 0, outBuf, outBuf.Length, out written));
            Assert.Equal(1, written);
            Assert.Equal(0x55, outBuf[0]);
        }

        [Fact]
        public async Task MultiAddonIsolationAndConcurrentStress_RemainsConsistentWithoutDeadlocks()
        {
            var registry = new AddonCallRegistry();

            // Multi-addon isolation across distinct IDs and ops.
            Assert.True(registry.Register(1000u, "AddonA", (object _, uint id, uint op, byte[] input, int inLen, byte[] output, int _, out int w) =>
            {
                Assert.Equal(1000u, id);
                output[0] = (byte)(op + 1u);
                if (inLen > 0)
                {
                    output[1] = (byte)(input[0] ^ 0x0F);
                }
                w = inLen > 0 ? 2 : 1;
                return w;
            }));

            Assert.True(registry.Register(2000u, "AddonB", (object _, uint id, uint op, byte[] input, int inLen, byte[] output, int _, out int w) =>
            {
                Assert.Equal(2000u, id);
                output[0] = (byte)(op + 2u);
                if (inLen > 0)
                {
                    output[1] = (byte)(input[0] ^ 0xF0);
                }
                w = inLen > 0 ? 2 : 1;
                return 0;
            }));

            byte[] outA = new byte[4];
            byte[] outB = new byte[4];
            Assert.Equal(2, registry.Dispatch(null, 1000u, 10u, new byte[] { 0x35 }, 1, outA, outA.Length, out int wA));
            Assert.Equal(2, registry.Dispatch(null, 2000u, 10u, new byte[] { 0x35 }, 1, outB, outB.Length, out int wB));
            Assert.Equal(2, wA);
            Assert.Equal(2, wB);
            Assert.Equal(new byte[] { 11, 0x3A }, new byte[] { outA[0], outA[1] });
            Assert.Equal(new byte[] { 12, 0xC5 }, new byte[] { outB[0], outB[1] });

            // Concurrent register / unregister / dispatch stress.
            const int workerCount = 6;
            const int iterations = 400;
            using var startGate = new Barrier(workerCount);
            Task[] tasks = new Task[workerCount];

            for (int t = 0; t < workerCount; t++)
            {
                int workerId = t;
                tasks[t] = Task.Run(() =>
                {
                    startGate.SignalAndWait();
                    byte[] localIn = new byte[4];
                    byte[] localOut = new byte[4];

                    for (int i = 0; i < iterations; i++)
                    {
                        uint dynamicId = 5000u + (uint)((workerId + i) % 4);
                        if ((i & 1) == 0)
                        {
                            registry.Register(dynamicId, $"Dyn_{workerId}", (object _, uint _, uint op, byte[] _, int _, byte[] output, int _, out int w) =>
                            {
                                output[0] = (byte)(op & 0xFFu);
                                w = 1;
                                return 0;
                            });
                        }
                        else
                        {
                            registry.Unregister(dynamicId);
                        }

                        localIn[0] = (byte)(i & 0xFF);
                        int staticRc = registry.Dispatch(null, 1000u, (uint)(i & 0x7F), localIn, 1, localOut, localOut.Length, out int staticWritten);
                        Assert.Equal(2, staticRc);
                        Assert.Equal(2, staticWritten);
                        Assert.Equal((byte)((i & 0x7F) + 1), localOut[0]);

                        int dynRc = registry.Dispatch(null, dynamicId, 9u, localIn, 1, localOut, localOut.Length, out int dynWritten);
                        Assert.True(
                            (dynRc == 1 && dynWritten == 1 && localOut[0] == 9) ||
                            (dynRc == (int)AbiError.Unsupported && dynWritten == 0),
                            $"Unexpected concurrent dynamic dispatch result rc={dynRc}, written={dynWritten}");
                    }
                });
            }

            await Task.WhenAll(tasks);
            Assert.True(registry.IsRegistered(1000u));
            Assert.True(registry.IsRegistered(2000u));
        }
    }
}
