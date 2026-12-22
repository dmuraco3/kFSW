using System;

namespace kFSW.Core
{
    /// <summary>
    /// Severity level for terminal log entries. Values 0..4 match <c>host_log</c> in <c>KWASM_ABI.md</c> §5.1.
    /// </summary>
    public enum LogLevel : uint
    {
        Trace = 0,
        Debug = 1,
        Info = 2,
        Warn = 3,
        Error = 4,
        Host = 5,
    }

    /// <summary>
    /// Single immutable entry inside <see cref="LogRingBuffer"/>.
    /// </summary>
    public readonly struct LogEntry
    {
        public readonly uint Sequence;
        public readonly double Met;
        public readonly LogLevel Level;
        public readonly string Message;

        public LogEntry(uint sequence, double met, LogLevel level, string message)
        {
            Sequence = sequence;
            Met = met;
            Level = level;
            Message = message ?? string.Empty;
        }
    }

    /// <summary>
    /// Bounded circular buffer for per-CPU terminal log lines.
    /// Allocates its backing array once on construction and overwrites oldest entries when full.
    /// </summary>
    public sealed class LogRingBuffer
    {
        private readonly LogEntry[] _entries;
        private readonly object _sync = new object();
        private int _head;
        private int _count;
        private uint _nextSequence = 1;

        public int Capacity => _entries.Length;

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _count;
                }
            }
        }

        public uint Version
        {
            get
            {
                lock (_sync)
                {
                    return _nextSequence - 1;
                }
            }
        }

        public LogRingBuffer(int capacity = 512)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least 1.");
            }

            _entries = new LogEntry[capacity];
        }

        public void Add(LogLevel level, string message, double met = 0.0)
        {
            string safeMessage = message ?? string.Empty;
            lock (_sync)
            {
                int writeIdx = (_head + _count) % _entries.Length;
                if (_count == _entries.Length)
                {
                    writeIdx = _head;
                    _head = (_head + 1) % _entries.Length;
                }
                else
                {
                    _count++;
                }

                _entries[writeIdx] = new LogEntry(_nextSequence++, met, level, safeMessage);
            }
        }

        /// <summary>
        /// Retrieves an entry by chronological offset (<c>0</c> = oldest retained entry, <c>Count - 1</c> = newest).
        /// </summary>
        public bool TryGetAt(int indexFromOldest, out LogEntry entry)
        {
            lock (_sync)
            {
                if ((uint)indexFromOldest >= (uint)_count)
                {
                    entry = default;
                    return false;
                }

                int idx = (_head + indexFromOldest) % _entries.Length;
                entry = _entries[idx];
                return true;
            }
        }

        public int CopyTo(LogEntry[] destination)
        {
            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }

            lock (_sync)
            {
                int toCopy = Math.Min(_count, destination.Length);
                int startOffset = _count - toCopy;
                for (int i = 0; i < toCopy; i++)
                {
                    destination[i] = _entries[(_head + startOffset + i) % _entries.Length];
                }

                return toCopy;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                Array.Clear(_entries, 0, _entries.Length);
                _head = 0;
                _count = 0;
            }
        }
    }
}
