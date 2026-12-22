using System;
using System.Globalization;
using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Persistence policy action selected by <see cref="StatePersistence.GetSaveAction"/> during <c>OnSave</c>.
    /// </summary>
    public enum SaveAction
    {
        MetadataOnly = 0,
        SaveLiveVm = 1,
        UseCachedOnly = 2,
    }

    /// <summary>
    /// Pure-C# (<c>netstandard2.0</c>/<c>net472</c>/<c>net8.0</c>) helpers for safe ConfigNode VM state persistence.
    /// </summary>
    public static class StatePersistence
    {
        public const string KeyVmState = "vmState";
        public const string KeyStateSchemaVersion = "stateSchemaVersion";
        public const string KeyStateBase64 = "stateBase64";
        public const string KeyPreBrownoutState = "preBrownoutState";
        public const string KeyLastError = "lastError";
        public const string KeyFaultKind = "faultKind";

        public const int MaxStatePayloadBytes = KwasmAbiConstants.ScratchSize;
        public const int MaxStateBase64Length = ((MaxStatePayloadBytes + 2) / 3) * 4;

        public static SaveAction GetSaveAction(bool isEditorScene, VmState currentState)
        {
            if (isEditorScene || currentState == VmState.Idle)
            {
                return SaveAction.MetadataOnly;
            }

            if (currentState == VmState.Faulted)
            {
                return SaveAction.UseCachedOnly;
            }

            if (currentState == VmState.Running ||
                currentState == VmState.Paused ||
                currentState == VmState.Brownout)
            {
                return SaveAction.SaveLiveVm;
            }

            return SaveAction.MetadataOnly;
        }

        public static bool EncodeStateBase64(byte[]? buffer, int length, out string base64)
        {
            if (buffer == null || length < 0 || length > MaxStatePayloadBytes || length > buffer.Length)
            {
                base64 = string.Empty;
                return false;
            }

            if (length == 0)
            {
                base64 = string.Empty;
                return true;
            }

            base64 = Convert.ToBase64String(buffer, 0, length, Base64FormattingOptions.None);
            return true;
        }

        public static bool TryDecodeStateBase64(string? base64, out byte[] bytes, out string error)
        {
            if (string.IsNullOrEmpty(base64))
            {
                bytes = Array.Empty<byte>();
                error = "State Base64 payload is empty.";
                return false;
            }

            string value = base64!;
            if (value.Length > MaxStateBase64Length)
            {
                bytes = Array.Empty<byte>();
                error = $"State Base64 payload length ({value.Length}) exceeds maximum ({MaxStateBase64Length}).";
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsWhiteSpace(value[i]))
                {
                    bytes = Array.Empty<byte>();
                    error = "State Base64 payload contains unexpected whitespace or newlines.";
                    return false;
                }
            }

            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(value);
            }
            catch (FormatException ex)
            {
                bytes = Array.Empty<byte>();
                error = "Invalid Base64 state payload: " + ex.Message;
                return false;
            }

            if (decoded.Length > MaxStatePayloadBytes)
            {
                bytes = Array.Empty<byte>();
                error = $"Decoded state payload ({decoded.Length} B) exceeds maximum ({MaxStatePayloadBytes} B).";
                return false;
            }

            bytes = decoded;
            error = string.Empty;
            return true;
        }

        public static string FormatVmState(VmState state)
        {
            switch (state)
            {
                case VmState.Idle:
                    return "IDLE";
                case VmState.Running:
                    return "RUNNING";
                case VmState.Paused:
                    return "PAUSED";
                case VmState.Faulted:
                    return "FAULTED";
                case VmState.Brownout:
                    return "BROWNOUT";
                default:
                    return "IDLE";
            }
        }

        public static bool TryParseVmState(string? raw, out VmState state)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                state = VmState.Idle;
                return false;
            }

            switch (raw!.Trim().ToUpperInvariant())
            {
                case "IDLE":
                    state = VmState.Idle;
                    return true;
                case "RUNNING":
                    state = VmState.Running;
                    return true;
                case "PAUSED":
                    state = VmState.Paused;
                    return true;
                case "FAULTED":
                    state = VmState.Faulted;
                    return true;
                case "BROWNOUT":
                    state = VmState.Brownout;
                    return true;
                default:
                    state = VmState.Idle;
                    return false;
            }
        }

        /// <summary>
        /// Sanitizes an arbitrary string so it is safe to store as a single-line KSP <c>ConfigNode</c> value.
        /// Replaces line breaks/tabs with spaces, strips control characters, replaces braces with parentheses,
        /// breaks adjacent slashes (<c>//</c> to <c>/ /</c>) to avoid comment truncation, and truncates to
        /// <paramref name="maxChars"/> without splitting a UTF-16 surrogate pair.
        /// </summary>
        public static string SanitizeConfigNodeValue(string? value, int maxChars)
        {
            if (string.IsNullOrEmpty(value) || maxChars <= 0)
            {
                return string.Empty;
            }

            string text = value!;
            int capacity = text.Length <= maxChars / 2 ? text.Length * 2 : maxChars;
            char[] buffer = new char[capacity];
            int writeIdx = 0;
            bool prevWasSlash = false;

            for (int i = 0; i < text.Length && writeIdx < maxChars; i++)
            {
                char ch = text[i];
                if (ch == '\r' || ch == '\n' || ch == '\t')
                {
                    buffer[writeIdx++] = ' ';
                    prevWasSlash = false;
                }
                else if (char.IsControl(ch))
                {
                    continue;
                }
                else if (ch == '{')
                {
                    buffer[writeIdx++] = '(';
                    prevWasSlash = false;
                }
                else if (ch == '}')
                {
                    buffer[writeIdx++] = ')';
                    prevWasSlash = false;
                }
                else if (ch == '/')
                {
                    if (prevWasSlash)
                    {
                        if (writeIdx + 2 > maxChars)
                        {
                            break;
                        }

                        buffer[writeIdx++] = ' ';
                        buffer[writeIdx++] = '/';
                    }
                    else
                    {
                        buffer[writeIdx++] = '/';
                    }

                    prevWasSlash = true;
                }
                else if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    if (writeIdx + 2 > maxChars)
                    {
                        break;
                    }

                    buffer[writeIdx++] = ch;
                    buffer[writeIdx++] = text[i + 1];
                    i++;
                    prevWasSlash = false;
                }
                else
                {
                    buffer[writeIdx++] = ch;
                    prevWasSlash = false;
                }
            }

            return new string(buffer, 0, writeIdx);
        }

        public static string FormatFaultKind(FaultKind kind)
        {
            switch (kind)
            {
                case FaultKind.None:
                    return "NONE";
                case FaultKind.Trap:
                    return "TRAP";
                case FaultKind.OutOfFuel:
                    return "OUT_OF_FUEL";
                case FaultKind.Brownout:
                    return "BROWNOUT";
                case FaultKind.LoadError:
                    return "LOAD_ERROR";
                case FaultKind.RuntimeError:
                    return "RUNTIME_ERROR";
                default:
                    return "NONE";
            }
        }

        public static bool TryParseFaultKind(string? raw, out FaultKind kind)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                kind = FaultKind.None;
                return false;
            }

            switch (raw!.Trim().ToUpperInvariant())
            {
                case "NONE":
                    kind = FaultKind.None;
                    return true;
                case "TRAP":
                    kind = FaultKind.Trap;
                    return true;
                case "OUT_OF_FUEL":
                    kind = FaultKind.OutOfFuel;
                    return true;
                case "BROWNOUT":
                    kind = FaultKind.Brownout;
                    return true;
                case "LOAD_ERROR":
                    kind = FaultKind.LoadError;
                    return true;
                case "RUNTIME_ERROR":
                    kind = FaultKind.RuntimeError;
                    return true;
                default:
                    kind = FaultKind.None;
                    return false;
            }
        }

        public static bool TryParseSchemaVersion(string? raw, out uint schemaVersion)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                schemaVersion = 0u;
                return false;
            }

            return uint.TryParse(
                raw!.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out schemaVersion);
        }
    }
}
