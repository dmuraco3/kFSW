using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using kFSW.Config;
using kFSW.Core;
using kFSW.Flight;
using kFSW.Parts;
using kFSW.UI;
using KSP.UI.Screens;
using kWASM.Abi;
using kWASM.Abstractions;
using kWASM.Native;
using UnityEngine;

namespace kFSW.Executive
{
    /// <summary>
    /// Flight-scene singleton managing the shared <see cref="IKwasmEngine"/>, registered
    /// <see cref="ModuleKFSWCore"/> flight computers, control authority arbitration, toolbar button,
    /// fault alerts, hot-reload polling, Layer 1 commands, and IMGUI windows.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Flight, false)]
    public sealed class KFSWExecutive : MonoBehaviour
    {
        private const float HotReloadPollIntervalSec = 0.2f;
        private const float HotReloadDebounceSec = 0.2f;
        private const double RadToDeg = 180.0 / Math.PI;
        private const ApplicationLauncher.AppScenes ToolbarScenes =
            ApplicationLauncher.AppScenes.FLIGHT | ApplicationLauncher.AppScenes.MAPVIEW;

        public static KFSWExecutive? Instance { get; private set; }

        public IKwasmEngine? Engine { get; private set; }
        public string EngineLoadError { get; private set; } = string.Empty;
        public ModuleKFSWCore? SelectedCore { get; private set; }
        public IReadOnlyList<ModuleKFSWCore> Cores => _cores;
        public IpcRouter IpcRouter { get; } = new IpcRouter();

        private readonly List<ModuleKFSWCore> _cores = new List<ModuleKFSWCore>();
        private readonly HashSet<ModuleKFSWCore> _faultedCores = new HashSet<ModuleKFSWCore>();
        private readonly Dictionary<ModuleKFSWCore, Vessel?> _coreLastVessel = new Dictionary<ModuleKFSWCore, Vessel?>();
        private readonly Dictionary<ModuleKFSWCore, ulong> _registeredIpcIds = new Dictionary<ModuleKFSWCore, ulong>();
        private readonly Dictionary<ModuleKFSWCore, string> _lastKnownPath = new Dictionary<ModuleKFSWCore, string>();
        private readonly Dictionary<ModuleKFSWCore, DateTime> _lastKnownWriteUtc = new Dictionary<ModuleKFSWCore, DateTime>();
        private readonly Dictionary<ModuleKFSWCore, float> _pendingReloadTime = new Dictionary<ModuleKFSWCore, float>();

        private ApplicationLauncherButton? _appButton;
        private Texture2D? _normalIconTexture;
        private Texture2D? _faultIconTexture;
        private TerminalWindow? _terminal;
        private bool _uiHidden;
        private bool _sceneChanging;
        private float _nextHotReloadPollTime;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }

            Instance = this;
            ArchiveSettings.Load();

            try
            {
                Engine = new KwasmEngine();
                EngineLoadError = string.Empty;
            }
            catch (Exception ex)
            {
                Engine = null;
                EngineLoadError = ex.Message;
                Debug.LogError("[kFSW] Failed to initialize KwasmEngine: " + ex);
                PostColoredMessage(
                    "[kFSW] Native engine failed to load: " + ex.Message,
                    10f,
                    ScreenMessageStyle.UPPER_CENTER,
                    new Color(1f, 0.25f, 0.25f));
            }

            _normalIconTexture = BuildNormalIconTexture();
            _faultIconTexture = BuildFaultIconTexture();

            _terminal = new TerminalWindow(this);
            _terminal.RestoreState(ArchiveSettings.TerminalOpen, ArchiveSettings.TerminalCollapsed);

            GameEvents.onGUIApplicationLauncherReady.Add(OnAppLauncherReady);
            GameEvents.onGUIApplicationLauncherDestroyed.Add(OnAppLauncherDestroyed);
            GameEvents.onHideUI.Add(OnHideUI);
            GameEvents.onShowUI.Add(OnShowUI);
            GameEvents.onGameSceneLoadRequested.Add(OnSceneLoadRequested);
            GameEvents.onVesselChange.Add(OnVesselChange);
            GameEvents.onVesselCreate.Add(OnVesselTopologyEvent);
            GameEvents.onVesselWasModified.Add(OnVesselTopologyEvent);
            GameEvents.onStageSeparation.Add(OnStageSeparateOrUndock);
            GameEvents.onUndock.Add(OnStageSeparateOrUndock);
            GameEvents.onPartCouple.Add(OnPartCouple);
        }

        private void Start()
        {
            if (ApplicationLauncher.Ready && ApplicationLauncher.Instance != null && _appButton == null)
            {
                OnAppLauncherReady();
            }

            PruneDeadCores();
            EnsureValidSelection();
        }

        private void Update()
        {
            float now = Time.unscaledTime;
            if (now < _nextHotReloadPollTime)
            {
                return;
            }

            _nextHotReloadPollTime = now + HotReloadPollIntervalSec;
            PollHotReload(now);
        }

        private void OnGUI()
        {
            if (_uiHidden || _sceneChanging || !HighLogic.LoadedSceneIsFlight)
            {
                _terminal?.ClearInputLock();
                return;
            }

            PruneDeadCores();
            EnsureValidSelection();

            _terminal?.Draw(_uiHidden, SelectedCore, suppressInputLock: _sceneChanging || _uiHidden);
        }

        private void OnDisable()
        {
            _terminal?.ClearInputLock(force: true);
        }

        private void OnDestroy()
        {
            GameEvents.onGUIApplicationLauncherReady.Remove(OnAppLauncherReady);
            GameEvents.onGUIApplicationLauncherDestroyed.Remove(OnAppLauncherDestroyed);
            GameEvents.onHideUI.Remove(OnHideUI);
            GameEvents.onShowUI.Remove(OnShowUI);
            GameEvents.onGameSceneLoadRequested.Remove(OnSceneLoadRequested);
            GameEvents.onVesselChange.Remove(OnVesselChange);
            GameEvents.onVesselCreate.Remove(OnVesselTopologyEvent);
            GameEvents.onVesselWasModified.Remove(OnVesselTopologyEvent);
            GameEvents.onStageSeparation.Remove(OnStageSeparateOrUndock);
            GameEvents.onUndock.Remove(OnStageSeparateOrUndock);
            GameEvents.onPartCouple.Remove(OnPartCouple);

            RemoveToolbarButton();

            _terminal?.ClearInputLock(force: true);
            _terminal?.Dispose();
            _terminal = null;

            if (_normalIconTexture != null)
            {
                Destroy(_normalIconTexture);
                _normalIconTexture = null;
            }

            if (_faultIconTexture != null)
            {
                Destroy(_faultIconTexture);
                _faultIconTexture = null;
            }

            if (Engine != null)
            {
                Engine.Dispose();
                Engine = null;
            }

            _cores.Clear();
            _faultedCores.Clear();
            _coreLastVessel.Clear();
            _registeredIpcIds.Clear();
            IpcRouter.Clear();
            _lastKnownPath.Clear();
            _lastKnownWriteUtc.Clear();
            _pendingReloadTime.Clear();
            SelectedCore = null;

            if (Instance == this)
            {
                Instance = null;
            }
        }

        public void RegisterCore(ModuleKFSWCore core)
        {
            if (core == null)
            {
                return;
            }

            PruneDeadCores();
            if (!_cores.Contains(core))
            {
                _cores.Add(core);
            }

            _coreLastVessel[core] = core.CurrentVessel;
            SyncCoreRegistration(core);

            if (core.IsFaultedOrBrownout)
            {
                _faultedCores.Add(core);
                RefreshToolbarIcon();
            }

            if (SelectedCore == null ||
                (core.CurrentVessel == FlightGlobals.ActiveVessel && SelectedCore.CurrentVessel != FlightGlobals.ActiveVessel))
            {
                SelectedCore = core;
            }

            RecomputeControlAuthorityInternal(core.CurrentVessel);
        }

        public void UnregisterCore(ModuleKFSWCore core)
        {
            if (core == null)
            {
                return;
            }

            Vessel? vessel = core.CurrentVessel;
            _cores.Remove(core);
            _faultedCores.Remove(core);
            _coreLastVessel.Remove(core);
            if (_registeredIpcIds.TryGetValue(core, out ulong registeredIpcId))
            {
                IpcRouter.UnregisterCore(registeredIpcId);
                _registeredIpcIds.Remove(core);
            }
            else
            {
                IpcRouter.UnregisterCore(core.IpcCoreId);
            }

            _lastKnownPath.Remove(core);
            _lastKnownWriteUtc.Remove(core);
            _pendingReloadTime.Remove(core);

            RefreshToolbarIcon();

            if (SelectedCore == core)
            {
                SelectedCore = null;
                EnsureValidSelection();
            }

            RecomputeControlAuthorityInternal(vessel);
        }

        public void OnCoreVesselChanged(ModuleKFSWCore core, Vessel? oldVessel, Vessel? newVessel)
        {
            if (core != null)
            {
                _coreLastVessel[core] = newVessel;
                SyncCoreRegistration(core);
            }

            RecomputeControlAuthority(oldVessel);
            RecomputeControlAuthority(newVessel);
            EnsureValidSelection();
        }

        public void SyncCoreRegistration(ModuleKFSWCore core)
        {
            if (core == null)
            {
                return;
            }

            ulong ipcId = core.IpcCoreId;
            Guid vesselId = core.CurrentVessel != null ? core.CurrentVessel.id : Guid.Empty;

            if (_registeredIpcIds.TryGetValue(core, out ulong existingId))
            {
                if (existingId != ipcId)
                {
                    IpcRouter.UnregisterCore(existingId);
                    IpcRouter.RegisterCore(ipcId, vesselId, core.CpuTag, core.CoreEnabled);
                    _registeredIpcIds[core] = ipcId;
                }
                else
                {
                    IpcRouter.UpdateCore(ipcId, vesselId, core.CpuTag, core.CoreEnabled);
                }
            }
            else
            {
                IpcRouter.RegisterCore(ipcId, vesselId, core.CpuTag, core.CoreEnabled);
                _registeredIpcIds[core] = ipcId;
            }
        }

        public void RecomputeControlAuthority(Vessel? vessel)
        {
            if (vessel == null)
            {
                return;
            }

            PruneDeadCores();
            RecomputeControlAuthorityInternal(vessel);
        }

        private void RecomputeControlAuthorityInternal(Vessel? vessel)
        {
            if (vessel == null)
            {
                return;
            }

            ModuleKFSWCore? winner = null;
            int winnerTier = int.MaxValue;
            uint winnerFlightId = uint.MaxValue;
            uint refId = vessel.referenceTransformId;
            uint rootId = vessel.rootPart != null ? vessel.rootPart.flightID : uint.MaxValue;

            for (int i = 0; i < _cores.Count; i++)
            {
                ModuleKFSWCore core = _cores[i];
                if (core.CurrentVessel != vessel)
                {
                    continue;
                }

                if (!core.CoreEnabled)
                {
                    core.SetControlAuthority(ControlAuthority.Passive);
                    continue;
                }

                uint flightId = core.PartFlightId;
                int tier;
                if (flightId != 0u && flightId == refId)
                {
                    tier = 0;
                }
                else if (flightId != 0u && flightId == rootId)
                {
                    tier = 1;
                }
                else
                {
                    tier = 2;
                }

                if (tier < winnerTier || (tier == winnerTier && flightId < winnerFlightId))
                {
                    winner = core;
                    winnerTier = tier;
                    winnerFlightId = flightId;
                }
            }

            for (int i = 0; i < _cores.Count; i++)
            {
                ModuleKFSWCore core = _cores[i];
                if (core.CurrentVessel != vessel)
                {
                    continue;
                }

                core.SetControlAuthority(core == winner ? ControlAuthority.Active : ControlAuthority.Passive);
            }
        }

        public void CycleSelectedCore(int delta)
        {
            PruneDeadCores();
            if (_cores.Count == 0)
            {
                SelectedCore = null;
                return;
            }

            int idx = SelectedCore != null ? _cores.IndexOf(SelectedCore) : 0;
            if (idx < 0)
            {
                idx = 0;
            }

            int count = _cores.Count;
            int nextIdx = ((idx + delta) % count + count) % count;
            SelectedCore = _cores[nextIdx];
        }

        public void ToggleTerminal()
        {
            if (_terminal == null)
            {
                return;
            }

            if (_terminal.IsVisible)
            {
                CloseTerminal();
            }
            else
            {
                OpenTerminal();
            }
        }

        public void OpenTerminal()
        {
            if (_terminal == null)
            {
                return;
            }

            _terminal.IsVisible = true;
            ArchiveSettings.TerminalOpen = true;
            if (_appButton != null)
            {
                _appButton.SetTrue(false);
            }
        }

        public void CloseTerminal()
        {
            if (_terminal == null)
            {
                return;
            }

            _terminal.IsVisible = false;
            _terminal.ClearInputLock(force: true);
            ArchiveSettings.TerminalOpen = false;
            if (_appButton != null)
            {
                _appButton.SetFalse(false);
            }
        }

        public void NotifyFault(ModuleKFSWCore core, FaultKind kind, string message)
        {
            if (core != null)
            {
                _faultedCores.Add(core);
            }

            RefreshToolbarIcon();

            string name = core != null ? core.DisplayName : "kFSW";
            string kindLabel = kind == FaultKind.OutOfFuel ? "CPU CYCLES" : kind.ToString();
            string text = $"[kFSW {kindLabel}] {name}: {message}";
            PostColoredMessage(text, 8f, ScreenMessageStyle.UPPER_CENTER, new Color(1f, 0.25f, 0.25f));
            Debug.LogError(text);
        }

        public void ClearFault(ModuleKFSWCore core)
        {
            if (core != null)
            {
                _faultedCores.Remove(core);
            }

            PruneDeadFaults();
            RefreshToolbarIcon();
        }

        public void PostHudText(string message, float durationSeconds, uint style, uint rgba)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            ScreenMessageStyle smsStyle = style switch
            {
                0u => ScreenMessageStyle.UPPER_LEFT,
                1u => ScreenMessageStyle.UPPER_CENTER,
                2u => ScreenMessageStyle.UPPER_RIGHT,
                3u => ScreenMessageStyle.LOWER_CENTER,
                _ => ScreenMessageStyle.UPPER_CENTER,
            };

            float safeDuration = float.IsNaN(durationSeconds) || float.IsInfinity(durationSeconds) || durationSeconds <= 0f
                ? 3f
                : durationSeconds;

            if (rgba != 0u)
            {
                byte alpha = (byte)(rgba & 0xFFu);
                if (alpha == 0)
                {
                    alpha = 0xFF;
                }

                Color color = new Color32(
                    (byte)((rgba >> 24) & 0xFFu),
                    (byte)((rgba >> 16) & 0xFFu),
                    (byte)((rgba >> 8) & 0xFFu),
                    alpha);
                PostColoredMessage(message, safeDuration, smsStyle, color);
            }
            else
            {
                ScreenMessages.PostScreenMessage(SanitizeRichText(message), safeDuration, smsStyle);
            }
        }

        public void ExecuteCommand(ModuleKFSWCore core, string rawInput)
        {
            if (core == null)
            {
                return;
            }

            ParsedCommand parsed = CommandProcessor.Parse(rawInput);
            if (parsed.Kind == CommandKind.Empty)
            {
                return;
            }

            if (parsed.Kind == CommandKind.Clear)
            {
                if (_terminal != null)
                {
                    _terminal.ClearLog(core);
                }
                else
                {
                    core.LogBuffer.Clear();
                }

                return;
            }

            core.Log(LogLevel.Host, "> " + parsed.RawInput);

            switch (parsed.Kind)
            {
                case CommandKind.Status:
                    ExecuteStatus(core);
                    break;

                case CommandKind.Load:
                    core.EnqueueLoad(parsed.Argument, keepState: false);
                    break;

                case CommandKind.Reload:
                    core.EnqueueReload(parsed.FlagKeepState);
                    break;

                case CommandKind.Halt:
                    core.EnqueueHalt();
                    break;

                case CommandKind.Resume:
                    core.EnqueueResume();
                    break;

                case CommandKind.Reboot:
                    core.EnqueueReboot();
                    break;

                case CommandKind.Abort:
                    core.EnqueueAbort(parsed.Argument);
                    break;

                case CommandKind.Cycles:
                    ExecuteCycles(core, parsed);
                    break;

                case CommandKind.Parts:
                    ExecuteParts(core, parsed.Argument);
                    break;

                case CommandKind.Inspect:
                    ExecuteInspect(core, parsed.PartIndex);
                    break;

                case CommandKind.Tlm:
                    ExecuteTlm(core);
                    break;

                case CommandKind.Ls:
                    ExecuteLs(core, parsed.Argument);
                    break;

                case CommandKind.Cat:
                    ExecuteCat(core, parsed);
                    break;

                case CommandKind.Rm:
                    ExecuteRm(core, parsed.Argument);
                    break;

                case CommandKind.Archive:
                    ExecuteArchive(core, parsed.Argument);
                    break;

                case CommandKind.Tag:
                    ExecuteTag(core, parsed);
                    break;

                case CommandKind.Help:
                    ExecuteHelp(core, parsed.Argument);
                    break;

                case CommandKind.GuestCommand:
                    core.EnqueueGuestCommand(parsed.RawInput);
                    break;

                case CommandKind.ParseError:
                    core.Log(LogLevel.Error, parsed.ErrorMessage);
                    break;
            }
        }

        private static void ExecuteStatus(ModuleKFSWCore core)
        {
            string sha = core.LoadedProgramSha256 ?? string.Empty;
            string shaShort = sha.Length > 12 ? sha.Substring(0, 12) : (sha.Length > 0 ? sha : "<none>");
            string prog = string.IsNullOrEmpty(core.LoadedProgramPath) ? "<none>" : core.LoadedProgramPath;
            string err = string.IsNullOrEmpty(core.LastError) ? "<none>" : core.LastError;

            string faultLabel = core.LastFaultKind == FaultKind.OutOfFuel ? "CycleLimitExceeded" : core.LastFaultKind.ToString();
            core.Log(LogLevel.Host, $"CPU: {core.DisplayName} | State: {core.State} | Auth: {(core.HasControlAuthority ? "ACTIVE" : "PASSIVE")}");
            core.Log(LogLevel.Host, $"Program: {prog} (sha256: {shaShort})");
            core.Log(LogLevel.Host, $"Cycles: last={core.LastFuelUsed} peak={core.PeakFuelUsed} limit={core.FuelBudget}");
            core.Log(LogLevel.Host, $"Fault: {faultLabel} | LastError: {err}");
        }

        private static void ExecuteCycles(ModuleKFSWCore core, ParsedCommand parsed)
        {
            if (parsed.HasNumericValue)
            {
                core.SetFuelBudget(parsed.NumericValue);
            }

            ulong limit = core.FuelBudget;
            ulong last = core.LastFuelUsed;
            double pct = limit > 0UL ? 100.0 * last / limit : 0.0;
            core.Log(LogLevel.Host, $"Cycles: last={last} ({pct:F1}%), peak={core.PeakFuelUsed}, limit={limit}");
        }

        private static void ExecuteParts(ModuleKFSWCore core, string filter)
        {
            Vessel? vessel = core.CurrentVessel;
            if (vessel == null || vessel.Parts == null)
            {
                core.Log(LogLevel.Error, "No vessel attached.");
                return;
            }

            bool hasFilter = !string.IsNullOrEmpty(filter);
            int matched = 0;

            for (int i = 0; i < vessel.Parts.Count; i++)
            {
                Part part = vessel.Parts[i];
                if (part == null)
                {
                    continue;
                }

                string partName = part.name ?? string.Empty;
                string title = part.partInfo != null ? (part.partInfo.title ?? string.Empty) : partName;

                if (hasFilter &&
                    partName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    title.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                ModuleKFSWCore? partCore = part.FindModuleImplementing<ModuleKFSWCore>();
                string cpuSuffix = partCore != null && !string.IsNullOrEmpty(partCore.CpuTag)
                    ? $" | cpuTag {partCore.CpuTag}"
                    : string.Empty;

                core.Log(LogLevel.Host, $"[{i}] {partName} ({title}) | stage {part.inverseStage} | flightID {part.flightID}{cpuSuffix}");
                matched++;
            }

            if (matched == 0)
            {
                core.Log(LogLevel.Host, hasFilter ? $"No parts matching '{filter}'." : "Vessel has no parts.");
            }
        }

        private static void ExecuteInspect(ModuleKFSWCore core, int partIndex)
        {
            Vessel? vessel = core.CurrentVessel;
            if (vessel == null || vessel.Parts == null)
            {
                core.Log(LogLevel.Error, "No vessel attached.");
                return;
            }

            if (partIndex < 0 || partIndex >= vessel.Parts.Count)
            {
                core.Log(LogLevel.Error, $"Part index {partIndex} out of range (0..{vessel.Parts.Count - 1}).");
                return;
            }

            Part part = vessel.Parts[partIndex];
            if (part == null)
            {
                core.Log(LogLevel.Error, $"Part [{partIndex}] is null.");
                return;
            }

            string title = part.partInfo != null ? (part.partInfo.title ?? part.name) : part.name;
            core.Log(LogLevel.Host, $"Part [{partIndex}] {part.name} ({title}) | stage {part.inverseStage} | flightID {part.flightID}");

            if (part.Modules == null || part.Modules.Count == 0)
            {
                core.Log(LogLevel.Host, "  (no PartModules)");
                return;
            }

            for (int m = 0; m < part.Modules.Count; m++)
            {
                PartModule mod = part.Modules[m];
                if (mod == null)
                {
                    continue;
                }

                core.Log(LogLevel.Host, $"  Module: {mod.moduleName}");

                if (mod.Fields != null)
                {
                    foreach (BaseField field in mod.Fields)
                    {
                        if (field == null)
                        {
                            continue;
                        }

                        string valText;
                        try
                        {
                            object? val = field.GetValue(mod);
                            valText = val != null ? Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty : "<null>";
                        }
                        catch (Exception ex)
                        {
                            valText = $"<err: {ex.Message}>";
                        }

                        string gui = string.IsNullOrEmpty(field.guiName) ? string.Empty : $" ({field.guiName})";
                        core.Log(LogLevel.Host, $"    F: {field.name}{gui} = {valText}");
                    }
                }

                if (mod.Events != null)
                {
                    foreach (BaseEvent evt in mod.Events)
                    {
                        if (evt == null)
                        {
                            continue;
                        }

                        string gui = string.IsNullOrEmpty(evt.guiName) ? string.Empty : $" ({evt.guiName})";
                        string state = evt.active ? "active" : "inactive";
                        core.Log(LogLevel.Host, $"    E: {evt.name}{gui} [{state}]");
                    }
                }

                if (mod.Actions != null)
                {
                    foreach (BaseAction act in mod.Actions)
                    {
                        if (act == null)
                        {
                            continue;
                        }

                        string gui = string.IsNullOrEmpty(act.guiName) ? string.Empty : $" ({act.guiName})";
                        core.Log(LogLevel.Host, $"    A: {act.name}{gui}");
                    }
                }
            }
        }

        private static void ExecuteTlm(ModuleKFSWCore core)
        {
            TelemetryFrame tlm = core.LastTelemetry;
            double posMag = VecMag(tlm.PosEci);
            double velMag = VecMag(tlm.VelEci);
            double srfMag = VecMag(tlm.VelSrf);
            Situation sit = (Situation)tlm.Situation;

            core.Log(LogLevel.Host, FormattableString.Invariant(
                $"ALT ASL={tlm.AltitudeAsl:F1}m RADAR={tlm.AltitudeRadar:F1}m | LAT={tlm.Latitude * RadToDeg:F4}deg LON={tlm.Longitude * RadToDeg:F4}deg"));
            core.Log(LogLevel.Host, FormattableString.Invariant(
                $"POS={posMag:F1}m | VEL={velMag:F2}m/s | SRF={srfMag:F2}m/s"));
            core.Log(LogLevel.Host, FormattableString.Invariant(
                $"Ap={tlm.Apoapsis:F1}m Pe={tlm.Periapsis:F1}m Ecc={tlm.Eccentricity:F5} Inc={tlm.Inclination * RadToDeg:F3}deg T-Ap={tlm.TimeToAp:F1}s T-Pe={tlm.TimeToPe:F1}s"));
            core.Log(LogLevel.Host, FormattableString.Invariant(
                $"ATT=({tlm.AttitudeEci.X:F4}, {tlm.AttitudeEci.Y:F4}, {tlm.AttitudeEci.Z:F4}, {tlm.AttitudeEci.W:F4}) | W=({tlm.AngVelBody.X:F4}, {tlm.AngVelBody.Y:F4}, {tlm.AngVelBody.Z:F4}) rad/s"));
            core.Log(LogLevel.Host, FormattableString.Invariant(
                $"MASS={tlm.Mass:F1}kg | THRUST={tlm.CurrentThrust:F0}/{tlm.MaxThrust:F0}N | q={tlm.DynamicPressure:F1}Pa P={tlm.StaticPressure:F1}Pa"));
            core.Log(LogLevel.Host, FormattableString.Invariant(
                $"EC={tlm.ElectricCharge:F1}/{tlm.ElectricChargeMax:F1} | STAGE={tlm.CurrentStage} | SIT={sit}"));
        }

        private static void ExecuteLs(ModuleKFSWCore core, string volume)
        {
            if (string.Equals(volume, "archive", StringComparison.OrdinalIgnoreCase))
            {
                if (!StorageAndIpcService.TryListArchiveForTerminal(
                    out string archiveDir,
                    out IReadOnlyList<StorageAndIpcService.ArchiveEntry> archiveEntries,
                    out string error))
                {
                    core.Log(LogLevel.Error, error);
                    return;
                }

                core.Log(LogLevel.Host, FormattableString.Invariant($"Archive: {archiveDir} ({archiveEntries.Count} file(s))"));
                if (archiveEntries.Count == 0)
                {
                    core.Log(LogLevel.Host, "  (empty)");
                    return;
                }

                for (int i = 0; i < archiveEntries.Count; i++)
                {
                    StorageAndIpcService.ArchiveEntry entry = archiveEntries[i];
                    core.Log(LogLevel.Host, FormattableString.Invariant($"  {entry.Name} ({entry.Size} B)"));
                }

                return;
            }

            List<FileListEntry> flashEntries = CommandProcessor.ParseFileListJson(core.Flash.ListJson());
            int used = core.Flash.UsedBytes;
            int quota = core.Flash.QuotaBytes;
            string quotaText = quota % 1024 == 0
                ? FormattableString.Invariant($"{quota / 1024} KiB")
                : FormattableString.Invariant($"{quota} B");

            core.Log(LogLevel.Host, FormattableString.Invariant($"Flash: {flashEntries.Count} file(s), {used} B / {quotaText}"));
            if (flashEntries.Count == 0)
            {
                core.Log(LogLevel.Host, "  (empty)");
                return;
            }

            for (int i = 0; i < flashEntries.Count; i++)
            {
                FileListEntry entry = flashEntries[i];
                core.Log(LogLevel.Host, FormattableString.Invariant($"  {entry.Name} ({entry.Size} B)"));
            }
        }

        private static void ExecuteCat(ModuleKFSWCore core, ParsedCommand parsed)
        {
            byte[] data;
            if (parsed.FlagArchive)
            {
                if (!StorageAndIpcService.TryReadArchiveForTerminal(parsed.Argument, out data, out string error))
                {
                    core.Log(LogLevel.Error, error);
                    return;
                }
            }
            else
            {
                AbiError err = core.Flash.Read(parsed.Argument, out data);
                if (err == AbiError.NotFound)
                {
                    core.Log(LogLevel.Error, $"File not found on Flash: {parsed.Argument}");
                    return;
                }

                if (err == AbiError.InvalidArg)
                {
                    core.Log(LogLevel.Error, $"Invalid path: {parsed.Argument}");
                    return;
                }

                if (err != AbiError.Ok)
                {
                    core.Log(LogLevel.Error, $"Failed to read '{parsed.Argument}' ({err}).");
                    return;
                }
            }

            string formatted = CommandProcessor.FormatCatOutput(parsed.Argument, data, out bool isBinary, out bool isEmpty);
            if (isBinary)
            {
                core.Log(LogLevel.Host, formatted);
                return;
            }

            if (isEmpty)
            {
                core.Log(LogLevel.Host, "(empty file, 0 B)");
                return;
            }

            if (formatted.EndsWith("\n", StringComparison.Ordinal))
            {
                formatted = formatted.Substring(0, formatted.Length - 1);
            }

            string[] lines = formatted.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                core.Log(LogLevel.Host, lines[i]);
            }
        }

        private static void ExecuteRm(ModuleKFSWCore core, string path)
        {
            AbiError err = core.Flash.Delete(path);
            switch (err)
            {
                case AbiError.Ok:
                    string displayPath = FlashVolume.TryNormalizePath(path, out string normalized) ? normalized : path;
                    core.Log(LogLevel.Host, $"Deleted '{displayPath}' from Flash.");
                    break;
                case AbiError.NotFound:
                    core.Log(LogLevel.Error, $"File not found: {path}");
                    break;
                case AbiError.InvalidArg:
                    core.Log(LogLevel.Error, $"Invalid path: {path}");
                    break;
                default:
                    core.Log(LogLevel.Error, $"Failed to delete '{path}' ({err}).");
                    break;
            }
        }

        private static void ExecuteArchive(ModuleKFSWCore core, string argument)
        {
            if (string.IsNullOrEmpty(argument))
            {
                string dir = ArchiveSettings.GetArchiveDirectory();
                core.Log(LogLevel.Host, "Archive: " + dir);
                string[] files = ArchiveSettings.ListWasmFiles();
                if (files.Length == 0)
                {
                    core.Log(LogLevel.Host, "  (no .wasm files found)");
                }
                else
                {
                    for (int i = 0; i < files.Length; i++)
                    {
                        core.Log(LogLevel.Host, "  " + files[i]);
                    }
                }

                return;
            }

            if (string.Equals(argument, "default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(argument, "reset", StringComparison.OrdinalIgnoreCase))
            {
                ArchiveSettings.ResetArchiveDirectory();
                core.Log(LogLevel.Host, "Archive reset to default: " + ArchiveSettings.GetArchiveDirectory());
                return;
            }

            if (ArchiveSettings.SetArchiveDirectory(argument, out string error))
            {
                core.Log(LogLevel.Host, "Archive set to: " + ArchiveSettings.GetArchiveDirectory());
            }
            else
            {
                core.Log(LogLevel.Error, error);
            }
        }

        private static void ExecuteTag(ModuleKFSWCore core, ParsedCommand parsed)
        {
            if (!parsed.HasArgument)
            {
                string current = string.IsNullOrEmpty(core.CpuTag) ? "(untagged)" : core.CpuTag;
                core.Log(LogLevel.Host, "CPU tag: " + current);
                return;
            }

            if (!core.TrySetCpuTag(parsed.Argument, out string error))
            {
                core.Log(LogLevel.Error, error);
                return;
            }

            string updated = string.IsNullOrEmpty(core.CpuTag) ? "(untagged)" : core.CpuTag;
            core.Log(LogLevel.Host, "CPU tag set to: " + updated);
        }

        private static void ExecuteHelp(ModuleKFSWCore core, string topic)
        {
            string helpText = CommandProcessor.FormatHelp(topic, core.CommandManifestJson);
            string[] lines = helpText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                core.Log(LogLevel.Host, lines[i]);
            }
        }

        private void PollHotReload(float now)
        {
            PruneDeadCores();

            for (int i = 0; i < _cores.Count; i++)
            {
                ModuleKFSWCore core = _cores[i];
                string path = core.LoadedProgramPath ?? string.Empty;
                if (!core.HotReloadEnabled || path.Length == 0 || core.State == VmState.Idle)
                {
                    _lastKnownPath.Remove(core);
                    _lastKnownWriteUtc.Remove(core);
                    _pendingReloadTime.Remove(core);
                    continue;
                }

                DateTime writeUtc;
                try
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    writeUtc = File.GetLastWriteTimeUtc(path);
                }
                catch
                {
                    continue;
                }

                if (!_lastKnownPath.TryGetValue(core, out string prevPath) ||
                    !string.Equals(prevPath, path, StringComparison.OrdinalIgnoreCase) ||
                    !_lastKnownWriteUtc.TryGetValue(core, out DateTime prevWriteUtc))
                {
                    _lastKnownPath[core] = path;
                    _lastKnownWriteUtc[core] = writeUtc;
                    _pendingReloadTime.Remove(core);
                    continue;
                }

                if (writeUtc != prevWriteUtc)
                {
                    _lastKnownWriteUtc[core] = writeUtc;
                    _pendingReloadTime[core] = now + HotReloadDebounceSec;
                    continue;
                }

                if (_pendingReloadTime.TryGetValue(core, out float triggerTime) && now >= triggerTime)
                {
                    if (!TryValidateWasmFileReady(path))
                    {
                        // Keep waiting for subsequent poll ticks until file is readable and contains valid WASM magic.
                        _pendingReloadTime[core] = now + HotReloadDebounceSec;
                        continue;
                    }

                    _pendingReloadTime.Remove(core);
                    core.Log(LogLevel.Host, "Hot-reload detected file change: " + Path.GetFileName(path));
                    core.EnqueueReload(keepState: true);
                }
            }
        }

        private static bool TryValidateWasmFileReady(string path)
        {
            try
            {
                using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length < 8)
                {
                    return false;
                }

                byte[] magic = new byte[4];
                int read = fs.Read(magic, 0, 4);
                return read == 4 &&
                    magic[0] == 0x00 &&
                    magic[1] == 0x61 &&
                    magic[2] == 0x73 &&
                    magic[3] == 0x6D;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private void OnAppLauncherReady()
        {
            if (_appButton != null || ApplicationLauncher.Instance == null)
            {
                return;
            }

            Texture2D? icon = _faultedCores.Count > 0 ? _faultIconTexture : _normalIconTexture;
            _appButton = ApplicationLauncher.Instance.AddModApplication(
                OnToolbarTrue,
                OnToolbarFalse,
                null,
                null,
                null,
                null,
                ToolbarScenes,
                icon);

            if (_appButton != null && _terminal != null && _terminal.IsVisible)
            {
                _appButton.SetTrue(false);
            }
        }

        private void OnAppLauncherDestroyed()
        {
            RemoveToolbarButton();
        }

        private void RemoveToolbarButton()
        {
            if (_appButton != null && ApplicationLauncher.Instance != null)
            {
                ApplicationLauncher.Instance.RemoveModApplication(_appButton);
            }

            _appButton = null;
        }

        private void OnToolbarTrue()
        {
            if (_terminal != null)
            {
                _terminal.IsVisible = true;
            }

            ArchiveSettings.TerminalOpen = true;
        }

        private void OnToolbarFalse()
        {
            if (_terminal != null)
            {
                _terminal.IsVisible = false;
                _terminal.ClearInputLock(force: true);
            }

            ArchiveSettings.TerminalOpen = false;
        }

        private void OnHideUI()
        {
            _uiHidden = true;
            _terminal?.ClearInputLock(force: true);
        }

        private void OnShowUI()
        {
            _uiHidden = false;
        }

        private void OnSceneLoadRequested(GameScenes scene)
        {
            _sceneChanging = true;
            _terminal?.ClearInputLock(force: true);
        }

        private void OnVesselChange(Vessel vessel)
        {
            HandleTopologyChanged(vessel);

            SelectedCore = null;
            for (int i = 0; i < _cores.Count; i++)
            {
                if (_cores[i].CurrentVessel == vessel)
                {
                    SelectedCore = _cores[i];
                    break;
                }
            }

            EnsureValidSelection();
        }

        private void OnVesselTopologyEvent(Vessel vessel)
        {
            HandleTopologyChanged(vessel);
        }

        private void OnStageSeparateOrUndock(EventReport report)
        {
            Vessel? originVessel = report != null && report.origin != null ? report.origin.vessel : null;
            HandleTopologyChanged(originVessel);
        }

        private void OnPartCouple(GameEvents.FromToAction<Part, Part> data)
        {
            Vessel? toVessel = data.to != null ? data.to.vessel : null;
            Vessel? fromVessel = data.from != null ? data.from.vessel : null;
            HandleTopologyChanged(toVessel ?? fromVessel);
        }

        private void HandleTopologyChanged(Vessel? hintVessel)
        {
            PruneDeadCores();

            HashSet<Vessel> affectedVessels = new HashSet<Vessel>();
            if (hintVessel != null)
            {
                affectedVessels.Add(hintVessel);
            }

            ModuleKFSWCore[] coresSnapshot = _cores.ToArray();
            for (int i = 0; i < coresSnapshot.Length; i++)
            {
                ModuleKFSWCore core = coresSnapshot[i];
                if (core == null)
                {
                    continue;
                }

                core.SyncVesselBinding();

                Vessel? currentVessel = core.CurrentVessel;
                if (_coreLastVessel.TryGetValue(core, out Vessel? prevVessel) && prevVessel != currentVessel)
                {
                    _coreLastVessel[core] = currentVessel;
                    if (prevVessel != null)
                    {
                        affectedVessels.Add(prevVessel);
                    }
                }

                if (currentVessel != null && (hintVessel == null || currentVessel == hintVessel || prevVessel != currentVessel))
                {
                    affectedVessels.Add(currentVessel);
                }

                SyncCoreRegistration(core);
            }

            foreach (Vessel vessel in affectedVessels)
            {
                RecomputeControlAuthorityInternal(vessel);
            }

            EnsureValidSelection();
        }

        private void RefreshToolbarIcon()
        {
            if (_appButton == null)
            {
                return;
            }

            Texture2D? target = _faultedCores.Count > 0 ? _faultIconTexture : _normalIconTexture;
            if (target != null)
            {
                _appButton.SetTexture(target);
            }
        }

        private void PruneDeadCores()
        {
            bool removedAny = false;
            bool faultRemoved = false;
            HashSet<Vessel>? affectedVessels = null;

            for (int i = _cores.Count - 1; i >= 0; i--)
            {
                ModuleKFSWCore core = _cores[i];
                if (core == null)
                {
                    _cores.RemoveAt(i);
                    removedAny = true;

                    if (!ReferenceEquals(core, null))
                    {
                        if (_coreLastVessel.TryGetValue(core, out Vessel? oldVessel))
                        {
                            _coreLastVessel.Remove(core);
                            if (oldVessel != null)
                            {
                                affectedVessels ??= new HashSet<Vessel>();
                                affectedVessels.Add(oldVessel);
                            }
                        }

                        if (_faultedCores.Remove(core))
                        {
                            faultRemoved = true;
                        }

                        if (_registeredIpcIds.TryGetValue(core, out ulong deadIpcId))
                        {
                            IpcRouter.UnregisterCore(deadIpcId);
                            _registeredIpcIds.Remove(core);
                        }

                        _lastKnownPath.Remove(core);
                        _lastKnownWriteUtc.Remove(core);
                        _pendingReloadTime.Remove(core);
                    }
                }
            }

            if (PruneDeadFaults())
            {
                faultRemoved = true;
            }

            if (faultRemoved)
            {
                RefreshToolbarIcon();
            }

            if (affectedVessels != null)
            {
                foreach (Vessel vessel in affectedVessels)
                {
                    RecomputeControlAuthorityInternal(vessel);
                }
            }

            if (removedAny && SelectedCore == null)
            {
                EnsureValidSelection();
            }
        }

        private bool PruneDeadFaults()
        {
            if (_faultedCores.Count == 0)
            {
                return false;
            }

            List<ModuleKFSWCore>? dead = null;
            foreach (ModuleKFSWCore core in _faultedCores)
            {
                if (core == null)
                {
                    dead ??= new List<ModuleKFSWCore>();
                    dead.Add(core!);
                }
            }

            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    _faultedCores.Remove(dead[i]);
                }

                return true;
            }

            return false;
        }

        private void EnsureValidSelection()
        {
            if (SelectedCore != null && _cores.Contains(SelectedCore))
            {
                return;
            }

            SelectedCore = null;
            Vessel? active = FlightGlobals.ActiveVessel;
            if (active != null)
            {
                for (int i = 0; i < _cores.Count; i++)
                {
                    if (_cores[i].CurrentVessel == active)
                    {
                        SelectedCore = _cores[i];
                        return;
                    }
                }
            }
        }

        private static double VecMag(in Vec3d v)
        {
            return Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        }

        private static void PostColoredMessage(string message, float durationSeconds, ScreenMessageStyle style, Color color)
        {
            string hex = ColorUtility.ToHtmlStringRGBA(color);
            string safeMessage = SanitizeRichText(message);
            ScreenMessages.PostScreenMessage($"<color=#{hex}>{safeMessage}</color>", durationSeconds, style);
        }

        private static string SanitizeRichText(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return string.Empty;
            }

            int needsSanitize = -1;
            for (int i = 0; i < message.Length; i++)
            {
                char ch = message[i];
                if (ch == '\0' || ch == '\x1b' || ch == '<' || ch == '>')
                {
                    needsSanitize = i;
                    break;
                }
            }

            if (needsSanitize < 0)
            {
                return message;
            }

            System.Text.StringBuilder sb = new System.Text.StringBuilder(message.Length);
            if (needsSanitize > 0)
            {
                sb.Append(message, 0, needsSanitize);
            }

            for (int i = needsSanitize; i < message.Length; i++)
            {
                char ch = message[i];
                if (ch == '\0' || ch == '\x1b')
                {
                    continue;
                }

                if (ch == '<')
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

            return sb.ToString();
        }

        private static Texture2D BuildNormalIconTexture()
        {
            Color bg = new Color(0.08f, 0.12f, 0.16f, 1f);
            Color border = new Color(0.20f, 0.84f, 0.78f, 1f);
            Color glyph = new Color(0.32f, 0.96f, 0.68f, 1f);
            return CreateGlyphIcon(bg, border, glyph, isFault: false);
        }

        private static Texture2D BuildFaultIconTexture()
        {
            Color bg = new Color(0.20f, 0.05f, 0.06f, 1f);
            Color border = new Color(1.00f, 0.24f, 0.24f, 1f);
            Color glyph = new Color(1.00f, 0.36f, 0.32f, 1f);
            return CreateGlyphIcon(bg, border, glyph, isFault: true);
        }

        private static Texture2D CreateGlyphIcon(Color bg, Color border, Color glyph, bool isFault)
        {
            const int size = 38;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point,
            };

            Color[] pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool isBorder = x < 3 || x >= size - 3 || y < 3 || y >= size - 3;
                    pixels[y * size + x] = isBorder ? border : bg;
                }
            }

            if (!isFault)
            {
                // Minimal circuit motif + "FW" bitmap glyphs (3x5 and 5x5 scaled by 2x, centered).
                DrawBitmap(pixels, size, 10, 14, 2, glyph, new[]
                {
                    "###",
                    "#..",
                    "##.",
                    "#..",
                    "#..",
                });
                DrawBitmap(pixels, size, 19, 14, 2, glyph, new[]
                {
                    "#...#",
                    "#...#",
                    "#.#.#",
                    "##.##",
                    "#...#",
                });
                // Small corner pins.
                FillRect(pixels, size, 6, 6, 3, 2, border);
                FillRect(pixels, size, 29, 6, 3, 2, border);
                FillRect(pixels, size, 6, 30, 3, 2, border);
                FillRect(pixels, size, 29, 30, 3, 2, border);
            }
            else
            {
                // High-visibility "!" fault badge.
                DrawBitmap(pixels, size, 16, 10, 2, glyph, new[]
                {
                    "###",
                    "###",
                    "###",
                    "###",
                    ".#.",
                    "...",
                    "###",
                    "###",
                });
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static void DrawBitmap(Color[] pixels, int texSize, int startX, int startY, int scale, Color color, string[] rows)
        {
            for (int r = 0; r < rows.Length; r++)
            {
                string row = rows[r];
                int yBase = texSize - 1 - (startY + r * scale);
                for (int c = 0; c < row.Length; c++)
                {
                    if (row[c] != '#')
                    {
                        continue;
                    }

                    int xBase = startX + c * scale;
                    for (int dy = 0; dy < scale; dy++)
                    {
                        int py = yBase - dy;
                        if (py < 0 || py >= texSize)
                        {
                            continue;
                        }

                        for (int dx = 0; dx < scale; dx++)
                        {
                            int px = xBase + dx;
                            if (px >= 0 && px < texSize)
                            {
                                pixels[py * texSize + px] = color;
                            }
                        }
                    }
                }
            }
        }

        private static void FillRect(Color[] pixels, int texSize, int x, int y, int w, int h, Color color)
        {
            for (int dy = 0; dy < h; dy++)
            {
                int py = y + dy;
                if (py < 0 || py >= texSize)
                {
                    continue;
                }

                for (int dx = 0; dx < w; dx++)
                {
                    int px = x + dx;
                    if (px >= 0 && px < texSize)
                    {
                        pixels[py * texSize + px] = color;
                    }
                }
            }
        }
    }
}
