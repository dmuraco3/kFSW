using System;
using System.Collections.Generic;
using kFSW.Core;
using Xunit;

namespace kWASM.Tests
{
    public sealed class CommandProcessorTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \t  ")]
        public void ParseEmptyAndWhitespace(string? input)
        {
            ParsedCommand parsed = CommandProcessor.Parse(input);
            Assert.Equal(CommandKind.Empty, parsed.Kind);
        }

        [Fact]
        public void ParseNoArgBuiltInsAndRejectExtraArgs()
        {
            Assert.Equal(CommandKind.Status, CommandProcessor.Parse("status").Kind);
            Assert.Equal(CommandKind.Status, CommandProcessor.Parse("  STATUS  ").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("STATUS extra").Kind);

            Assert.Equal(CommandKind.Halt, CommandProcessor.Parse("halt").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("HALT now").Kind);

            Assert.Equal(CommandKind.Resume, CommandProcessor.Parse("resume").Kind);
            Assert.Equal(CommandKind.Resume, CommandProcessor.Parse("  ReSuMe  ").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("RESUME now").Kind);

            Assert.Equal(CommandKind.Reboot, CommandProcessor.Parse("ReBoot").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("REBOOT 1").Kind);

            Assert.Equal(CommandKind.Clear, CommandProcessor.Parse("clear").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("CLEAR now").Kind);

            Assert.Equal(CommandKind.Tlm, CommandProcessor.Parse("tlm").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("TLM raw").Kind);
        }

        [Fact]
        public void ParseLoadUnquotedQuotedAndErrors()
        {
            ParsedCommand unquoted = CommandProcessor.Parse("load telemetry_hello.wasm");
            Assert.Equal(CommandKind.Load, unquoted.Kind);
            Assert.Equal("telemetry_hello.wasm", unquoted.Argument);
            Assert.False(unquoted.FlagKeepState);

            ParsedCommand quoted = CommandProcessor.Parse("LOAD \"my programs/launch v2.wasm\"");
            Assert.Equal(CommandKind.Load, quoted.Kind);
            Assert.Equal("my programs/launch v2.wasm", quoted.Argument);

            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("LOAD").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("LOAD \"\"").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("LOAD \"unterminated.wasm").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("LOAD \"foo.wasm\" trailing").Kind);
        }

        [Fact]
        public void ParseReloadFlags()
        {
            ParsedCommand def = CommandProcessor.Parse("reload");
            Assert.Equal(CommandKind.Reload, def.Kind);
            Assert.True(def.FlagKeepState);

            ParsedCommand keep = CommandProcessor.Parse("RELOAD --keep-state");
            Assert.Equal(CommandKind.Reload, keep.Kind);
            Assert.True(keep.FlagKeepState);

            ParsedCommand clean = CommandProcessor.Parse("RELOAD --CLEAN");
            Assert.Equal(CommandKind.Reload, clean.Kind);
            Assert.False(clean.FlagKeepState);

            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("RELOAD --bogus").Kind);
        }

        [Fact]
        public void ParseAbortFuelPartsInspectArchiveHelp()
        {
            ParsedCommand abortNoArg = CommandProcessor.Parse("abort");
            Assert.Equal(CommandKind.Abort, abortNoArg.Kind);
            Assert.Equal(string.Empty, abortNoArg.Argument);

            ParsedCommand abortWithReason = CommandProcessor.Parse("ABORT booster failure");
            Assert.Equal(CommandKind.Abort, abortWithReason.Kind);
            Assert.Equal("booster failure", abortWithReason.Argument);

            ParsedCommand cyclesEmpty = CommandProcessor.Parse("cycles");
            Assert.Equal(CommandKind.Cycles, cyclesEmpty.Kind);
            Assert.False(cyclesEmpty.HasNumericValue);

            ParsedCommand cyclesValid = CommandProcessor.Parse("CYCLES 5000000");
            Assert.Equal(CommandKind.Cycles, cyclesValid.Kind);
            Assert.True(cyclesValid.HasNumericValue);
            Assert.Equal(5_000_000UL, cyclesValid.NumericValue);

            // Legacy FUEL alias maps to Cycles.
            ParsedCommand fuelAlias = CommandProcessor.Parse("FUEL 123456");
            Assert.Equal(CommandKind.Cycles, fuelAlias.Kind);
            Assert.True(fuelAlias.HasNumericValue);
            Assert.Equal(123_456UL, fuelAlias.NumericValue);

            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("CYCLES 0").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("CYCLES -10").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("CYCLES abc").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("FUEL 0").Kind);

            ParsedCommand partsEmpty = CommandProcessor.Parse("parts");
            Assert.Equal(CommandKind.Parts, partsEmpty.Kind);
            Assert.Equal(string.Empty, partsEmpty.Argument);

            ParsedCommand partsFilter = CommandProcessor.Parse("PARTS engine");
            Assert.Equal(CommandKind.Parts, partsFilter.Kind);
            Assert.Equal("engine", partsFilter.Argument);

            ParsedCommand inspectValid = CommandProcessor.Parse("inspect 0");
            Assert.Equal(CommandKind.Inspect, inspectValid.Kind);
            Assert.Equal(0, inspectValid.PartIndex);

            ParsedCommand inspectHigh = CommandProcessor.Parse("INSPECT 42");
            Assert.Equal(CommandKind.Inspect, inspectHigh.Kind);
            Assert.Equal(42, inspectHigh.PartIndex);

            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("INSPECT").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("INSPECT -1").Kind);
            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("INSPECT pod").Kind);

            ParsedCommand archiveEmpty = CommandProcessor.Parse("archive");
            Assert.Equal(CommandKind.Archive, archiveEmpty.Kind);
            Assert.Equal(string.Empty, archiveEmpty.Argument);

            ParsedCommand archiveUnquoted = CommandProcessor.Parse("ARCHIVE C:\\KSP\\Scripts");
            Assert.Equal(CommandKind.Archive, archiveUnquoted.Kind);
            Assert.Equal("C:\\KSP\\Scripts", archiveUnquoted.Argument);

            ParsedCommand archiveQuoted = CommandProcessor.Parse("ARCHIVE \"C:\\My Scripts\\kFSW\"");
            Assert.Equal(CommandKind.Archive, archiveQuoted.Kind);
            Assert.Equal("C:\\My Scripts\\kFSW", archiveQuoted.Argument);

            Assert.Equal(CommandKind.ParseError, CommandProcessor.Parse("ARCHIVE \"unterminated").Kind);

            ParsedCommand helpEmpty = CommandProcessor.Parse("help");
            Assert.Equal(CommandKind.Help, helpEmpty.Kind);
            Assert.Equal(string.Empty, helpEmpty.Argument);

            ParsedCommand helpTopic = CommandProcessor.Parse("HELP reload");
            Assert.Equal(CommandKind.Help, helpTopic.Kind);
            Assert.Equal("reload", helpTopic.Argument);
        }

        [Fact]
        public void ParseUnknownVerbPassesThroughAsGuestCommandPreservingCase()
        {
            ParsedCommand guest = CommandProcessor.Parse("  SetMode Ascent_Alpha  ");
            Assert.Equal(CommandKind.GuestCommand, guest.Kind);
            Assert.Equal("SetMode Ascent_Alpha", guest.RawInput);
            Assert.Equal("Ascent_Alpha", guest.Argument);
        }

        [Fact]
        public void FormatHelpAndExtractManifestCommandNamesHandleValidEmptyAndMalformedJson()
        {
            const string manifestArray =
                "[{\"name\":\"ping\",\"summary\":\"Reply pong\"},{\"name\":\"test pitch\",\"description\":\"Cycle pitch\"},{\"name\":\"PING\",\"summary\":\"dup\"}]";

            List<string> names = CommandProcessor.ExtractManifestCommandNames(manifestArray);
            Assert.Equal(new[] { "ping", "test pitch" }, names);

            // Wrapped object form {"commands":[...]}
            const string wrappedManifest = "{\"commands\":[{\"name\":\"arm\",\"summary\":\"Arm chute\"}]}";
            Assert.Equal(new[] { "arm" }, CommandProcessor.ExtractManifestCommandNames(wrappedManifest));

            // Empty / null / malformed JSON return empty list safely without hanging.
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames(null));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames(""));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames("{broken json"));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames("[{\"name\":\"unterminated"));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames("42"));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames("[}]"));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames("[{123}]"));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames("[{\"a\":}]"));
            Assert.Empty(CommandProcessor.ExtractManifestCommandNames("{{{"));
            Assert.Contains("Layer 1 Host Commands:", CommandProcessor.FormatHelp(null, "[}]"));
            Assert.Contains("Layer 1 Host Commands:", CommandProcessor.FormatHelp(null, "[{123}]"));
            Assert.Contains("Layer 1 Host Commands:", CommandProcessor.FormatHelp(null, "[{\"a\":}]"));
            Assert.Contains("Layer 1 Host Commands:", CommandProcessor.FormatHelp(null, "{{{"));

            string fullHelp = CommandProcessor.FormatHelp(null, manifestArray);
            Assert.Contains("Layer 1 Host Commands:", fullHelp);
            Assert.Contains("STATUS", fullHelp);
            Assert.Contains("RELOAD [--keep-state|--clean]", fullHelp);
            Assert.Contains("Layer 2 Guest Commands:", fullHelp);
            Assert.Contains("ping", fullHelp);
            Assert.Contains("Reply pong", fullHelp);
            Assert.Contains("test pitch", fullHelp);
            Assert.Contains("Cycle pitch", fullHelp);

            string builtInTopic = CommandProcessor.FormatHelp("reload", manifestArray);
            Assert.Contains("RELOAD [--keep-state|--clean]", builtInTopic);

            string guestTopic = CommandProcessor.FormatHelp("PING", manifestArray);
            Assert.Contains("ping (guest)", guestTopic);
            Assert.Contains("Reply pong", guestTopic);

            string unknownTopic = CommandProcessor.FormatHelp("nope", manifestArray);
            Assert.Contains("Unknown command 'nope'", unknownTopic);
        }

        [Fact]
        public void CompleteLayer1FilesReloadFlagsAndGuestCommands()
        {
            string[] files =
            {
                "telemetry_hello.wasm",
                "my test script.wasm",
                "notes.txt",
                "alpha_one.wasm",
                "alpha_two.wasm",
            };
            string[] guest = { "ping", "test pitch", "test yaw" };

            // Unique Layer 1 prefix
            string completed = CommandProcessor.Complete("sta", files, guest, out IReadOnlyList<string> matches);
            Assert.Equal("STATUS", completed);
            Assert.Equal(new[] { "STATUS" }, matches);

            // Ambiguous Layer 1 prefix returns longest common prefix ("RE")
            completed = CommandProcessor.Complete("r", files, guest, out matches);
            Assert.Equal("RE", completed, ignoreCase: true);
            Assert.Equal(3, matches.Count);
            Assert.Contains("RELOAD", matches);
            Assert.Contains("RESUME", matches);
            Assert.Contains("REBOOT", matches);

            completed = CommandProcessor.Complete("res", files, guest, out matches);
            Assert.Equal("RESUME", completed);
            Assert.Equal(new[] { "RESUME" }, matches);

            completed = CommandProcessor.Complete("cy", files, guest, out matches);
            Assert.Equal("CYCLES", completed);
            Assert.Equal(new[] { "CYCLES" }, matches);

            completed = CommandProcessor.Complete("cl", files, guest, out matches);
            Assert.Equal("CLEAR", completed);
            Assert.Equal(new[] { "CLEAR" }, matches);

            // Guest command completion
            completed = CommandProcessor.Complete("pi", files, guest, out matches);
            Assert.Equal("ping", completed);
            Assert.Equal(new[] { "ping" }, matches);

            // LOAD filters to .wasm only and quotes filenames with spaces
            completed = CommandProcessor.Complete("LOAD my", files, guest, out matches);
            Assert.Equal("LOAD \"my test script.wasm\"", completed);
            Assert.Equal(new[] { "my test script.wasm" }, matches);

            completed = CommandProcessor.Complete("load alpha_", files, guest, out matches);
            Assert.Equal("load alpha_", completed);
            Assert.Equal(new[] { "alpha_one.wasm", "alpha_two.wasm" }, matches);

            completed = CommandProcessor.Complete("LOAD notes", files, guest, out matches);
            Assert.Equal("LOAD notes", completed);
            Assert.Empty(matches);

            // RELOAD flags
            completed = CommandProcessor.Complete("RELOAD --k", files, guest, out matches);
            Assert.Equal("RELOAD --keep-state", completed);
            Assert.Equal(new[] { "--keep-state" }, matches);

            completed = CommandProcessor.Complete("RELOAD --", files, guest, out matches);
            Assert.Equal("RELOAD --", completed);
            Assert.Equal(2, matches.Count);

            // HELP completes both Layer 1 and Layer 2 commands
            completed = CommandProcessor.Complete("HELP test p", files, guest, out matches);
            Assert.Equal("HELP test pitch", completed);
            Assert.Equal(new[] { "test pitch" }, matches);

            // Multi-word guest command tab-completion
            completed = CommandProcessor.Complete("test ", files, guest, out matches);
            Assert.Equal("test ", completed);
            Assert.Equal(2, matches.Count);
            Assert.Contains("test pitch", matches);
            Assert.Contains("test yaw", matches);

            completed = CommandProcessor.Complete("test p", files, guest, out matches);
            Assert.Equal("test pitch", completed);
            Assert.Equal(new[] { "test pitch" }, matches);
        }

        [Fact]
        public void CommandHistoryPushDuplicateSuppressionNavigationDraftAndWrapAround()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new CommandHistory(0));

            var history = new CommandHistory(3);
            Assert.Equal(3, history.Capacity);
            Assert.Equal(0, history.Count);
            Assert.Equal("draft", history.MoveUp("draft"));
            Assert.Equal("draft", history.MoveDown("draft"));

            history.Push("   ");
            Assert.Equal(0, history.Count);

            history.Push("STATUS");
            history.Push("STATUS"); // duplicate suppressed
            Assert.Equal(1, history.Count);

            history.Push("TLM");
            history.Push("HELP");
            Assert.Equal(3, history.Count);

            // Up preserves draft and stops at oldest entry.
            Assert.Equal("HELP", history.MoveUp("in-progress"));
            Assert.Equal("TLM", history.MoveUp("ignored"));
            Assert.Equal("STATUS", history.MoveUp("ignored"));
            Assert.Equal("STATUS", history.MoveUp("ignored"));

            // Down steps forward and restores draft at bottom.
            Assert.Equal("TLM", history.MoveDown());
            Assert.Equal("HELP", history.MoveDown());
            Assert.Equal("in-progress", history.MoveDown());
            Assert.Equal("in-progress", history.MoveDown());

            // Wrap-around drops oldest ("STATUS").
            history.Push("REBOOT");
            Assert.Equal(3, history.Count);
            Assert.Equal("REBOOT", history.MoveUp(""));
            Assert.Equal("HELP", history.MoveUp(""));
            Assert.Equal("TLM", history.MoveUp(""));
            Assert.Equal("TLM", history.MoveUp(""));

            // ResetCursor clears draft and offset.
            history.ResetCursor();
            Assert.Equal(string.Empty, history.MoveDown());
        }

        [Theory]
        [InlineData(true, false, false, false, false)] // Active unpacked flight: FixedUpdate drains everything
        [InlineData(true, true, false, true, true)]    // On-rails timewarp (loaded & packed): Update drains Layer 1 + guest commands
        [InlineData(true, true, true, true, false)]    // Paused during on-rails timewarp: Layer 1 only, defer guest calls
        [InlineData(true, false, true, true, false)]   // Paused in normal flight: Layer 1 only, defer guest calls
        [InlineData(false, false, false, true, false)] // Unloaded vessel: Layer 1 only, defer guest calls
        [InlineData(false, true, false, true, false)]  // Unloaded + packed: Layer 1 only, defer guest calls
        [InlineData(false, false, true, true, false)]  // Unloaded + paused: Layer 1 only, defer guest calls
        [InlineData(false, true, true, true, false)]   // Unloaded + packed + paused: Layer 1 only, defer guest calls
        public void UpdateDrainPolicyHandlesActiveFlightOnRailsWarpUnloadedAndPaused(
            bool vesselLoaded,
            bool vesselPacked,
            bool isPaused,
            bool expectedDrainInUpdate,
            bool expectedAllowGuestInUpdate)
        {
            Assert.Equal(expectedDrainInUpdate, CommandProcessor.ShouldDrainInUpdate(vesselLoaded, vesselPacked, isPaused));
            Assert.Equal(expectedAllowGuestInUpdate, CommandProcessor.ShouldDrainGuestCommandsInUpdate(vesselLoaded, vesselPacked, isPaused));
        }
    }
}
