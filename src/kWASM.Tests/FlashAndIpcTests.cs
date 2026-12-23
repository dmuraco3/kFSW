using System;
using System.Collections.Generic;
using System.Text;
using kFSW.Core;
using kWASM.Abi;
using Xunit;

namespace kWASM.Tests
{
    public sealed class FlashAndIpcTests
    {
        // =====================================================================
        // FlashVolume Tests
        // =====================================================================

        [Fact]
        public void FlashVolume_ConstructorAndDefaults()
        {
            var vol = new FlashVolume();
            Assert.Equal(FlashVolume.DefaultQuotaBytes, vol.QuotaBytes);
            Assert.Equal(512 * 1024, vol.QuotaBytes);
            Assert.Equal(0, vol.UsedBytes);
            Assert.Equal(0, vol.FileCount);

            var zeroQuota = new FlashVolume(0);
            Assert.Equal(0, zeroQuota.QuotaBytes);

            Assert.Throws<ArgumentOutOfRangeException>(() => new FlashVolume(-1));
        }

        [Fact]
        public void FlashVolume_WriteReadDeleteAndDefensiveCloning()
        {
            var vol = new FlashVolume(1024);
            byte[] payload = { 10, 20, 30, 40 };

            Assert.Equal(AbiError.Ok, vol.Write("telemetry/log.bin", payload));
            Assert.Equal(1, vol.FileCount);
            Assert.Equal(4, vol.UsedBytes);
            Assert.True(vol.Exists("telemetry/log.bin"));
            Assert.True(vol.Exists("telemetry\\log.bin"));

            // Mutating caller's write buffer must not mutate stored file.
            payload[0] = 99;
            Assert.Equal(AbiError.Ok, vol.Read("telemetry\\log.bin", out byte[] readBack));
            Assert.Equal(new byte[] { 10, 20, 30, 40 }, readBack);

            // Mutating read buffer must not mutate stored file.
            readBack[1] = 88;
            Assert.Equal(AbiError.Ok, vol.Read("telemetry/log.bin", out byte[] readAgain));
            Assert.Equal(new byte[] { 10, 20, 30, 40 }, readAgain);

            // Delete frees quota and removes file.
            Assert.Equal(AbiError.Ok, vol.Delete("telemetry/log.bin"));
            Assert.False(vol.Exists("telemetry/log.bin"));
            Assert.Equal(0, vol.FileCount);
            Assert.Equal(0, vol.UsedBytes);
            Assert.Equal(AbiError.NotFound, vol.Delete("telemetry/log.bin"));
            Assert.Equal(AbiError.NotFound, vol.Read("telemetry/log.bin", out byte[] missing));
            Assert.Empty(missing);
        }

        [Fact]
        public void FlashVolume_WriteSliceAndZeroByteFiles()
        {
            var vol = new FlashVolume(64);
            byte[] source = { 1, 2, 3, 4, 5, 6 };

            Assert.Equal(AbiError.Ok, vol.Write("slice.bin", source, 2, 3));
            Assert.Equal(3, vol.UsedBytes);
            Assert.Equal(AbiError.Ok, vol.Read("slice.bin", out byte[] sliceRead));
            Assert.Equal(new byte[] { 3, 4, 5 }, sliceRead);

            Assert.Equal(AbiError.Ok, vol.Write("empty.bin", Array.Empty<byte>()));
            Assert.Equal(2, vol.FileCount);
            Assert.Equal(3, vol.UsedBytes);
            Assert.Equal(AbiError.Ok, vol.Read("empty.bin", out byte[] emptyRead));
            Assert.Empty(emptyRead);

            // Invalid slice bounds and null data
            Assert.Equal(AbiError.InvalidArg, vol.Write("bad.bin", null!));
            Assert.Equal(AbiError.InvalidArg, vol.Write("bad.bin", null!, 0, 0));
            Assert.Equal(AbiError.InvalidArg, vol.Write("bad.bin", source, -1, 1));
            Assert.Equal(AbiError.InvalidArg, vol.Write("bad.bin", source, 0, -1));
            Assert.Equal(AbiError.InvalidArg, vol.Write("bad.bin", source, 4, 3));
            Assert.Equal(AbiError.InvalidArg, vol.Write("bad.bin", source, int.MaxValue, 1));
            Assert.False(vol.Exists("bad.bin"));
        }

        [Fact]
        public void FlashVolume_OverwriteNetDeltaQuotaAndNonCorruptionOnStorageFull()
        {
            var vol = new FlashVolume(100);
            byte[] fileA = new byte[60];
            byte[] fileB = new byte[40];
            for (int i = 0; i < fileB.Length; i++)
            {
                fileB[i] = (byte)(i + 1);
            }

            Assert.Equal(AbiError.Ok, vol.Write("a.bin", fileA));
            Assert.Equal(AbiError.Ok, vol.Write("b.bin", fileB));
            Assert.Equal(100, vol.UsedBytes);

            // Adding a new non-empty file fails at 100% quota.
            Assert.Equal(AbiError.StorageFull, vol.Write("c.bin", new byte[] { 1 }));
            Assert.Equal(2, vol.FileCount);
            Assert.Equal(100, vol.UsedBytes);

            // Overwriting existing file at 100% quota with same or smaller size succeeds.
            byte[] fileANew = new byte[60];
            fileANew[0] = 0xAA;
            Assert.Equal(AbiError.Ok, vol.Write("a.bin", fileANew));
            Assert.Equal(100, vol.UsedBytes);
            Assert.Equal(AbiError.Ok, vol.Read("a.bin", out byte[] aRead));
            Assert.Equal(0xAA, aRead[0]);

            Assert.Equal(AbiError.Ok, vol.Write("a.bin", new byte[50]));
            Assert.Equal(90, vol.UsedBytes);

            // Attempting to grow b.bin beyond remaining net quota (90 - 40 + 51 = 101 > 100)
            // must return StorageFull and leave b.bin untouched.
            byte[] oversizedB = new byte[51];
            Assert.Equal(AbiError.StorageFull, vol.Write("b.bin", oversizedB));
            Assert.Equal(90, vol.UsedBytes);
            Assert.Equal(AbiError.Ok, vol.Read("b.bin", out byte[] bRead));
            Assert.Equal(fileB, bRead);

            // Growing b.bin to exactly 50 bytes (90 - 40 + 50 = 100) succeeds.
            Assert.Equal(AbiError.Ok, vol.Write("b.bin", new byte[50]));
            Assert.Equal(100, vol.UsedBytes);

            vol.Clear();
            Assert.Equal(0, vol.FileCount);
            Assert.Equal(0, vol.UsedBytes);
            Assert.Equal(AbiError.Ok, vol.Write("after_clear.bin", new byte[100]));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\t")]
        [InlineData("/leading.txt")]
        [InlineData("\\leading.txt")]
        [InlineData("trailing/")]
        [InlineData("trailing\\")]
        [InlineData("a//b.txt")]
        [InlineData("a\\\\b.txt")]
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("./a.txt")]
        [InlineData("../a.txt")]
        [InlineData("a/./b.txt")]
        [InlineData("a/../b.txt")]
        [InlineData("a/..")]
        [InlineData("trailingdot.")]
        [InlineData("trailingspace ")]
        [InlineData("dir./file.txt")]
        [InlineData("dir /file.txt")]
        [InlineData("C:/foo.txt")]
        [InlineData("file:stream")]
        [InlineData("bad\0name")]
        [InlineData("bad\nname")]
        [InlineData("bad\rname")]
        [InlineData("bad\tname")]
        [InlineData("bad\x1Fname")]
        [InlineData("bad\x7Fname")]
        [InlineData("wild*card")]
        [InlineData("what?txt")]
        [InlineData("quote\"txt")]
        [InlineData("lt<txt")]
        [InlineData("gt>txt")]
        [InlineData("pipe|txt")]
        [InlineData("brace{txt")]
        [InlineData("brace}txt")]
        [InlineData("eq=txt")]
        [InlineData("dir/{sub}/file.txt")]
        [InlineData(" foo.txt")]
        [InlineData("a/ b.txt")]
        [InlineData("\u00A0foo.txt")]
        [InlineData("CON")]
        [InlineData("prn")]
        [InlineData("Aux")]
        [InlineData("nul.txt")]
        [InlineData("sub/COM1.bin")]
        [InlineData("sub/com9")]
        [InlineData("LPT1.cfg")]
        [InlineData("LPT9")]
        public void FlashVolume_RejectsInvalidAndTraversalPaths(string? invalidPath)
        {
            Assert.False(FlashVolume.TryNormalizePath(invalidPath, out string normalized));
            Assert.Equal(string.Empty, normalized);

            var vol = new FlashVolume();
            Assert.Equal(AbiError.InvalidArg, vol.Write(invalidPath!, new byte[] { 1 }));
            Assert.Equal(AbiError.InvalidArg, vol.Read(invalidPath!, out byte[] data));
            Assert.Empty(data);
            Assert.Equal(AbiError.InvalidArg, vol.Delete(invalidPath!));
            Assert.False(vol.Exists(invalidPath!));
        }

        [Fact]
        public void FlashVolume_PathMaxBytesAndNormalizationAndCaseSensitivity()
        {
            string maxAscii = new string('a', FlashVolume.MaxPathBytes);
            Assert.True(FlashVolume.TryNormalizePath(maxAscii, out string normMax));
            Assert.Equal(maxAscii, normMax);

            string overAscii = new string('a', FlashVolume.MaxPathBytes + 1);
            Assert.False(FlashVolume.TryNormalizePath(overAscii, out _));

            // Multi-byte UTF-8: 86 chars * 3 bytes = 258 bytes > 256 despite string.Length == 86
            string overUtf8 = new string('€', 86);
            Assert.False(FlashVolume.TryNormalizePath(overUtf8, out _));

            string exactUtf8 = new string('€', 85) + "a"; // 255 + 1 = 256 bytes
            Assert.True(FlashVolume.TryNormalizePath(exactUtf8, out _));

            Assert.True(FlashVolume.TryNormalizePath("dir\\sub\\log.txt", out string normalizedSlash));
            Assert.Equal("dir/sub/log.txt", normalizedSlash);

            // Non-reserved names near Windows device names remain valid
            Assert.True(FlashVolume.TryNormalizePath("CONSOLE.txt", out _));
            Assert.True(FlashVolume.TryNormalizePath("COM0.bin", out _));
            Assert.True(FlashVolume.TryNormalizePath("COM10.bin", out _));
            Assert.True(FlashVolume.TryNormalizePath("LPT0.txt", out _));
            Assert.True(FlashVolume.TryNormalizePath(".hidden", out _));

            // Case-sensitive Ordinal storage
            var vol = new FlashVolume();
            Assert.Equal(AbiError.Ok, vol.Write("Log.txt", new byte[] { 1 }));
            Assert.Equal(AbiError.Ok, vol.Write("log.txt", new byte[] { 2, 3 }));
            Assert.Equal(2, vol.FileCount);
            Assert.Equal(AbiError.Ok, vol.Read("Log.txt", out byte[] upper));
            Assert.Equal(AbiError.Ok, vol.Read("log.txt", out byte[] lower));
            Assert.Equal(new byte[] { 1 }, upper);
            Assert.Equal(new byte[] { 2, 3 }, lower);
        }

        [Fact]
        public void FlashVolume_ListJsonDeterministicOrderingAndEscaping()
        {
            var vol = new FlashVolume();
            Assert.Equal("[]", vol.ListJson());

            vol.Write("dir\\b.bin", new byte[4]);
            vol.Write("a.log", new byte[12]);
            vol.Write("A.log", new byte[1]);
            vol.Write("dir/α.dat", new byte[2]);

            // Ordinal order: "A.log", "a.log", "dir/b.bin", "dir/α.dat"
            Assert.Equal(
                "[{\"name\":\"A.log\",\"size\":1},{\"name\":\"a.log\",\"size\":12},{\"name\":\"dir/b.bin\",\"size\":4},{\"name\":\"dir/α.dat\",\"size\":2}]",
                vol.ListJson());

            // Verify RFC 8259 string escaper directly
            string escaped = FlashVolume.EscapeJsonString("a\"b\\c\b\f\n\r\t\x01Ω");
            Assert.Equal("a\\\"b\\\\c\\b\\f\\n\\r\\t\\u0001Ω", escaped);
        }

        [Fact]
        public void FlashVolume_ExportAndImportBase64RoundTripAndErrors()
        {
            var src = new FlashVolume(256);
            src.Write("z.bin", new byte[] { 0, 1, 255, 128 });
            src.Write("a/empty.dat", Array.Empty<byte>());
            src.Write("a/msg.txt", Encoding.UTF8.GetBytes("hello kFSW"));

            IReadOnlyList<KeyValuePair<string, string>> exported = src.ExportBase64();
            Assert.Equal(3, exported.Count);
            Assert.Equal("a/empty.dat", exported[0].Key);
            Assert.Equal(string.Empty, exported[0].Value);
            Assert.Equal("a/msg.txt", exported[1].Key);
            Assert.Equal("z.bin", exported[2].Key);

            var dst = new FlashVolume(256);
            foreach (KeyValuePair<string, string> entry in exported)
            {
                Assert.True(dst.TryImportBase64(entry.Key, entry.Value, out AbiError importErr));
                Assert.Equal(AbiError.Ok, importErr);
            }

            Assert.Equal(src.ListJson(), dst.ListJson());
            Assert.Equal(AbiError.Ok, dst.Read("z.bin", out byte[] zBytes));
            Assert.Equal(new byte[] { 0, 1, 255, 128 }, zBytes);

            // Invalid Base64 and invalid paths
            Assert.False(dst.TryImportBase64("bad.bin", "not-valid-base64!!!", out AbiError b64Err));
            Assert.Equal(AbiError.InvalidArg, b64Err);

            Assert.False(dst.TryImportBase64("../escape", "AQID", out AbiError pathErr));
            Assert.Equal(AbiError.InvalidArg, pathErr);

            Assert.False(dst.TryImportBase64("null.bin", null!, out AbiError nullErr));
            Assert.Equal(AbiError.InvalidArg, nullErr);

            // Quota exceeded on import
            var tiny = new FlashVolume(2);
            Assert.False(tiny.TryImportBase64("big.bin", Convert.ToBase64String(new byte[] { 1, 2, 3 }), out AbiError fullErr));
            Assert.Equal(AbiError.StorageFull, fullErr);
            Assert.Equal(0, tiny.FileCount);

            // Oversized Base64 rejected pre-decode with StorageFull (including huge whitespace-padded string)
            string oversizedB64 = Convert.ToBase64String(new byte[1024]);
            Assert.False(tiny.TryImportBase64("huge.bin", oversizedB64, out AbiError oversizedErr));
            Assert.Equal(AbiError.StorageFull, oversizedErr);

            string hugeWhitespacePadded = new string(' ', 64 * 1024) + Convert.ToBase64String(new byte[16]);
            Assert.False(tiny.TryImportBase64("ws_huge.bin", hugeWhitespacePadded, out AbiError wsErr));
            Assert.Equal(AbiError.StorageFull, wsErr);

            // Zero-quota volume rejects non-empty Base64 cleanly
            var zeroVol = new FlashVolume(0);
            Assert.False(zeroVol.TryImportBase64("z.bin", "AQ==", out AbiError zeroErr));
            Assert.Equal(AbiError.StorageFull, zeroErr);
            // Valid whitespace-formatted Base64 within quota still imports cleanly
            var wsVol = new FlashVolume(16);
            Assert.True(wsVol.TryImportBase64("ws_ok.bin", "AQ ID\r\nBA==", out AbiError wsOkErr));
            Assert.Equal(AbiError.Ok, wsOkErr);
            Assert.Equal(AbiError.Ok, wsVol.Read("ws_ok.bin", out byte[] wsOkBytes));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, wsOkBytes);
        }

        // =====================================================================
        // IpcRouter Tests
        // =====================================================================

        [Fact]
        public void IpcRouter_ConstructorValidation()
        {
            var router = new IpcRouter();
            Assert.Equal(IpcRouter.DefaultMaxQueueDepth, router.MaxQueueDepth);
            Assert.Equal(IpcRouter.DefaultMaxPayloadBytes, router.MaxPayloadBytes);

            Assert.Throws<ArgumentOutOfRangeException>(() => new IpcRouter(0, 100));
            Assert.Throws<ArgumentOutOfRangeException>(() => new IpcRouter(-1, 100));
            Assert.Throws<ArgumentOutOfRangeException>(() => new IpcRouter(1, -1));
        }

        [Fact]
        public void IpcRouter_WiredSameVesselAndCrossVesselRadioDelivery()
        {
            var router = new IpcRouter();
            Guid vesselA = Guid.NewGuid();
            Guid vesselB = Guid.NewGuid();

            router.RegisterCore(1, vesselA, "GNC");
            router.RegisterCore(2, vesselA, "NAV");
            router.RegisterCore(3, vesselB, "SAT");

            // Same-vessel wired bus works even if radio reachability returns false or is null
            Assert.Equal(
                AbiError.Ok,
                router.Send(1, "nav", 7, new byte[] { 1, 2, 3 }, (_, _) => false));
            Assert.Equal(1, router.GetQueuedCount(2));
            Assert.Equal(0, router.GetQueuedCount(1));
            Assert.Equal(0, router.GetQueuedCount(3));

            // Cross-vessel fails with NotFound when CommNet reachability is absent or false
            Assert.Equal(
                AbiError.NotFound,
                router.Send(1, "SAT", 8, new byte[] { 9 }, null));
            Assert.Equal(
                AbiError.NotFound,
                router.Send(1, "SAT", 8, new byte[] { 9 }, (src, dst) => false));
            Assert.Equal(0, router.GetQueuedCount(3));

            // Cross-vessel succeeds when CommNet reachability returns true
            Assert.Equal(
                AbiError.Ok,
                router.Send(1, "sat", 8, new byte[] { 9, 10 }, (src, dst) => src == vesselA && dst == vesselB));
            Assert.Equal(1, router.GetQueuedCount(3));

            Assert.True(router.TryDequeue(3, out IpcMessage? msg));
            Assert.NotNull(msg);
            Assert.Equal("GNC", msg!.SenderTag);
            Assert.Equal(8u, msg.Channel);
            Assert.Equal(new byte[] { 9, 10 }, msg.Payload);
        }

        [Fact]
        public void IpcRouter_BroadcastSelfExclusionDisabledCoresAndDefensiveClone()
        {
            var router = new IpcRouter();
            Guid vesselA = Guid.NewGuid();
            Guid vesselB = Guid.NewGuid();

            router.RegisterCore(10, vesselA, "MAIN", enabled: true);
            router.RegisterCore(20, vesselA, "AUX", enabled: true);
            router.RegisterCore(30, vesselA, "OFF", enabled: false);
            router.RegisterCore(40, vesselB, "REMOTE", enabled: true);

            byte[] payload = { 42, 43, 44 };
            // Broadcast ("") to same vessel + reachable cross-vessel? Here radio is false so only core 20 receives.
            Assert.Equal(AbiError.Ok, router.Send(10, "", 3, payload, (_, _) => false));

            // Mutate caller payload after send
            payload[0] = 99;

            Assert.Equal(0, router.GetQueuedCount(10)); // self excluded
            Assert.Equal(1, router.GetQueuedCount(20)); // enabled same-vessel received
            Assert.Equal(0, router.GetQueuedCount(30)); // disabled ignored
            Assert.Equal(0, router.GetQueuedCount(40)); // unreachable ignored

            Assert.True(router.TryPeek(20, out IpcMessage? peeked));
            Assert.Equal(new byte[] { 42, 43, 44 }, peeked!.Payload);
            // Mutate returned copy
            peeked.Payload[0] = 77;
            Assert.True(router.TryDequeue(20, out IpcMessage? dequeued));
            Assert.Equal(new byte[] { 42, 43, 44 }, dequeued!.Payload);

            // Re-enable core 30 via UpdateCore and test targeted delivery
            router.UpdateCore(30, vesselA, "OFF", enabled: true);
            Assert.Equal(AbiError.Ok, router.Send(10, "off", 5, new byte[] { 7 }));
            Assert.Equal(1, router.GetQueuedCount(30));

            // Disabled sender cannot send
            router.UpdateCore(10, vesselA, "MAIN", enabled: false);
            Assert.Equal(AbiError.InvalidArg, router.Send(10, "AUX", 1, new byte[] { 1 }));
        }

        [Fact]
        public void IpcRouter_BoundedQueueStorageFullAndBroadcastPartialDelivery()
        {
            var router = new IpcRouter(maxQueueDepth: 2, maxPayloadBytes: 16);
            Guid vessel = Guid.NewGuid();

            router.RegisterCore(1, vessel, "TX");
            router.RegisterCore(2, vessel, "RX1");
            router.RegisterCore(3, vessel, "RX2");

            // Fill RX1 queue to depth 2
            Assert.Equal(AbiError.Ok, router.Send(1, "RX1", 1, new byte[] { 1 }));
            Assert.Equal(AbiError.Ok, router.Send(1, "RX1", 1, new byte[] { 2 }));
            Assert.Equal(2, router.GetQueuedCount(2));

            // Targeted send to full RX1 returns StorageFull
            Assert.Equal(AbiError.StorageFull, router.Send(1, "RX1", 1, new byte[] { 3 }));
            Assert.Equal(2, router.GetQueuedCount(2));

            // Broadcast skips full RX1 and succeeds for RX2
            Assert.Equal(AbiError.Ok, router.Send(1, null, 2, new byte[] { 4 }));
            Assert.Equal(2, router.GetQueuedCount(2));
            Assert.Equal(1, router.GetQueuedCount(3));

            // Fill RX2, then broadcast fails with StorageFull since all reachable targets are full
            Assert.Equal(AbiError.Ok, router.Send(1, "RX2", 2, new byte[] { 5 }));
            Assert.Equal(AbiError.StorageFull, router.Send(1, "", 3, new byte[] { 6 }));
        }

        [Fact]
        public void IpcRouter_InputValidationAndMaxPayloadAndMaxTag()
        {
            var router = new IpcRouter(maxQueueDepth: 8, maxPayloadBytes: 4);
            Guid vessel = Guid.NewGuid();
            router.RegisterCore(1, vessel, "A");
            router.RegisterCore(2, vessel, "B");

            byte[] data = { 10, 20, 30, 40, 50 };

            // Unregistered sender
            Assert.Equal(AbiError.InvalidArg, router.Send(999, "B", 1, new byte[] { 1 }));

            // Null / bad slice / oversized payload
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B", 1, null!));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B", 1, null!, 0, 0));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B", 1, data, -1, 1));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B", 1, data, 0, -1));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B", 1, data, 3, 3));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B", 1, data, int.MaxValue, 1));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B", 1, data, 0, 5)); // > maxPayloadBytes (4)

            // Valid exact max slice
            Assert.Equal(AbiError.Ok, router.Send(1, "B", 1, data, 1, 4));
            Assert.True(router.TryDequeue(2, out IpcMessage? sliceMsg));
            Assert.Equal(new byte[] { 20, 30, 40, 50 }, sliceMsg!.Payload);

            // Invalid target tags (control chars, ConfigNode structural chars, //, or > 64 UTF-8 bytes)
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B\0", 1, new byte[] { 1 }));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B\n", 1, new byte[] { 1 }));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B{1}", 1, new byte[] { 1 }));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B}", 1, new byte[] { 1 }));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B=1", 1, new byte[] { 1 }));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "B//C", 1, new byte[] { 1 }));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, new string('x', IpcRouter.MaxTagBytes + 1), 1, new byte[] { 1 }));

            // NormalizeStoredTag strips/sanitizes {, }, =, and // so ConfigNode .sfs never corrupts
            Assert.Equal("GNC1", IpcRouter.NormalizeStoredTag("GNC{1}="));
            Assert.Equal("NAV/MAIN", IpcRouter.NormalizeStoredTag("NAV//MAIN"));
            Assert.Equal("A/B", IpcRouter.NormalizeStoredTag("A/{=}//B"));
            Assert.Equal(string.Empty, IpcRouter.NormalizeStoredTag("{=}"));

            router.RegisterCore(4, vessel, "NAV{1}=//CORE");
            Assert.Equal(AbiError.Ok, router.Send(4, "B", 1, new byte[] { 2 }));
            Assert.True(router.TryDequeue(2, out IpcMessage? sanitizedSenderMsg));
            Assert.Equal("NAV1/CORE", sanitizedSenderMsg!.SenderTag);

            // Oversized sender CpuTag is safely clamped on register without breaking UTF-8/surrogates
            string oversizedSenderTag = new string('é', 40); // 80 UTF-8 bytes -> clamped <= 64 bytes
            router.RegisterCore(3, vessel, " \t" + oversizedSenderTag + "\n ");
            Assert.Equal(AbiError.Ok, router.Send(3, "B", 1, new byte[] { 1 }));
            Assert.True(router.TryDequeue(2, out IpcMessage? clampedMsg));
            Assert.True(Encoding.UTF8.GetByteCount(clampedMsg!.SenderTag) <= IpcRouter.MaxTagBytes);
            Assert.True(clampedMsg.SenderTag.Length > 0);
        }

        [Fact]
        public void IpcRouter_ReceiveIntoBufferTooSmallPreservesFifoAndDistinguishesZeroBytePayload()
        {
            var router = new IpcRouter();
            Guid vessel = Guid.NewGuid();
            router.RegisterCore(1, vessel, "   "); // empty trimmed tag -> falls back to "cpu_1"
            router.RegisterCore(2, vessel, "RX");

            byte[] senderBuf = new byte[32];
            byte[] dataBuf = new byte[32];

            // Empty queue returns 0 with senderLen == 0 and channel == 0
            Assert.Equal(0, router.ReceiveInto(2, senderBuf, 0, senderBuf.Length, out int emptySenderLen, out uint emptyChan, dataBuf, 0, dataBuf.Length));
            Assert.Equal(0, emptySenderLen);
            Assert.Equal(0u, emptyChan);

            // Unregistered receiver also returns 0 with senderLen == 0
            Assert.Equal(0, router.ReceiveInto(999, senderBuf, 0, senderBuf.Length, out int unregSenderLen, out uint unregChan, dataBuf, 0, dataBuf.Length));
            Assert.Equal(0, unregSenderLen);
            Assert.Equal(0u, unregChan);

            // Enqueue 0-byte payload followed by 5-byte payload
            Assert.Equal(AbiError.Ok, router.Send(1, "RX", 42, Array.Empty<byte>()));
            Assert.Equal(AbiError.Ok, router.Send(1, "RX", 43, new byte[] { 11, 22, 33, 44, 55 }));
            Assert.Equal(2, router.GetQueuedCount(2));

            // 1) Too-small sender buffer (cpu_1 is 5 bytes, give cap 4) must NOT drop head message
            Assert.Equal(
                (int)AbiError.BufferTooSmall,
                router.ReceiveInto(2, senderBuf, 0, 4, out int sLen1, out uint ch1, dataBuf, 0, 32));
            Assert.Equal(0, sLen1);
            Assert.Equal(0u, ch1);
            Assert.Equal(2, router.GetQueuedCount(2));

            // 2) Receive 0-byte payload cleanly: rc == 0, senderLen == 5 ("cpu_1"), channel == 42
            Assert.Equal(
                0,
                router.ReceiveInto(2, senderBuf, 2, 10, out int sLenZero, out uint chZero, dataBuf, 0, 0));
            Assert.Equal(5, sLenZero);
            Assert.Equal(42u, chZero);
            Assert.Equal("cpu_1", Encoding.UTF8.GetString(senderBuf, 2, sLenZero));
            Assert.Equal(1, router.GetQueuedCount(2));

            // 3) Too-small data buffer (5 bytes needed, give cap 4) must NOT drop second message
            Assert.Equal(
                (int)AbiError.BufferTooSmall,
                router.ReceiveInto(2, senderBuf, 0, 32, out int sLen2, out uint ch2, dataBuf, 0, 4));
            Assert.Equal(0, sLen2);
            Assert.Equal(0u, ch2);
            Assert.Equal(1, router.GetQueuedCount(2));

            // 4) Invalid buffer args return InvalidArg without dropping head message
            Assert.Equal(
                (int)AbiError.InvalidArg,
                router.ReceiveInto(2, null!, 0, 10, out _, out _, dataBuf, 0, 10));
            Assert.Equal(
                (int)AbiError.InvalidArg,
                router.ReceiveInto(2, senderBuf, 0, 10, out _, out _, dataBuf, 30, 5));
            Assert.Equal(1, router.GetQueuedCount(2));

            // 5) Succeed with sufficient buffers at non-zero offsets
            Assert.Equal(
                5,
                router.ReceiveInto(2, senderBuf, 4, 16, out int sLenOk, out uint chOk, dataBuf, 3, 16));
            Assert.Equal(5, sLenOk);
            Assert.Equal(43u, chOk);
            Assert.Equal("cpu_1", Encoding.UTF8.GetString(senderBuf, 4, sLenOk));
            Assert.Equal(new byte[] { 11, 22, 33, 44, 55 }, new byte[] { dataBuf[3], dataBuf[4], dataBuf[5], dataBuf[6], dataBuf[7] });
            Assert.Equal(0, router.GetQueuedCount(2));
        }

        [Fact]
        public void IpcRouter_UnregisterAndClearDropQueues()
        {
            var router = new IpcRouter();
            Guid vessel = Guid.NewGuid();
            router.RegisterCore(1, vessel, "A");
            router.RegisterCore(2, vessel, "B");
            router.RegisterCore(3, vessel, "C");

            Assert.Equal(AbiError.Ok, router.Send(1, "", 1, new byte[] { 1, 2 }));
            Assert.Equal(1, router.GetQueuedCount(2));
            Assert.Equal(1, router.GetQueuedCount(3));

            router.UnregisterCore(2);
            Assert.Equal(0, router.GetQueuedCount(2));
            Assert.False(router.TryPeek(2, out _));
            Assert.Equal(1, router.GetQueuedCount(3));

            // Re-registering core 2 starts with an empty queue
            router.RegisterCore(2, vessel, "B");
            Assert.Equal(0, router.GetQueuedCount(2));

            router.Clear();
            Assert.Equal(0, router.GetQueuedCount(3));
            Assert.Equal(AbiError.InvalidArg, router.Send(1, "C", 1, new byte[] { 1 }));
        }

        [Fact]
        public void IpcRouter_GuidEmptyCoresAreNotWiredSameVessel()
        {
            var router = new IpcRouter();
            router.RegisterCore(1, Guid.Empty, "INIT_A");
            router.RegisterCore(2, Guid.Empty, "INIT_B");

            // Two Guid.Empty cores must NOT treat Guid.Empty == Guid.Empty as wired same-vessel reachability
            Assert.Equal(AbiError.NotFound, router.Send(1, "INIT_B", 1, new byte[] { 1, 2 }));
            Assert.Equal(AbiError.NotFound, router.Send(1, "", 1, new byte[] { 1, 2 }));
            Assert.Equal(0, router.GetQueuedCount(2));

            // Even with a reachability delegate that rejects Guid.Empty (real CommNet behavior)
            Assert.Equal(
                AbiError.NotFound,
                router.Send(1, "INIT_B", 1, new byte[] { 1 }, (src, dst) => src != Guid.Empty && dst != Guid.Empty));
            Assert.Equal(0, router.GetQueuedCount(2));
        }
    }
}
