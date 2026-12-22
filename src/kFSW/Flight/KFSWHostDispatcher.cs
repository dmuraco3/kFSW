using System;
using System.Text;
using kFSW.Core;
using kFSW.Executive;
using kFSW.Parts;
using kWASM.Abi;
using kWASM.Abstractions;

namespace kFSW.Flight
{
    /// <summary>
    /// Milestone 2 host import dispatcher handling logging, HUD messages, and flight-strip status text.
    /// Pre-allocates a reusable linear-memory read buffer to avoid per-call byte[] allocations.
    /// </summary>
    public sealed class KFSWHostDispatcher : IKwasmHostDispatcher
    {
        private const int ScratchCapacity = 4096;
        private const int MaxHudTextBytes = 512;
        private const int MaxStatusChars = 160;

        private readonly ModuleKFSWCore _core;
        private readonly byte[] _scratch = new byte[ScratchCapacity];

        public KFSWHostDispatcher(ModuleKFSWCore core)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
        }

        public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null)
            {
                return (long)AbiError.InvalidArg;
            }

            switch (importId)
            {
                case KwasmImportId.HostLog:
                    return HandleLog(memory, ref args);

                case KwasmImportId.HostHudText:
                    return HandleHudText(memory, ref args);

                case KwasmImportId.HostSetStatus:
                    return HandleSetStatus(memory, ref args);

                default:
                    return (long)AbiError.Unsupported;
            }
        }

        private long HandleLog(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            uint level = args.GetU32(0);
            uint ptr = args.GetU32(1);
            uint len = args.GetU32(2);

            if (len > ScratchCapacity)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError err = ReadUtf8(memory, ptr, len, out string message);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            LogLevel logLevel = level <= (uint)LogLevel.Error ? (LogLevel)level : LogLevel.Info;
            _core.LogBuffer.Add(logLevel, SanitizeLogLine(message), _core.CurrentMet);
            return (long)AbiError.Ok;
        }

        private long HandleHudText(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 5)
            {
                return (long)AbiError.InvalidArg;
            }

            uint ptr = args.GetU32(0);
            uint len = args.GetU32(1);
            float duration = args.GetF32(2);
            uint style = args.GetU32(3);
            uint rgba = args.GetU32(4);

            if (len > MaxHudTextBytes)
            {
                return (long)AbiError.InvalidArg;
            }

            if (float.IsNaN(duration) || float.IsInfinity(duration))
            {
                return (long)AbiError.InvalidArg;
            }

            if (duration < 0.1f)
            {
                duration = 0.1f;
            }
            else if (duration > 60f)
            {
                duration = 60f;
            }

            AbiError err = ReadUtf8(memory, ptr, len, out string message);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            KFSWExecutive.Instance?.PostHudText(SanitizeHudText(message), duration, style, rgba);
            return (long)AbiError.Ok;
        }

        private long HandleSetStatus(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 2)
            {
                return (long)AbiError.InvalidArg;
            }

            uint ptr = args.GetU32(0);
            uint len = args.GetU32(1);

            if (len > ScratchCapacity)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError err = ReadUtf8(memory, ptr, len, out string raw);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            _core.SetStatusLine(SanitizeSingleLine(raw, MaxStatusChars));
            return (long)AbiError.Ok;
        }

        private AbiError ReadUtf8(IKwasmCallerMemory memory, uint ptr, uint len, out string result)
        {
            if (len == 0u)
            {
                result = string.Empty;
                return AbiError.Ok;
            }

            AbiError err = memory.Read(ptr, _scratch, 0, (int)len);
            if (err != AbiError.Ok)
            {
                result = string.Empty;
                return err;
            }

            result = Encoding.UTF8.GetString(_scratch, 0, (int)len);
            return AbiError.Ok;
        }

        internal static string SanitizeSingleLine(string? value, int maxChars)
        {
            return SanitizeText(value, maxChars, escapeAngleBrackets: false);
        }

        internal static string SanitizeLogLine(string? value)
        {
            return SanitizeText(value, int.MaxValue, escapeAngleBrackets: false);
        }

        internal static string SanitizeHudText(string? value)
        {
            return SanitizeText(value, int.MaxValue, escapeAngleBrackets: true);
        }

        private static string SanitizeText(string? value, int maxChars, bool escapeAngleBrackets)
        {
            if (string.IsNullOrEmpty(value) || maxChars <= 0)
            {
                return string.Empty;
            }

            string text = value!;
            int length = text.Length;
            if (length > maxChars)
            {
                length = maxChars;
                if (length > 0 && char.IsHighSurrogate(text[length - 1]))
                {
                    length--;
                }
            }

            bool needsSanitize = false;
            for (int i = 0; i < length; i++)
            {
                char ch = text[i];
                if (ch == '\r' || ch == '\n' || ch == '\t' || char.IsControl(ch) ||
                    (escapeAngleBrackets && (ch == '<' || ch == '>')))
                {
                    needsSanitize = true;
                    break;
                }
            }

            if (!needsSanitize)
            {
                return length == text.Length ? text : text.Substring(0, length);
            }

            char[] buffer = new char[length];
            int writeIdx = 0;
            for (int i = 0; i < length; i++)
            {
                char ch = text[i];
                if (ch == '\r' || ch == '\n' || ch == '\t')
                {
                    buffer[writeIdx++] = ' ';
                }
                else if (char.IsControl(ch))
                {
                    continue;
                }
                else if (escapeAngleBrackets && ch == '<')
                {
                    buffer[writeIdx++] = '\u2039';
                }
                else if (escapeAngleBrackets && ch == '>')
                {
                    buffer[writeIdx++] = '\u203A';
                }
                else
                {
                    buffer[writeIdx++] = ch;
                }
            }

            return new string(buffer, 0, writeIdx);
        }
    }
}
