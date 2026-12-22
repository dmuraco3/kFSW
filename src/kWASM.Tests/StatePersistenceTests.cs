using System;
using kFSW.Core;
using Xunit;

namespace kWASM.Tests
{
    public sealed class StatePersistenceTests
    {
        [Theory]
        [InlineData(true, VmState.Idle, SaveAction.MetadataOnly)]
        [InlineData(true, VmState.Running, SaveAction.MetadataOnly)]
        [InlineData(true, VmState.Paused, SaveAction.MetadataOnly)]
        [InlineData(true, VmState.Brownout, SaveAction.MetadataOnly)]
        [InlineData(true, VmState.Faulted, SaveAction.MetadataOnly)]
        [InlineData(false, VmState.Idle, SaveAction.MetadataOnly)]
        [InlineData(false, VmState.Running, SaveAction.SaveLiveVm)]
        [InlineData(false, VmState.Paused, SaveAction.SaveLiveVm)]
        [InlineData(false, VmState.Brownout, SaveAction.SaveLiveVm)]
        [InlineData(false, VmState.Faulted, SaveAction.UseCachedOnly)]
        public void GetSaveAction_FollowsEditorAndVmStatePolicy(bool isEditorScene, VmState state, SaveAction expected)
        {
            Assert.Equal(expected, StatePersistence.GetSaveAction(isEditorScene, state));
        }

        [Fact]
        public void EncodeStateBase64_RoundTripsAndIsNewlineFree()
        {
            // Empty payload encodes to empty string.
            Assert.True(StatePersistence.EncodeStateBase64(Array.Empty<byte>(), 0, out string emptyEncoded));
            Assert.Equal(string.Empty, emptyEncoded);

            // Binary byte ramp round-trips cleanly.
            byte[] ramp = new byte[256];
            for (int i = 0; i < ramp.Length; i++)
            {
                ramp[i] = (byte)i;
            }

            Assert.True(StatePersistence.EncodeStateBase64(ramp, ramp.Length, out string rampEncoded));
            Assert.DoesNotContain("\r", rampEncoded);
            Assert.DoesNotContain("\n", rampEncoded);
            Assert.True(StatePersistence.TryDecodeStateBase64(rampEncoded, out byte[] rampDecoded, out string rampErr), rampErr);
            Assert.Equal(ramp, rampDecoded);

            // Sub-slice encoding honors length rather than buffer.Length.
            Assert.True(StatePersistence.EncodeStateBase64(ramp, 10, out string sliceEncoded));
            Assert.True(StatePersistence.TryDecodeStateBase64(sliceEncoded, out byte[] sliceDecoded, out string sliceErr), sliceErr);
            Assert.Equal(10, sliceDecoded.Length);
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(ramp[i], sliceDecoded[i]);
            }

            // Maximum allowed payload (256 KiB) encodes without line breaks and within MaxStateBase64Length.
            byte[] maxPayload = new byte[StatePersistence.MaxStatePayloadBytes];
            for (int i = 0; i < maxPayload.Length; i++)
            {
                maxPayload[i] = (byte)(i * 31 + 7);
            }

            Assert.True(StatePersistence.EncodeStateBase64(maxPayload, maxPayload.Length, out string maxEncoded));
            Assert.Equal(StatePersistence.MaxStateBase64Length, maxEncoded.Length);
            Assert.DoesNotContain("\r", maxEncoded);
            Assert.DoesNotContain("\n", maxEncoded);
            Assert.True(StatePersistence.TryDecodeStateBase64(maxEncoded, out byte[] maxDecoded, out string maxErr), maxErr);
            Assert.Equal(maxPayload, maxDecoded);
        }

        [Fact]
        public void EncodeStateBase64_RejectsInvalidArguments()
        {
            Assert.False(StatePersistence.EncodeStateBase64(null, 0, out string b64));
            Assert.Equal(string.Empty, b64);

            Assert.False(StatePersistence.EncodeStateBase64(new byte[16], -1, out b64));
            Assert.Equal(string.Empty, b64);

            Assert.False(StatePersistence.EncodeStateBase64(new byte[16], 17, out b64));
            Assert.Equal(string.Empty, b64);

            byte[] oversized = new byte[StatePersistence.MaxStatePayloadBytes + 1];
            Assert.False(StatePersistence.EncodeStateBase64(oversized, oversized.Length, out b64));
            Assert.Equal(string.Empty, b64);
        }

        [Fact]
        public void TryDecodeStateBase64_RejectsNullEmptyOversizedInvalidAndWhitespace()
        {
            Assert.False(StatePersistence.TryDecodeStateBase64(null, out byte[] bytes, out string err));
            Assert.Empty(bytes);
            Assert.NotEmpty(err);

            Assert.False(StatePersistence.TryDecodeStateBase64(string.Empty, out bytes, out err));
            Assert.Empty(bytes);

            string tooLong = new string('A', StatePersistence.MaxStateBase64Length + 4);
            Assert.False(StatePersistence.TryDecodeStateBase64(tooLong, out bytes, out err));
            Assert.Empty(bytes);

            Assert.False(StatePersistence.TryDecodeStateBase64("not!valid!base64", out bytes, out err));
            Assert.Empty(bytes);

            // Whitespace and newlines are rejected so ConfigNode payloads remain strictly single-line.
            Assert.False(StatePersistence.TryDecodeStateBase64("AAAA\nBBBB", out bytes, out err));
            Assert.Empty(bytes);
            Assert.False(StatePersistence.TryDecodeStateBase64("AAAA\r\nBBBB", out bytes, out err));
            Assert.Empty(bytes);
            Assert.False(StatePersistence.TryDecodeStateBase64("AAAA BBBB", out bytes, out err));
            Assert.Empty(bytes);
            Assert.False(StatePersistence.TryDecodeStateBase64("AAAA\tBBBB", out bytes, out err));
            Assert.Empty(bytes);
            Assert.False(StatePersistence.TryDecodeStateBase64("AAAA\u00A0BBBB", out bytes, out err));
            Assert.Empty(bytes);

            // MaxStateBase64Length with no '=' padding decodes to 262,146 bytes (> MaxStatePayloadBytes = 262,144).
            string decodedOversized = new string('A', StatePersistence.MaxStateBase64Length);
            Assert.False(StatePersistence.TryDecodeStateBase64(decodedOversized, out bytes, out err));
            Assert.Empty(bytes);
            Assert.Contains("exceeds", err, StringComparison.OrdinalIgnoreCase);

            // Single '=' padding decodes to 262,145 bytes (still > MaxStatePayloadBytes).
            string decodedOneByteOver = new string('A', StatePersistence.MaxStateBase64Length - 1) + "=";
            Assert.False(StatePersistence.TryDecodeStateBase64(decodedOneByteOver, out bytes, out err));
            Assert.Empty(bytes);
        }

        [Fact]
        public void FormatAndTryParseVmState_HandlesAllValidAndInvalidInputs()
        {
            Assert.Equal("IDLE", StatePersistence.FormatVmState(VmState.Idle));
            Assert.Equal("RUNNING", StatePersistence.FormatVmState(VmState.Running));
            Assert.Equal("PAUSED", StatePersistence.FormatVmState(VmState.Paused));
            Assert.Equal("FAULTED", StatePersistence.FormatVmState(VmState.Faulted));
            Assert.Equal("BROWNOUT", StatePersistence.FormatVmState(VmState.Brownout));

            Assert.True(StatePersistence.TryParseVmState("idle", out VmState parsed));
            Assert.Equal(VmState.Idle, parsed);
            Assert.True(StatePersistence.TryParseVmState("  Running ", out parsed));
            Assert.Equal(VmState.Running, parsed);
            Assert.True(StatePersistence.TryParseVmState("PAUSED", out parsed));
            Assert.Equal(VmState.Paused, parsed);
            Assert.True(StatePersistence.TryParseVmState("Faulted", out parsed));
            Assert.Equal(VmState.Faulted, parsed);
            Assert.True(StatePersistence.TryParseVmState("brownout", out parsed));
            Assert.Equal(VmState.Brownout, parsed);

            Assert.False(StatePersistence.TryParseVmState(null, out parsed));
            Assert.Equal(VmState.Idle, parsed);
            Assert.False(StatePersistence.TryParseVmState("", out parsed));
            Assert.False(StatePersistence.TryParseVmState("UNKNOWN", out parsed));
            Assert.False(StatePersistence.TryParseVmState("1", out parsed));
        }

        [Fact]
        public void TryParseSchemaVersion_ValidatesCanonicalUnsignedIntegers()
        {
            Assert.True(StatePersistence.TryParseSchemaVersion("0", out uint ver));
            Assert.Equal(0u, ver);

            Assert.True(StatePersistence.TryParseSchemaVersion("1", out ver));
            Assert.Equal(1u, ver);

            Assert.True(StatePersistence.TryParseSchemaVersion(" 42 ", out ver));
            Assert.Equal(42u, ver);

            Assert.True(StatePersistence.TryParseSchemaVersion(uint.MaxValue.ToString(), out ver));
            Assert.Equal(uint.MaxValue, ver);

            Assert.False(StatePersistence.TryParseSchemaVersion(null, out ver));
            Assert.Equal(0u, ver);
            Assert.False(StatePersistence.TryParseSchemaVersion("", out _));
            Assert.False(StatePersistence.TryParseSchemaVersion("-1", out _));
            Assert.False(StatePersistence.TryParseSchemaVersion("+1", out _));
            Assert.False(StatePersistence.TryParseSchemaVersion("1.0", out _));
            Assert.False(StatePersistence.TryParseSchemaVersion("abc", out _));
            Assert.False(StatePersistence.TryParseSchemaVersion("4294967296", out _));
        }

        [Fact]
        public void SanitizeConfigNodeValue_EscapesDelimitersCommentsControlCharsAndSurrogates()
        {
            Assert.Equal(string.Empty, StatePersistence.SanitizeConfigNodeValue(null, 64));
            Assert.Equal(string.Empty, StatePersistence.SanitizeConfigNodeValue(string.Empty, 64));
            Assert.Equal(string.Empty, StatePersistence.SanitizeConfigNodeValue("abc", 0));
            Assert.Equal(string.Empty, StatePersistence.SanitizeConfigNodeValue("abc", -5));

            // Braces, whitespace control chars, and C0 control chars.
            Assert.Equal("(a) b c d", StatePersistence.SanitizeConfigNodeValue("{a}\rb\nc\t\u0000\u0007\u001Fd", 64));

            // Double and triple slashes are separated so ConfigNode does not treat them as comments.
            Assert.Equal("/ /", StatePersistence.SanitizeConfigNodeValue("//", 64));
            Assert.Equal("/ / /", StatePersistence.SanitizeConfigNodeValue("///", 64));
            Assert.Equal("http:/ /example.com", StatePersistence.SanitizeConfigNodeValue("http://example.com", 64));
            Assert.Equal("/ /", StatePersistence.SanitizeConfigNodeValue("/\x07/", 64));

            // Slash expansion strictly respects maxChars.
            Assert.Equal("/", StatePersistence.SanitizeConfigNodeValue("//", 1));
            Assert.Equal("/", StatePersistence.SanitizeConfigNodeValue("//", 2));
            Assert.Equal("a/", StatePersistence.SanitizeConfigNodeValue("a//b", 3));
            Assert.Equal("a/ /", StatePersistence.SanitizeConfigNodeValue("a//b", 4));
            Assert.Equal("a/ /b", StatePersistence.SanitizeConfigNodeValue("a//b", 5));
            Assert.Equal("/ / /", StatePersistence.SanitizeConfigNodeValue("///a", 5));

            // UTF-16 surrogate pairs are never split at maxChars.
            const string rocket = "\uD83D\uDE80";
            Assert.Equal("ab" + rocket, StatePersistence.SanitizeConfigNodeValue("ab" + rocket, 4));
            Assert.Equal("ab", StatePersistence.SanitizeConfigNodeValue("ab" + rocket, 3));
            Assert.Equal("a/ /", StatePersistence.SanitizeConfigNodeValue("a//" + rocket, 5));
            Assert.Equal("a/ /" + rocket, StatePersistence.SanitizeConfigNodeValue("a//" + rocket, 6));
        }

        [Fact]
        public void FormatAndTryParseFaultKind_HandlesAllValidAndInvalidInputs()
        {
            Assert.Equal("faultKind", StatePersistence.KeyFaultKind);

            Assert.Equal("NONE", StatePersistence.FormatFaultKind(FaultKind.None));
            Assert.Equal("TRAP", StatePersistence.FormatFaultKind(FaultKind.Trap));
            Assert.Equal("OUT_OF_FUEL", StatePersistence.FormatFaultKind(FaultKind.OutOfFuel));
            Assert.Equal("BROWNOUT", StatePersistence.FormatFaultKind(FaultKind.Brownout));
            Assert.Equal("LOAD_ERROR", StatePersistence.FormatFaultKind(FaultKind.LoadError));
            Assert.Equal("RUNTIME_ERROR", StatePersistence.FormatFaultKind(FaultKind.RuntimeError));
            Assert.Equal("NONE", StatePersistence.FormatFaultKind((FaultKind)999));

            Assert.True(StatePersistence.TryParseFaultKind("none", out FaultKind kind));
            Assert.Equal(FaultKind.None, kind);
            Assert.True(StatePersistence.TryParseFaultKind("  Trap ", out kind));
            Assert.Equal(FaultKind.Trap, kind);
            Assert.True(StatePersistence.TryParseFaultKind("OUT_OF_FUEL", out kind));
            Assert.Equal(FaultKind.OutOfFuel, kind);
            Assert.True(StatePersistence.TryParseFaultKind("brownout", out kind));
            Assert.Equal(FaultKind.Brownout, kind);
            Assert.True(StatePersistence.TryParseFaultKind("Load_Error", out kind));
            Assert.Equal(FaultKind.LoadError, kind);
            Assert.True(StatePersistence.TryParseFaultKind("runtime_error", out kind));
            Assert.Equal(FaultKind.RuntimeError, kind);

            Assert.False(StatePersistence.TryParseFaultKind(null, out kind));
            Assert.Equal(FaultKind.None, kind);
            Assert.False(StatePersistence.TryParseFaultKind("", out kind));
            Assert.False(StatePersistence.TryParseFaultKind("UNKNOWN", out kind));
            Assert.False(StatePersistence.TryParseFaultKind("1", out kind));
        }
    }
}
