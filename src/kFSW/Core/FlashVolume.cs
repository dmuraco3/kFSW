using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Pure-C# (<c>net472</c>/<c>net8.0</c>) in-memory per-CPU virtual flash filesystem with strict
    /// path normalization, payload-byte quota enforcement, defensive cloning, and Base64 persistence helpers.
    /// </summary>
    /// <remarks>
    /// Paths are stored case-sensitively using <see cref="StringComparer.Ordinal"/> after normalizing
    /// backslashes (<c>\</c>) to forward slashes (<c>/</c>). <see cref="UsedBytes"/> tracks the sum of
    /// stored file payload byte lengths (path string lengths do not count against <see cref="QuotaBytes"/>).
    /// </remarks>
    public sealed class FlashVolume
    {
        public const int DefaultQuotaBytes = 512 * 1024;
        public const int MaxPathBytes = 256;

        private readonly object _gate = new object();
        private readonly Dictionary<string, byte[]> _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private int _usedBytes;

        public FlashVolume(int quotaBytes = DefaultQuotaBytes)
        {
            if (quotaBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(quotaBytes), "Quota must be non-negative.");
            }

            QuotaBytes = quotaBytes;
        }

        public int QuotaBytes { get; }

        /// <summary>
        /// Total payload bytes currently stored across all files in this volume.
        /// </summary>
        public int UsedBytes
        {
            get
            {
                lock (_gate)
                {
                    return _usedBytes;
                }
            }
        }

        public int FileCount
        {
            get
            {
                lock (_gate)
                {
                    return _files.Count;
                }
            }
        }

        /// <summary>
        /// Validates and normalizes a virtual flash path (<c>\</c> to <c>/</c>).
        /// Rejects empty/whitespace paths, leading/trailing slashes, empty segments, <c>.</c>/<c>..</c>
        /// segments, segments starting with whitespace or ending with <c>.</c> or whitespace,
        /// Windows reserved device names (<c>CON</c>, <c>PRN</c>, <c>AUX</c>, <c>NUL</c>, <c>COM1</c>..<c>COM9</c>, <c>LPT1</c>..<c>LPT9</c>),
        /// control characters, <c>: * ? " &lt; &gt; | { } =</c>,
        /// and paths exceeding <see cref="MaxPathBytes"/> UTF-8 bytes.
        /// </summary>
        public static bool TryNormalizePath(string? rawPath, out string normalized)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                normalized = string.Empty;
                return false;
            }

            string candidate = rawPath!.Replace('\\', '/');

            for (int i = 0; i < candidate.Length; i++)
            {
                char ch = candidate[i];
                if (ch < 0x20 || ch == 0x7F || char.IsControl(ch))
                {
                    normalized = string.Empty;
                    return false;
                }

                switch (ch)
                {
                    case ':':
                    case '*':
                    case '?':
                    case '"':
                    case '<':
                    case '>':
                    case '|':
                    case '{':
                    case '}':
                    case '=':
                        normalized = string.Empty;
                        return false;
                }
            }

            if (candidate[0] == '/' || candidate[candidate.Length - 1] == '/')
            {
                normalized = string.Empty;
                return false;
            }

            string[] segments = candidate.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (segment.Length == 0 || segment == "." || segment == "..")
                {
                    normalized = string.Empty;
                    return false;
                }

                if (char.IsWhiteSpace(segment[0]))
                {
                    normalized = string.Empty;
                    return false;
                }

                char lastChar = segment[segment.Length - 1];
                if (lastChar == '.' || char.IsWhiteSpace(lastChar))
                {
                    normalized = string.Empty;
                    return false;
                }

                int dotIndex = segment.IndexOf('.');
                string baseName = dotIndex >= 0 ? segment.Substring(0, dotIndex) : segment;
                if (IsWindowsReservedDeviceName(baseName))
                {
                    normalized = string.Empty;
                    return false;
                }
            }

            if (Encoding.UTF8.GetByteCount(candidate) > MaxPathBytes)
            {
                normalized = string.Empty;
                return false;
            }

            normalized = candidate;
            return true;
        }

        private static bool IsWindowsReservedDeviceName(string baseName)
        {
            if (baseName.Length == 3)
            {
                return string.Equals(baseName, "CON", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(baseName, "PRN", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(baseName, "AUX", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(baseName, "NUL", StringComparison.OrdinalIgnoreCase);
            }

            if (baseName.Length == 4)
            {
                char last = baseName[3];
                if (last >= '1' && last <= '9')
                {
                    return baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                           baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase);
                }
            }

            return false;
        }

        public AbiError Read(string rawPath, out byte[] data)
        {
            if (!TryNormalizePath(rawPath, out string path))
            {
                data = Array.Empty<byte>();
                return AbiError.InvalidArg;
            }

            lock (_gate)
            {
                if (!_files.TryGetValue(path, out byte[]? stored))
                {
                    data = Array.Empty<byte>();
                    return AbiError.NotFound;
                }

                data = CloneBytes(stored);
                return AbiError.Ok;
            }
        }

        public AbiError Write(string rawPath, byte[] data)
        {
            if (data == null)
            {
                return AbiError.InvalidArg;
            }

            return Write(rawPath, data, 0, data.Length);
        }

        public AbiError Write(string rawPath, byte[] data, int offset, int length)
        {
            if (data == null || offset < 0 || length < 0 || offset > data.Length - length)
            {
                return AbiError.InvalidArg;
            }

            if (!TryNormalizePath(rawPath, out string path))
            {
                return AbiError.InvalidArg;
            }

            lock (_gate)
            {
                int oldLen = _files.TryGetValue(path, out byte[]? existing) ? existing.Length : 0;
                long newUsed = (long)_usedBytes - oldLen + length;
                if (newUsed > QuotaBytes)
                {
                    return AbiError.StorageFull;
                }

                byte[] copy;
                if (length == 0)
                {
                    copy = Array.Empty<byte>();
                }
                else
                {
                    copy = new byte[length];
                    Buffer.BlockCopy(data, offset, copy, 0, length);
                }

                _files[path] = copy;
                _usedBytes = (int)newUsed;
                return AbiError.Ok;
            }
        }

        public AbiError Delete(string rawPath)
        {
            if (!TryNormalizePath(rawPath, out string path))
            {
                return AbiError.InvalidArg;
            }

            lock (_gate)
            {
                if (!_files.TryGetValue(path, out byte[]? existing))
                {
                    return AbiError.NotFound;
                }

                _files.Remove(path);
                _usedBytes -= existing.Length;
                return AbiError.Ok;
            }
        }

        public bool Exists(string rawPath)
        {
            if (!TryNormalizePath(rawPath, out string path))
            {
                return false;
            }

            lock (_gate)
            {
                return _files.ContainsKey(path);
            }
        }

        public string ListJson()
        {
            List<KeyValuePair<string, int>> snapshot;
            lock (_gate)
            {
                snapshot = new List<KeyValuePair<string, int>>(_files.Count);
                foreach (KeyValuePair<string, byte[]> kvp in _files)
                {
                    snapshot.Add(new KeyValuePair<string, int>(kvp.Key, kvp.Value.Length));
                }
            }

            snapshot.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

            StringBuilder sb = new StringBuilder(16 + snapshot.Count * 32);
            sb.Append('[');
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"name\":\"");
                AppendJsonEscaped(sb, snapshot[i].Key);
                sb.Append("\",\"size\":");
                sb.Append(snapshot[i].Value.ToString(CultureInfo.InvariantCulture));
                sb.Append('}');
            }

            sb.Append(']');
            return sb.ToString();
        }

        public void Clear()
        {
            lock (_gate)
            {
                _files.Clear();
                _usedBytes = 0;
            }
        }

        public IReadOnlyList<KeyValuePair<string, string>> ExportBase64()
        {
            List<KeyValuePair<string, byte[]>> snapshot;
            lock (_gate)
            {
                snapshot = new List<KeyValuePair<string, byte[]>>(_files.Count);
                foreach (KeyValuePair<string, byte[]> kvp in _files)
                {
                    snapshot.Add(new KeyValuePair<string, byte[]>(kvp.Key, kvp.Value));
                }
            }

            snapshot.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

            List<KeyValuePair<string, string>> exported = new List<KeyValuePair<string, string>>(snapshot.Count);
            for (int i = 0; i < snapshot.Count; i++)
            {
                byte[] bytes = snapshot[i].Value;
                string b64 = bytes.Length == 0 ? string.Empty : Convert.ToBase64String(bytes);
                exported.Add(new KeyValuePair<string, string>(snapshot[i].Key, b64));
            }

            return exported;
        }

        public bool TryImportBase64(string rawPath, string base64, out AbiError error)
        {
            if (!TryNormalizePath(rawPath, out string path) || base64 == null)
            {
                error = AbiError.InvalidArg;
                return false;
            }

            long maxBase64Chars = (((long)QuotaBytes + 2L) / 3L) * 4L;
            long maxTotalChars = Math.Max(maxBase64Chars * 2L, 4096L);
            if (base64.Length > maxTotalChars)
            {
                error = AbiError.StorageFull;
                return false;
            }

            long nonWhitespaceChars = 0;
            for (int i = 0; i < base64.Length; i++)
            {
                char ch = base64[i];
                if (ch != ' ' && ch != '\t' && ch != '\r' && ch != '\n')
                {
                    nonWhitespaceChars++;
                    if (nonWhitespaceChars > maxBase64Chars)
                    {
                        error = AbiError.StorageFull;
                        return false;
                    }
                }
            }

            byte[] decoded;
            try
            {
                decoded = base64.Length == 0 ? Array.Empty<byte>() : Convert.FromBase64String(base64);
            }
            catch (FormatException)
            {
                error = AbiError.InvalidArg;
                return false;
            }

            error = Write(path, decoded, 0, decoded.Length);
            return error == AbiError.Ok;
        }

        internal static string EscapeJsonString(string value)
        {
            StringBuilder sb = new StringBuilder(value.Length + 8);
            AppendJsonEscaped(sb, value);
            return sb.ToString();
        }

        private static void AppendJsonEscaped(StringBuilder sb, string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '"':
                        sb.Append("\\\"");
                        break;
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '\b':
                        sb.Append("\\b");
                        break;
                    case '\f':
                        sb.Append("\\f");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    default:
                        if (ch < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }
        }

        private static byte[] CloneBytes(byte[] source)
        {
            if (source.Length == 0)
            {
                return Array.Empty<byte>();
            }

            byte[] copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }
    }
}
