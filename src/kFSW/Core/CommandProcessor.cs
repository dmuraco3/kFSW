using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace kFSW.Core
{
    /// <summary>
    /// Parsed Layer 1 built-in command or Layer 2 pass-through guest command kind.
    /// </summary>
    public enum CommandKind
    {
        Empty = 0,
        Status,
        Load,
        Reload,
        Halt,
        Resume,
        Reboot,
        Abort,
        Cycles,
        Parts,
        Inspect,
        Tlm,
        Ls,
        Cat,
        Rm,
        Archive,
        Tag,
        Clear,
        Help,
        GuestCommand,
        ParseError,
    }

    /// <summary>
    /// Result of parsing a single terminal input line via <see cref="CommandProcessor.Parse"/>.
    /// </summary>
    public sealed class ParsedCommand
    {
        public CommandKind Kind { get; }
        public string RawInput { get; }
        public string Argument { get; }
        public bool FlagKeepState { get; }
        public bool HasNumericValue { get; }
        public ulong NumericValue { get; }
        public int PartIndex { get; }
        public bool HasArgument { get; }
        public bool FlagArchive { get; }
        public string ErrorMessage { get; }

        public ParsedCommand(
            CommandKind kind,
            string rawInput,
            string argument = "",
            bool flagKeepState = true,
            bool hasNumericValue = false,
            ulong numericValue = 0,
            int partIndex = -1,
            string errorMessage = "",
            bool hasArgument = false,
            bool flagArchive = false)
        {
            Kind = kind;
            RawInput = rawInput ?? string.Empty;
            Argument = argument ?? string.Empty;
            FlagKeepState = flagKeepState;
            HasNumericValue = hasNumericValue;
            NumericValue = numericValue;
            PartIndex = partIndex;
            ErrorMessage = errorMessage ?? string.Empty;
            HasArgument = hasArgument;
            FlagArchive = flagArchive;
        }
    }

    public readonly struct FileListEntry
    {
        public string Name { get; }
        public long Size { get; }

        public FileListEntry(string name, long size)
        {
            Name = name ?? string.Empty;
            Size = size;
        }
    }

    /// <summary>
    /// Pure-C# Layer 1 terminal command parser, help formatter, manifest command extractor,
    /// and tab-completion engine. Contains no Unity or KSP dependencies (<c>netstandard2.0</c>-compatible).
    /// </summary>
    public static class CommandProcessor
    {
        public const int MaxCatBytes = 8 * 1024;

        public static readonly string[] BuiltInCommands =
        {
            "STATUS",
            "LOAD",
            "RELOAD",
            "HALT",
            "RESUME",
            "REBOOT",
            "ABORT",
            "CYCLES",
            "PARTS",
            "INSPECT",
            "TLM",
            "LS",
            "CAT",
            "RM",
            "ARCHIVE",
            "TAG",
            "CLEAR",
            "HELP",
        };

        private static readonly string[] ReloadFlags =
        {
            "--keep-state",
            "--clean",
        };

        private static readonly string[] LsVolumes =
        {
            "flash",
            "archive",
        };

        private static readonly string[] CatFlags =
        {
            "--archive",
        };

        private readonly struct BuiltInHelpEntry
        {
            public readonly string Name;
            public readonly string Syntax;
            public readonly string Summary;

            public BuiltInHelpEntry(string name, string syntax, string summary)
            {
                Name = name;
                Syntax = syntax;
                Summary = summary;
            }
        }

        private readonly struct GuestCommandInfo
        {
            public readonly string Name;
            public readonly string Args;
            public readonly string Summary;

            public GuestCommandInfo(string name, string args, string summary)
            {
                Name = name;
                Args = args;
                Summary = summary;
            }
        }

        private static readonly BuiltInHelpEntry[] BuiltInHelp =
        {
            new BuiltInHelpEntry("STATUS", "STATUS", "Show CPU state, loaded program, cycle stats, authority, and last fault."),
            new BuiltInHelpEntry("LOAD", "LOAD <path>", "Load and start a .wasm program from Archive or absolute disk path."),
            new BuiltInHelpEntry("RELOAD", "RELOAD [--keep-state|--clean]", "Reload the active .wasm program (default: --keep-state)."),
            new BuiltInHelpEntry("HALT", "HALT", "Stop execution and idle the CPU with neutral outputs."),
            new BuiltInHelpEntry("RESUME", "RESUME", "Resume a PAUSED program after HALT."),
            new BuiltInHelpEntry("REBOOT", "REBOOT", "Restart the loaded program cleanly from kfsw_init."),
            new BuiltInHelpEntry("ABORT", "ABORT [reason]", "Invoke guest abort handler with emergency cycle limit or stock abort fallback."),
            new BuiltInHelpEntry("CYCLES", "CYCLES [limit]", "Inspect CPU cycle usage or set a new positive per-tick cycle limit."),
            new BuiltInHelpEntry("PARTS", "PARTS [filter]", "List vessel parts, optionally filtered by case-insensitive substring."),
            new BuiltInHelpEntry("INSPECT", "INSPECT <part_idx>", "Inspect modules, fields, events, and actions on a vessel part."),
            new BuiltInHelpEntry("TLM", "TLM", "Print a snapshot of the latest telemetry frame."),
            new BuiltInHelpEntry("LS", "LS [flash|archive]", "List files and byte sizes on virtual Flash (default) or Archive."),
            new BuiltInHelpEntry("CAT", "CAT <path> [--archive]", "Print a UTF-8 text file from Flash (default) or Archive (8 KiB max)."),
            new BuiltInHelpEntry("RM", "RM <path>", "Delete a file from virtual Flash (Flash-only)."),
            new BuiltInHelpEntry("ARCHIVE", "ARCHIVE [path|default]", "Show or update the default Archive folder for .wasm programs."),
            new BuiltInHelpEntry("TAG", "TAG [name]", "Show or set this CPU's IPC tag (use TAG \"\" to clear)."),
            new BuiltInHelpEntry("CLEAR", "CLEAR", "Clear the terminal log output."),
            new BuiltInHelpEntry("HELP", "HELP [command]", "List Layer 1 and guest Layer 2 commands, or show details for one command."),
        };

        public static ParsedCommand Parse(string? rawInput)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                return new ParsedCommand(CommandKind.Empty, string.Empty);
            }

            string trimmed = rawInput!.Trim();
            SplitFirstToken(trimmed, out string verb, out string rest);
            string upperVerb = verb.ToUpperInvariant();

            switch (upperVerb)
            {
                case "STATUS":
                    return rest.Length == 0
                        ? new ParsedCommand(CommandKind.Status, trimmed)
                        : Error(trimmed, "Usage: STATUS (takes no arguments)");

                case "LOAD":
                    if (rest.Length == 0)
                    {
                        return Error(trimmed, "Usage: LOAD <path>");
                    }

                    if (!TryParsePathArgument(rest, out string loadPath, out string loadErr))
                    {
                        return Error(trimmed, loadErr);
                    }

                    if (string.IsNullOrWhiteSpace(loadPath))
                    {
                        return Error(trimmed, "Usage: LOAD <path>");
                    }

                    return new ParsedCommand(CommandKind.Load, trimmed, argument: loadPath, flagKeepState: false);

                case "RELOAD":
                    if (rest.Length == 0)
                    {
                        return new ParsedCommand(CommandKind.Reload, trimmed, flagKeepState: true);
                    }

                    if (string.Equals(rest, "--keep-state", StringComparison.OrdinalIgnoreCase))
                    {
                        return new ParsedCommand(CommandKind.Reload, trimmed, argument: "--keep-state", flagKeepState: true);
                    }

                    if (string.Equals(rest, "--clean", StringComparison.OrdinalIgnoreCase))
                    {
                        return new ParsedCommand(CommandKind.Reload, trimmed, argument: "--clean", flagKeepState: false);
                    }

                    return Error(trimmed, $"Unknown RELOAD flag '{rest}'. Expected --keep-state or --clean.");

                case "HALT":
                    return rest.Length == 0
                        ? new ParsedCommand(CommandKind.Halt, trimmed)
                        : Error(trimmed, "Usage: HALT (takes no arguments)");

                case "RESUME":
                    return rest.Length == 0
                        ? new ParsedCommand(CommandKind.Resume, trimmed)
                        : Error(trimmed, "Usage: RESUME (takes no arguments)");

                case "REBOOT":
                    return rest.Length == 0
                        ? new ParsedCommand(CommandKind.Reboot, trimmed)
                        : Error(trimmed, "Usage: REBOOT (takes no arguments)");

                case "TLM":
                    return rest.Length == 0
                        ? new ParsedCommand(CommandKind.Tlm, trimmed)
                        : Error(trimmed, "Usage: TLM (takes no arguments)");

                case "LS":
                    if (rest.Length == 0 || string.Equals(rest, "flash", StringComparison.OrdinalIgnoreCase))
                    {
                        return new ParsedCommand(CommandKind.Ls, trimmed, argument: "flash");
                    }

                    if (string.Equals(rest, "archive", StringComparison.OrdinalIgnoreCase))
                    {
                        return new ParsedCommand(CommandKind.Ls, trimmed, argument: "archive");
                    }

                    return Error(trimmed, "Usage: LS [flash|archive]");

                case "CAT":
                    return ParseCat(trimmed, rest);

                case "RM":
                    return ParseRm(trimmed, rest);

                case "ABORT":
                    return new ParsedCommand(CommandKind.Abort, trimmed, argument: rest);

                case "CYCLES":
                case "FUEL":
                    if (rest.Length == 0)
                    {
                        return new ParsedCommand(CommandKind.Cycles, trimmed, hasNumericValue: false);
                    }

                    if (!ulong.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out ulong cycleLimit) || cycleLimit == 0UL)
                    {
                        return Error(trimmed, $"Invalid cycle limit '{rest}'. Expected a positive integer.");
                    }

                    return new ParsedCommand(
                        CommandKind.Cycles,
                        trimmed,
                        argument: rest,
                        hasNumericValue: true,
                        numericValue: cycleLimit);

                case "CLEAR":
                    return rest.Length == 0
                        ? new ParsedCommand(CommandKind.Clear, trimmed)
                        : Error(trimmed, "Usage: CLEAR (takes no arguments)");

                case "PARTS":
                    return new ParsedCommand(CommandKind.Parts, trimmed, argument: rest);

                case "INSPECT":
                    if (rest.Length == 0 ||
                        !int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int partIdx) ||
                        partIdx < 0)
                    {
                        return Error(trimmed, "Usage: INSPECT <non-negative part index>");
                    }

                    return new ParsedCommand(CommandKind.Inspect, trimmed, argument: rest, partIndex: partIdx);

                case "ARCHIVE":
                    if (rest.Length == 0)
                    {
                        return new ParsedCommand(CommandKind.Archive, trimmed);
                    }

                    if (!TryParsePathArgument(rest, out string archivePath, out string archiveErr))
                    {
                        return Error(trimmed, archiveErr);
                    }

                    return new ParsedCommand(CommandKind.Archive, trimmed, argument: archivePath);

                case "TAG":
                    if (rest.Length == 0)
                    {
                        return new ParsedCommand(CommandKind.Tag, trimmed, argument: string.Empty, hasArgument: false);
                    }

                    if (rest[0] == '"')
                    {
                        if (!TryParsePathArgument(rest, out string tagValue, out string tagErr))
                        {
                            return Error(trimmed, tagErr);
                        }

                        return new ParsedCommand(CommandKind.Tag, trimmed, argument: tagValue, hasArgument: true);
                    }

                    return new ParsedCommand(CommandKind.Tag, trimmed, argument: rest, hasArgument: true);

                case "HELP":
                    return new ParsedCommand(CommandKind.Help, trimmed, argument: rest);

                default:
                    return new ParsedCommand(CommandKind.GuestCommand, trimmed, argument: rest);
            }
        }

        public static string FormatHelp(string? topic, string? guestManifestJson)
        {
            List<GuestCommandInfo> guestCommands = ExtractManifestCommands(guestManifestJson);
            string trimmedTopic = topic?.Trim() ?? string.Empty;

            if (trimmedTopic.Length > 0)
            {
                for (int i = 0; i < BuiltInHelp.Length; i++)
                {
                    BuiltInHelpEntry entry = BuiltInHelp[i];
                    if (string.Equals(entry.Name, trimmedTopic, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"{entry.Syntax}\n  {entry.Summary}";
                    }
                }

                for (int i = 0; i < guestCommands.Count; i++)
                {
                    GuestCommandInfo entry = guestCommands[i];
                    if (string.Equals(entry.Name, trimmedTopic, StringComparison.OrdinalIgnoreCase))
                    {
                        string sig = FormatGuestSignature(entry);
                        return entry.Summary.Length > 0
                            ? $"{sig} (guest)\n  {entry.Summary}"
                            : $"{sig} (guest)";
                    }
                }

                return $"Unknown command '{trimmedTopic}'. Type HELP to list available commands.";
            }

            StringBuilder sb = new StringBuilder(1024);
            sb.AppendLine("Layer 1 Host Commands:");
            for (int i = 0; i < BuiltInHelp.Length; i++)
            {
                BuiltInHelpEntry entry = BuiltInHelp[i];
                sb.Append("  ");
                sb.Append(entry.Syntax.Length >= 30 ? entry.Syntax + "  " : entry.Syntax.PadRight(30));
                sb.AppendLine(entry.Summary);
            }

            if (guestCommands.Count > 0)
            {
                sb.AppendLine("Layer 2 Guest Commands:");
                for (int i = 0; i < guestCommands.Count; i++)
                {
                    GuestCommandInfo entry = guestCommands[i];
                    string sig = FormatGuestSignature(entry);
                    sb.Append("  ");
                    if (entry.Summary.Length > 0)
                    {
                        sb.Append(sig.Length >= 30 ? sig + "  " : sig.PadRight(30));
                        sb.AppendLine(entry.Summary);
                    }
                    else
                    {
                        sb.AppendLine(sig);
                    }
                }
            }

            return sb.ToString().TrimEnd();
        }

        public static List<string> ExtractManifestCommandNames(string? guestManifestJson)
        {
            List<GuestCommandInfo> entries = ExtractManifestCommands(guestManifestJson);
            List<string> names = new List<string>(entries.Count);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < entries.Count; i++)
            {
                string name = entries[i].Name;
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }

            return names;
        }

        public static string Complete(
            string currentInput,
            IEnumerable<string>? archiveFiles,
            IEnumerable<string>? guestCommands,
            out IReadOnlyList<string> matches)
        {
            string input = currentInput ?? string.Empty;
            string trimmedStart = input.TrimStart();
            int firstWs = IndexOfWhitespace(trimmedStart);

            if (firstWs < 0)
            {
                List<string> candidates = CollectCommandCandidates(guestCommands);
                List<string> found = FilterByPrefix(candidates, trimmedStart);
                matches = found;

                if (found.Count == 0)
                {
                    return input;
                }

                return found.Count == 1 ? found[0] : LongestCommonPrefix(found);
            }

            string verb = trimmedStart.Substring(0, firstWs);
            string upperVerb = verb.ToUpperInvariant();
            string afterVerb = trimmedStart.Substring(firstWs).TrimStart();

            if (upperVerb == "LOAD")
            {
                bool wasQuoted = afterVerb.StartsWith("\"", StringComparison.Ordinal);
                string filePrefix = wasQuoted ? afterVerb.Substring(1) : afterVerb;
                List<string> wasmCandidates = new List<string>();
                if (archiveFiles != null)
                {
                    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string file in archiveFiles)
                    {
                        if (string.IsNullOrWhiteSpace(file))
                        {
                            continue;
                        }

                        string trimmedFile = file.Trim();
                        if (trimmedFile.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) && seen.Add(trimmedFile))
                        {
                            wasmCandidates.Add(trimmedFile);
                        }
                    }
                }

                wasmCandidates.Sort(StringComparer.OrdinalIgnoreCase);
                List<string> found = FilterByPrefix(wasmCandidates, filePrefix);
                matches = found;

                if (found.Count == 0)
                {
                    return input;
                }

                string completed = found.Count == 1 ? found[0] : LongestCommonPrefix(found);
                bool needsQuote = wasQuoted || completed.IndexOf(' ') >= 0;
                if (needsQuote)
                {
                    return found.Count == 1
                        ? $"{verb} \"{completed}\""
                        : $"{verb} \"{completed}";
                }

                return $"{verb} {completed}";
            }

            if (upperVerb == "RELOAD")
            {
                List<string> found = FilterByPrefix(ReloadFlags, afterVerb);
                matches = found;

                if (found.Count == 0)
                {
                    return input;
                }

                string completed = found.Count == 1 ? found[0] : LongestCommonPrefix(found);
                return $"{verb} {completed}";
            }

            if (upperVerb == "LS")
            {
                List<string> found = FilterByPrefix(LsVolumes, afterVerb);
                matches = found;

                if (found.Count == 0)
                {
                    return input;
                }

                string completed = found.Count == 1 ? found[0] : LongestCommonPrefix(found);
                return $"{verb} {completed}";
            }

            if (upperVerb == "CAT")
            {
                int lastWs = LastIndexOfWhitespaceOutsideQuotes(afterVerb);
                string prefix = lastWs < 0 ? string.Empty : afterVerb.Substring(0, lastWs + 1);
                string activeToken = lastWs < 0 ? afterVerb : afterVerb.Substring(lastWs + 1);

                if (activeToken.StartsWith("-", StringComparison.Ordinal))
                {
                    List<string> found = FilterByPrefix(CatFlags, activeToken);
                    matches = found;

                    if (found.Count == 0)
                    {
                        return input;
                    }

                    string completed = found.Count == 1 ? found[0] : LongestCommonPrefix(found);
                    return $"{verb} {prefix}{completed}";
                }
            }

            if (upperVerb == "HELP")
            {
                List<string> candidates = CollectCommandCandidates(guestCommands);
                List<string> found = FilterByPrefix(candidates, afterVerb);
                matches = found;

                if (found.Count == 0)
                {
                    return input;
                }

                string completed = found.Count == 1 ? found[0] : LongestCommonPrefix(found);
                return $"{verb} {completed}";
            }

            // Multi-word guest command tab-completion (e.g., "test " -> "test pitch", "test yaw", ...).
            List<string> guestCandidates = CollectGuestCommandCandidates(guestCommands);
            List<string> guestMatches = FilterByPrefix(guestCandidates, trimmedStart);
            matches = guestMatches;

            if (guestMatches.Count == 0)
            {
                return input;
            }

            return guestMatches.Count == 1 ? guestMatches[0] : LongestCommonPrefix(guestMatches);
        }

        /// <summary>
        /// Returns <c>true</c> when <c>Update()</c> must drain pending actions because <c>FixedUpdate()</c>
        /// is not running or returns early (paused, unloaded vessel, or packed on-rails timewarp).
        /// </summary>
        public static bool ShouldDrainInUpdate(bool vesselLoaded, bool vesselPacked, bool isPaused)
        {
            return isPaused || !vesselLoaded || vesselPacked;
        }

        /// <summary>
        /// Returns <c>true</c> when <c>Update()</c> may dispatch Layer 2 guest commands (<c>kfsw_on_command</c> /
        /// <c>kfsw_on_abort</c>): only when the vessel is loaded and packed (on-rails timewarp) and not paused.
        /// Unpacked unpaused flight drains guest commands in <c>FixedUpdate()</c> to preserve tick ordering.
        /// </summary>
        public static bool ShouldDrainGuestCommandsInUpdate(bool vesselLoaded, bool vesselPacked, bool isPaused)
        {
            return vesselLoaded && vesselPacked && !isPaused;
        }

        public static List<FileListEntry> ParseFileListJson(string? json)
        {
            List<FileListEntry> results = new List<FileListEntry>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return results;
            }

            try
            {
                string src = json!;
                int pos = 0;
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] != '[')
                {
                    return results;
                }

                pos++; // consume '['
                while (pos < src.Length)
                {
                    int prevPos = pos;
                    SkipWhitespace(src, ref pos);
                    if (pos >= src.Length || src[pos] == ']')
                    {
                        break;
                    }

                    if (src[pos] == ',')
                    {
                        pos++;
                        continue;
                    }

                    if (src[pos] == '{')
                    {
                        if (!TryReadFileListObject(src, ref pos, out FileListEntry entry, out bool hasEntry))
                        {
                            break;
                        }

                        if (hasEntry)
                        {
                            results.Add(entry);
                        }
                    }
                    else
                    {
                        SkipJsonValue(src, ref pos);
                    }

                    if (pos <= prevPos)
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Ignore malformed file list JSON cleanly.
            }

            results.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return results;
        }

        public static string FormatCatOutput(string path, byte[]? data, out bool isBinary, out bool isEmpty)
        {
            byte[] bytes = data ?? Array.Empty<byte>();
            isEmpty = bytes.Length == 0;

            if (IsBinaryPayload(path, bytes))
            {
                isBinary = true;
                return $"Binary file ({bytes.Length} B) — use LOAD for .wasm or inspect externally.";
            }

            isBinary = false;
            if (isEmpty)
            {
                return string.Empty;
            }

            bool truncated = bytes.Length > MaxCatBytes;
            int sliceLen = truncated ? MaxCatBytes : bytes.Length;

            Decoder decoder = Encoding.UTF8.GetDecoder();
            char[] chars = new char[Encoding.UTF8.GetMaxCharCount(sliceLen)];
            int charCount = decoder.GetChars(bytes, 0, sliceLen, chars, 0, flush: !truncated);

            StringBuilder sb = new StringBuilder(charCount + (truncated ? 48 : 0));
            for (int i = 0; i < charCount; i++)
            {
                char ch = chars[i];
                if (ch == '\r')
                {
                    if (i + 1 < charCount && chars[i + 1] == '\n')
                    {
                        i++;
                    }

                    sb.Append('\n');
                }
                else if (ch == '\n' || ch == '\t')
                {
                    sb.Append(ch);
                }
                else if (ch < 0x20 || ch == 0x7F)
                {
                    continue;
                }
                else if (ch == '<')
                {
                    sb.Append('\u2039');
                }
                else if (ch == '>')
                {
                    sb.Append('\u203A');
                }
                else
                {
                    sb.Append(ch);
                }
            }

            if (truncated)
            {
                sb.Append('\n');
                sb.Append($"... [truncated, {bytes.Length} B total]");
            }

            return sb.ToString();
        }

        private static bool IsBinaryPayload(string? path, byte[] bytes)
        {
            if (!string.IsNullOrEmpty(path) && path!.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            int sampleLen = Math.Min(bytes.Length, MaxCatBytes);
            if (sampleLen == 0)
            {
                return false;
            }

            int controlCount = 0;
            for (int i = 0; i < sampleLen; i++)
            {
                byte b = bytes[i];
                if (b == 0x00)
                {
                    return true;
                }

                if ((b < 0x20 && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n') || b == 0x7F)
                {
                    controlCount++;
                }
            }

            return controlCount * 10 > sampleLen;
        }

        private readonly struct ParsedToken
        {
            public readonly string Value;
            public readonly bool WasQuoted;

            public ParsedToken(string value, bool wasQuoted)
            {
                Value = value;
                WasQuoted = wasQuoted;
            }
        }

        private static ParsedCommand ParseCat(string rawInput, string rest)
        {
            if (rest.Length == 0)
            {
                return Error(rawInput, "Usage: CAT <path> [--archive]");
            }

            if (!TryTokenizeArguments(rest, out List<ParsedToken> tokens, out string tokErr))
            {
                return Error(rawInput, tokErr);
            }

            string? path = null;
            bool flagArchive = false;

            for (int i = 0; i < tokens.Count; i++)
            {
                ParsedToken tok = tokens[i];
                if (!tok.WasQuoted && string.Equals(tok.Value, "--archive", StringComparison.OrdinalIgnoreCase))
                {
                    if (flagArchive)
                    {
                        return Error(rawInput, "Duplicate --archive flag. Usage: CAT <path> [--archive]");
                    }

                    flagArchive = true;
                    continue;
                }

                if (!tok.WasQuoted && tok.Value.StartsWith("-", StringComparison.Ordinal))
                {
                    return Error(rawInput, $"Unknown CAT flag '{tok.Value}'. Usage: CAT <path> [--archive]");
                }

                if (path != null)
                {
                    return Error(rawInput, $"Unexpected argument '{tok.Value}'. Usage: CAT <path> [--archive]");
                }

                string trimmedPath = tok.Value.Trim();
                if (trimmedPath.Length == 0)
                {
                    return Error(rawInput, "Usage: CAT <path> [--archive]");
                }

                path = trimmedPath;
            }

            if (path == null)
            {
                return Error(rawInput, "Usage: CAT <path> [--archive]");
            }

            return new ParsedCommand(CommandKind.Cat, rawInput, argument: path, flagArchive: flagArchive);
        }

        private static ParsedCommand ParseRm(string rawInput, string rest)
        {
            if (rest.Length == 0)
            {
                return Error(rawInput, "Usage: RM <path>");
            }

            if (!TryTokenizeArguments(rest, out List<ParsedToken> tokens, out string tokErr))
            {
                return Error(rawInput, tokErr);
            }

            string? path = null;
            for (int i = 0; i < tokens.Count; i++)
            {
                ParsedToken tok = tokens[i];
                if (!tok.WasQuoted && string.Equals(tok.Value, "--archive", StringComparison.OrdinalIgnoreCase))
                {
                    return Error(rawInput, "RM operates on Flash only (host Archive files cannot be deleted from the terminal).");
                }

                if (!tok.WasQuoted && tok.Value.StartsWith("-", StringComparison.Ordinal))
                {
                    return Error(rawInput, $"Unknown RM flag '{tok.Value}'. Usage: RM <path>");
                }

                if (path != null)
                {
                    return Error(rawInput, $"Unexpected argument '{tok.Value}'. Usage: RM <path>");
                }

                string trimmedPath = tok.Value.Trim();
                if (trimmedPath.Length == 0)
                {
                    return Error(rawInput, "Usage: RM <path>");
                }

                path = trimmedPath;
            }

            if (path == null)
            {
                return Error(rawInput, "Usage: RM <path>");
            }

            return new ParsedCommand(CommandKind.Rm, rawInput, argument: path);
        }

        private static bool TryTokenizeArguments(string input, out List<ParsedToken> tokens, out string error)
        {
            tokens = new List<ParsedToken>();
            error = string.Empty;
            int i = 0;

            while (i < input.Length)
            {
                while (i < input.Length && char.IsWhiteSpace(input[i]))
                {
                    i++;
                }

                if (i >= input.Length)
                {
                    break;
                }

                if (input[i] == '"')
                {
                    int closingQuote = input.IndexOf('"', i + 1);
                    if (closingQuote < 0)
                    {
                        error = "Unterminated double quote in path argument.";
                        return false;
                    }

                    if (closingQuote + 1 < input.Length && !char.IsWhiteSpace(input[closingQuote + 1]))
                    {
                        string trailing = input.Substring(closingQuote + 1).Trim();
                        error = $"Unexpected trailing text after quoted path: '{trailing}'.";
                        return false;
                    }

                    tokens.Add(new ParsedToken(input.Substring(i + 1, closingQuote - i - 1), wasQuoted: true));
                    i = closingQuote + 1;
                }
                else
                {
                    int start = i;
                    while (i < input.Length && !char.IsWhiteSpace(input[i]))
                    {
                        i++;
                    }

                    tokens.Add(new ParsedToken(input.Substring(start, i - start), wasQuoted: false));
                }
            }

            return true;
        }

        private static int LastIndexOfWhitespaceOutsideQuotes(string text)
        {
            bool inQuotes = false;
            int lastWs = -1;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (!inQuotes && char.IsWhiteSpace(ch))
                {
                    lastWs = i;
                }
            }

            return lastWs;
        }

        private static bool TryReadFileListObject(string src, ref int pos, out FileListEntry entry, out bool hasEntry)
        {
            entry = default;
            hasEntry = false;
            string name = string.Empty;
            long size = 0L;
            bool hasName = false;

            pos++; // consume '{'
            while (pos < src.Length)
            {
                int prevPos = pos;
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] == ']')
                {
                    return false;
                }

                if (src[pos] == '}')
                {
                    pos++;
                    if (hasName && name.Length > 0)
                    {
                        entry = new FileListEntry(name, size);
                        hasEntry = true;
                    }

                    return true;
                }

                if (src[pos] == ',')
                {
                    pos++;
                    continue;
                }

                if (!TryReadJsonString(src, ref pos, out string key))
                {
                    return false;
                }

                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] != ':')
                {
                    return false;
                }

                pos++; // consume ':'
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length)
                {
                    return false;
                }

                if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase) && src[pos] == '"')
                {
                    if (!TryReadJsonString(src, ref pos, out string parsedName))
                    {
                        return false;
                    }

                    name = parsedName;
                    hasName = true;
                }
                else if (string.Equals(key, "size", StringComparison.OrdinalIgnoreCase))
                {
                    int numStart = pos;
                    while (pos < src.Length && src[pos] >= '0' && src[pos] <= '9')
                    {
                        pos++;
                    }

                    if (pos > numStart &&
                        long.TryParse(src.Substring(numStart, pos - numStart), NumberStyles.None, CultureInfo.InvariantCulture, out long parsedSize))
                    {
                        size = parsedSize;
                    }
                    else
                    {
                        SkipJsonValue(src, ref pos);
                    }
                }
                else
                {
                    int valStart = pos;
                    SkipJsonValue(src, ref pos);
                    if (pos <= valStart)
                    {
                        return false;
                    }
                }

                if (pos <= prevPos)
                {
                    return false;
                }
            }

            return false;
        }

        private static ParsedCommand Error(string rawInput, string message)
        {
            return new ParsedCommand(CommandKind.ParseError, rawInput, errorMessage: message);
        }

        private static void SplitFirstToken(string input, out string verb, out string rest)
        {
            int ws = IndexOfWhitespace(input);
            if (ws < 0)
            {
                verb = input;
                rest = string.Empty;
                return;
            }

            verb = input.Substring(0, ws);
            rest = input.Substring(ws).Trim();
        }

        private static int IndexOfWhitespace(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        private static bool TryParsePathArgument(string rawArg, out string path, out string error)
        {
            string trimmed = rawArg.Trim();
            if (trimmed.Length == 0)
            {
                path = string.Empty;
                error = string.Empty;
                return true;
            }

            if (trimmed[0] == '"')
            {
                int closingQuote = trimmed.IndexOf('"', 1);
                if (closingQuote < 0)
                {
                    path = string.Empty;
                    error = "Unterminated double quote in path argument.";
                    return false;
                }

                string trailing = trimmed.Substring(closingQuote + 1).Trim();
                if (trailing.Length > 0)
                {
                    path = string.Empty;
                    error = $"Unexpected trailing text after quoted path: '{trailing}'.";
                    return false;
                }

                path = trimmed.Substring(1, closingQuote - 1).Trim();
                error = string.Empty;
                return true;
            }

            path = trimmed;
            error = string.Empty;
            return true;
        }

        private static List<string> CollectCommandCandidates(IEnumerable<string>? guestCommands)
        {
            List<string> candidates = new List<string>(BuiltInCommands.Length + 8);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < BuiltInCommands.Length; i++)
            {
                if (seen.Add(BuiltInCommands[i]))
                {
                    candidates.Add(BuiltInCommands[i]);
                }
            }

            if (guestCommands != null)
            {
                foreach (string cmd in guestCommands)
                {
                    if (string.IsNullOrWhiteSpace(cmd))
                    {
                        continue;
                    }

                    string trimmed = cmd.Trim();
                    if (seen.Add(trimmed))
                    {
                        candidates.Add(trimmed);
                    }
                }
            }

            return candidates;
        }

        private static List<string> FilterByPrefix(IReadOnlyList<string> candidates, string prefix)
        {
            List<string> matches = new List<string>();
            for (int i = 0; i < candidates.Count; i++)
            {
                string item = candidates[i];
                if (item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(item);
                }
            }

            return matches;
        }

        private static string LongestCommonPrefix(IReadOnlyList<string> items)
        {
            if (items.Count == 0)
            {
                return string.Empty;
            }

            string first = items[0];
            int length = first.Length;

            for (int i = 1; i < items.Count; i++)
            {
                string other = items[i];
                int maxLen = Math.Min(length, other.Length);
                int j = 0;
                while (j < maxLen && char.ToUpperInvariant(first[j]) == char.ToUpperInvariant(other[j]))
                {
                    j++;
                }

                length = j;
                if (length == 0)
                {
                    break;
                }
            }

            return first.Substring(0, length);
        }

        private static string FormatGuestSignature(in GuestCommandInfo entry)
        {
            if (entry.Args.Length == 0)
            {
                return entry.Name;
            }

            if (entry.Args.StartsWith("<", StringComparison.Ordinal) ||
                entry.Args.StartsWith("[", StringComparison.Ordinal))
            {
                return $"{entry.Name} {entry.Args}";
            }

            return $"{entry.Name} <{entry.Args}>";
        }

        private static List<string> CollectGuestCommandCandidates(IEnumerable<string>? guestCommands)
        {
            List<string> candidates = new List<string>();
            if (guestCommands == null)
            {
                return candidates;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string cmd in guestCommands)
            {
                if (string.IsNullOrWhiteSpace(cmd))
                {
                    continue;
                }

                string trimmed = cmd.Trim();
                if (seen.Add(trimmed))
                {
                    candidates.Add(trimmed);
                }
            }

            return candidates;
        }

        private static List<GuestCommandInfo> ExtractManifestCommands(string? json)
        {
            List<GuestCommandInfo> results = new List<GuestCommandInfo>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return results;
            }

            try
            {
                string src = json!;
                int pos = 0;
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length)
                {
                    return results;
                }

                if (src[pos] == '{')
                {
                    if (!TrySeekCommandsArray(src, ref pos))
                    {
                        return results;
                    }
                }

                if (pos >= src.Length || src[pos] != '[')
                {
                    return results;
                }

                pos++; // consume '['
                while (pos < src.Length)
                {
                    int prevPos = pos;
                    SkipWhitespace(src, ref pos);
                    if (pos >= src.Length || src[pos] == ']' || src[pos] == '}')
                    {
                        break;
                    }

                    if (src[pos] == ',')
                    {
                        pos++;
                        continue;
                    }

                    if (src[pos] == '{')
                    {
                        if (!TryReadCommandObject(src, ref pos, out GuestCommandInfo info, out bool hasCommand))
                        {
                            break;
                        }

                        if (hasCommand)
                        {
                            results.Add(info);
                        }
                    }
                    else
                    {
                        SkipJsonValue(src, ref pos);
                    }

                    if (pos <= prevPos)
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Ignore malformed guest manifests cleanly.
            }

            return results;
        }

        private static bool TrySeekCommandsArray(string src, ref int pos)
        {
            if (src[pos] != '{')
            {
                return false;
            }

            pos++; // consume '{'
            while (pos < src.Length)
            {
                int prevPos = pos;
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] == '}' || src[pos] == ']')
                {
                    return false;
                }

                if (src[pos] == ',')
                {
                    pos++;
                    continue;
                }

                if (!TryReadJsonString(src, ref pos, out string key))
                {
                    return false;
                }

                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] != ':')
                {
                    return false;
                }

                pos++; // consume ':'
                SkipWhitespace(src, ref pos);

                if (string.Equals(key, "commands", StringComparison.OrdinalIgnoreCase) &&
                    pos < src.Length && src[pos] == '[')
                {
                    return true;
                }

                int valStart = pos;
                SkipJsonValue(src, ref pos);
                if (pos <= valStart || pos <= prevPos)
                {
                    return false;
                }
            }

            return false;
        }

        private static bool TryReadCommandObject(string src, ref int pos, out GuestCommandInfo info, out bool hasCommand)
        {
            info = default;
            hasCommand = false;
            string name = string.Empty;
            string args = string.Empty;
            string summary = string.Empty;
            string description = string.Empty;

            pos++; // consume '{'
            while (pos < src.Length)
            {
                int prevPos = pos;
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] == ']')
                {
                    return false;
                }

                if (src[pos] == '}')
                {
                    pos++;
                    if (name.Length > 0)
                    {
                        info = new GuestCommandInfo(name, args, summary.Length > 0 ? summary : description);
                        hasCommand = true;
                    }

                    return true;
                }

                if (src[pos] == ',')
                {
                    pos++;
                    continue;
                }

                if (!TryReadJsonString(src, ref pos, out string key))
                {
                    return false;
                }

                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] != ':')
                {
                    return false;
                }

                pos++; // consume ':'
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length)
                {
                    return false;
                }

                if (src[pos] == '"')
                {
                    if (!TryReadJsonString(src, ref pos, out string value))
                    {
                        return false;
                    }

                    if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                    {
                        name = value.Trim();
                    }
                    else if (string.Equals(key, "args", StringComparison.OrdinalIgnoreCase))
                    {
                        args = value.Trim();
                    }
                    else if (string.Equals(key, "summary", StringComparison.OrdinalIgnoreCase))
                    {
                        summary = value.Trim();
                    }
                    else if (string.Equals(key, "description", StringComparison.OrdinalIgnoreCase))
                    {
                        description = value.Trim();
                    }
                }
                else if (string.Equals(key, "args", StringComparison.OrdinalIgnoreCase) && src[pos] == '[')
                {
                    if (!TryReadArgsArray(src, ref pos, out string parsedArgs))
                    {
                        return false;
                    }

                    args = parsedArgs;
                }
                else
                {
                    int valStart = pos;
                    SkipJsonValue(src, ref pos);
                    if (pos <= valStart)
                    {
                        return false;
                    }
                }

                if (pos <= prevPos)
                {
                    return false;
                }
            }

            return false;
        }

        private static bool TryReadArgsArray(string src, ref int pos, out string formattedArgs)
        {
            formattedArgs = string.Empty;
            if (pos >= src.Length || src[pos] != '[')
            {
                return false;
            }

            List<string> items = new List<string>();
            pos++; // consume '['
            while (pos < src.Length)
            {
                int prevPos = pos;
                SkipWhitespace(src, ref pos);
                if (pos >= src.Length || src[pos] == '}')
                {
                    return false;
                }

                if (src[pos] == ']')
                {
                    pos++;
                    formattedArgs = string.Join(", ", items);
                    return true;
                }

                if (src[pos] == ',')
                {
                    pos++;
                    continue;
                }

                if (src[pos] == '"')
                {
                    if (!TryReadJsonString(src, ref pos, out string argText))
                    {
                        return false;
                    }

                    string trimmed = argText.Trim();
                    if (trimmed.Length > 0)
                    {
                        items.Add(trimmed);
                    }
                }
                else
                {
                    int valStart = pos;
                    SkipJsonValue(src, ref pos);
                    if (pos <= valStart)
                    {
                        return false;
                    }
                }

                if (pos <= prevPos)
                {
                    return false;
                }
            }

            return false;
        }

        private static bool TryReadJsonString(string src, ref int pos, out string value)
        {
            value = string.Empty;
            if (pos >= src.Length || src[pos] != '"')
            {
                return false;
            }

            pos++; // consume opening '"'
            StringBuilder sb = new StringBuilder();
            while (pos < src.Length)
            {
                char ch = src[pos++];
                if (ch == '"')
                {
                    value = sb.ToString();
                    return true;
                }

                if (ch == '\\' && pos < src.Length)
                {
                    char esc = src[pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 4 <= src.Length &&
                                ushort.TryParse(src.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code))
                            {
                                sb.Append((char)code);
                                pos += 4;
                            }
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }

            return false;
        }

        private static void SkipJsonValue(string src, ref int pos)
        {
            SkipWhitespace(src, ref pos);
            if (pos >= src.Length)
            {
                return;
            }

            char ch = src[pos];
            if (ch == '"')
            {
                TryReadJsonString(src, ref pos, out _);
                return;
            }

            if (ch == '{' || ch == '[')
            {
                char open = ch;
                char close = ch == '{' ? '}' : ']';
                int depth = 0;
                while (pos < src.Length)
                {
                    char c = src[pos];
                    if (c == '"')
                    {
                        TryReadJsonString(src, ref pos, out _);
                        continue;
                    }

                    if (c == open)
                    {
                        depth++;
                    }
                    else if (c == close)
                    {
                        depth--;
                        pos++;
                        if (depth <= 0)
                        {
                            return;
                        }

                        continue;
                    }

                    pos++;
                }

                return;
            }

            while (pos < src.Length && src[pos] != ',' && src[pos] != '}' && src[pos] != ']')
            {
                pos++;
            }
        }

        private static void SkipWhitespace(string src, ref int pos)
        {
            while (pos < src.Length && char.IsWhiteSpace(src[pos]))
            {
                pos++;
            }
        }
    }

    /// <summary>
    /// Bounded ring buffer storing recent terminal commands with Up/Down draft preservation.
    /// </summary>
    public sealed class CommandHistory
    {
        private readonly string[] _entries;
        private int _head;
        private int _count;
        private int _offsetFromBottom;
        private string _draft = string.Empty;

        public int Capacity => _entries.Length;
        public int Count => _count;

        public CommandHistory(int capacity = 64)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least 1.");
            }

            _entries = new string[capacity];
        }

        public void Push(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            string trimmed = command.Trim();
            if (_count > 0 && string.Equals(GetChronological(_count - 1), trimmed, StringComparison.Ordinal))
            {
                ResetCursor();
                return;
            }

            int writeIdx;
            if (_count == _entries.Length)
            {
                writeIdx = _head;
                _head = (_head + 1) % _entries.Length;
            }
            else
            {
                writeIdx = (_head + _count) % _entries.Length;
                _count++;
            }

            _entries[writeIdx] = trimmed;
            ResetCursor();
        }

        public string MoveUp(string currentDraft)
        {
            if (_count == 0)
            {
                return currentDraft ?? string.Empty;
            }

            if (_offsetFromBottom == 0)
            {
                _draft = currentDraft ?? string.Empty;
            }

            if (_offsetFromBottom < _count)
            {
                _offsetFromBottom++;
            }

            return GetChronological(_count - _offsetFromBottom);
        }

        public string MoveDown()
        {
            if (_offsetFromBottom == 0)
            {
                return _draft;
            }

            _offsetFromBottom--;
            if (_offsetFromBottom == 0)
            {
                return _draft;
            }

            return GetChronological(_count - _offsetFromBottom);
        }

        public string MoveDown(string currentDraft)
        {
            if (_offsetFromBottom == 0)
            {
                return currentDraft ?? string.Empty;
            }

            return MoveDown();
        }

        public void ResetCursor()
        {
            _offsetFromBottom = 0;
            _draft = string.Empty;
        }

        private string GetChronological(int indexFromOldest)
        {
            return _entries[(_head + indexFromOldest) % _entries.Length];
        }
    }
}
