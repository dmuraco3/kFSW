using System;
using kFSW.Core;
using Xunit;

namespace kWASM.Tests
{
    public sealed class LogRingBufferTests
    {
        [Fact]
        public void InvalidCapacityThrows()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new LogRingBuffer(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new LogRingBuffer(-5));
        }

        [Fact]
        public void EmptyBufferStateAndBounds()
        {
            var ring = new LogRingBuffer(4);
            Assert.Equal(4, ring.Capacity);
            Assert.Equal(0, ring.Count);
            Assert.Equal(0u, ring.Version);
            Assert.False(ring.TryGetAt(0, out _));
            Assert.False(ring.TryGetAt(-1, out _));
            Assert.Equal(0, ring.CopyTo(new LogEntry[4]));
            Assert.Throws<ArgumentNullException>(() => ring.CopyTo(null!));
        }

        [Fact]
        public void AppendAndWrapAroundPreserveChronologicalOrder()
        {
            var ring = new LogRingBuffer(3);
            ring.Add(LogLevel.Info, "one", 1.0);
            ring.Add(LogLevel.Warn, "two", 2.0);
            ring.Add(LogLevel.Error, "three", 3.0);

            Assert.Equal(3, ring.Count);
            Assert.Equal(3u, ring.Version);
            Assert.True(ring.TryGetAt(0, out LogEntry first));
            Assert.Equal("one", first.Message);
            Assert.Equal(1u, first.Sequence);
            Assert.Equal(1.0, first.Met);
            Assert.Equal(LogLevel.Info, first.Level);

            // Wrap around and overwrite oldest entries.
            ring.Add(LogLevel.Debug, "four", 4.0);
            ring.Add(LogLevel.Host, null!, 5.0);

            Assert.Equal(3, ring.Count);
            Assert.Equal(5u, ring.Version);

            Assert.True(ring.TryGetAt(0, out LogEntry e0));
            Assert.True(ring.TryGetAt(1, out LogEntry e1));
            Assert.True(ring.TryGetAt(2, out LogEntry e2));
            Assert.False(ring.TryGetAt(3, out _));
            Assert.False(ring.TryGetAt(-1, out _));

            Assert.Equal("three", e0.Message);
            Assert.Equal(3u, e0.Sequence);
            Assert.Equal("four", e1.Message);
            Assert.Equal(4u, e1.Sequence);
            Assert.Equal(string.Empty, e2.Message);
            Assert.Equal(5u, e2.Sequence);
            Assert.Equal(LogLevel.Host, e2.Level);
            Assert.Equal(5.0, e2.Met);
        }

        [Fact]
        public void CopyToHandlesSmallerAndLargerDestinations()
        {
            var ring = new LogRingBuffer(4);
            ring.Add(LogLevel.Info, "a", 0.1);
            ring.Add(LogLevel.Info, "b", 0.2);
            ring.Add(LogLevel.Info, "c", 0.3);
            ring.Add(LogLevel.Info, "d", 0.4);
            ring.Add(LogLevel.Info, "e", 0.5);

            // Smaller destination gets the newest N entries in chronological order.
            var small = new LogEntry[2];
            int copiedSmall = ring.CopyTo(small);
            Assert.Equal(2, copiedSmall);
            Assert.Equal("d", small[0].Message);
            Assert.Equal("e", small[1].Message);

            // Larger destination gets all retained entries starting at index 0.
            var large = new LogEntry[6];
            int copiedLarge = ring.CopyTo(large);
            Assert.Equal(4, copiedLarge);
            Assert.Equal("b", large[0].Message);
            Assert.Equal("c", large[1].Message);
            Assert.Equal("d", large[2].Message);
            Assert.Equal("e", large[3].Message);

            // Zero-length destination copies 0 entries.
            Assert.Equal(0, ring.CopyTo(Array.Empty<LogEntry>()));
        }

        [Fact]
        public void ClearResetsEntriesWhileVersionStaysMonotonic()
        {
            var ring = new LogRingBuffer(3);
            ring.Add(LogLevel.Info, "first", 10.0);
            ring.Add(LogLevel.Info, "second", 20.0);
            uint versionBeforeClear = ring.Version;

            ring.Clear();
            Assert.Equal(0, ring.Count);
            Assert.Equal(versionBeforeClear, ring.Version);
            Assert.False(ring.TryGetAt(0, out _));

            ring.Add(LogLevel.Info, "after", 30.0);
            Assert.Equal(1, ring.Count);
            Assert.Equal(versionBeforeClear + 1u, ring.Version);
            Assert.True(ring.TryGetAt(0, out LogEntry entry));
            Assert.Equal("after", entry.Message);
            Assert.Equal(versionBeforeClear + 1u, entry.Sequence);
        }

        [Fact]
        public void CapacityOneEdgeCase()
        {
            var ring = new LogRingBuffer(1);
            Assert.Equal(1, ring.Capacity);

            ring.Add(LogLevel.Trace, "first", 1.0);
            Assert.Equal(1, ring.Count);
            Assert.True(ring.TryGetAt(0, out LogEntry e1));
            Assert.Equal("first", e1.Message);

            ring.Add(LogLevel.Error, "second", 2.0);
            Assert.Equal(1, ring.Count);
            Assert.Equal(2u, ring.Version);
            Assert.True(ring.TryGetAt(0, out LogEntry e2));
            Assert.Equal("second", e2.Message);
            Assert.Equal(2u, e2.Sequence);
            Assert.False(ring.TryGetAt(1, out _));
        }
    }
}
