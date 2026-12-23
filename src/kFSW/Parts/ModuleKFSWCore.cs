using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using kFSW.Config;
using kFSW.Core;
using kFSW.Executive;
using kFSW.Flight;
using kWASM.Abi;
using kWASM.Abstractions;
using UnityEngine;

namespace kFSW.Parts
{
    /// <summary>
    /// Onboard kFSW flight computer <see cref="PartModule"/> hosting an isolated, fuel-metered WASM VM instance.
    /// </summary>
    public sealed class ModuleKFSWCore : PartModule
    {
        private const int MaxQueuedActions = 64;
        private const int IdleSampleIntervalTicks = 24;
        private const long MaxWasmFileBytes = 16L * 1024 * 1024;
        private const int MaxFlashFileNodes = 512;
        private const float CapabilityWarnCooldownSec = 5f;
        private const string HexAlphabet = "0123456789abcdef";
        private const string FlashFileNodeName = "FLASH_FILE";

        private enum PendingActionKind
        {
            Load,
            LoadSaved,
            Reload,
            Halt,
            Resume,
            Reboot,
            Abort,
            GuestCommand,
        }

        private readonly struct SavedRestoreInfo
        {
            public readonly VmState TargetState;
            public readonly VmState PreBrownoutState;

            public SavedRestoreInfo(VmState targetState, VmState preBrownoutState)
            {
                TargetState = targetState;
                PreBrownoutState = preBrownoutState;
            }
        }

        private readonly struct PendingAction
        {
            public readonly PendingActionKind Kind;
            public readonly string Text;
            public readonly bool KeepState;
            public readonly ulong Value;

            public PendingAction(PendingActionKind kind, string text = "", bool keepState = false, ulong value = 0UL)
            {
                Kind = kind;
                Text = text;
                KeepState = keepState;
                Value = value;
            }
        }

        [KSPField(isPersistant = true, guiActive = false, guiActiveEditor = true, guiName = "kFSW Boot File")]
        [UI_ChooseOption(scene = UI_Scene.Editor)]
        public string bootFile = string.Empty;

        [KSPField(isPersistant = true, guiActive = true, guiActiveEditor = false, guiName = "kFSW CPU Tag")]
        public string cpuTag = string.Empty;

        [KSPField(isPersistant = true, guiActive = true, guiActiveEditor = true, guiName = "kFSW Core")]
        [UI_Toggle(disabledText = "Disabled", enabledText = "Enabled", scene = UI_Scene.All)]
        public bool coreEnabled = true;

        [KSPField(isPersistant = true)]
        public string programPath = string.Empty;

        [KSPField(isPersistant = true)]
        public string programSha256 = string.Empty;

        [KSPField(isPersistant = true)]
        public double ecPerSecond = 0.05;

        // KSP ConfigNode does not reliably persist ulong; store as invariant decimal string.
        [KSPField(isPersistant = true)]
        public string fuelBudgetStr = "2000000";

        [KSPField(isPersistant = true)]
        public bool autoReloadOnRevert = true;

        [KSPField(isPersistant = true)]
        public bool hotReloadEnabled = false;

        [KSPField]
        public int hardwareTier = 1;

        [KSPField]
        public int flashQuotaBytes = FlashVolume.DefaultQuotaBytes;

        [KSPField]
        public string capabilities = "RAW_CONTROL|COOKED_STEERING";

        private readonly TelemetrySampler _sampler = new TelemetrySampler();
        private readonly FlightControlInjector _injector = new FlightControlInjector();
        private readonly object _queueLock = new object();
        private readonly LinkedList<PendingAction> _actionQueue = new LinkedList<PendingAction>();
        private readonly List<PendingAction> _deferredActions = new List<PendingAction>(4);
        private readonly List<string> _bootOptionsScratch = new List<string>(16);
        private readonly List<string> _bootDisplaysScratch = new List<string>(16);

        private KFSWHostDispatcher? _dispatcher;
        private IKwasmModule? _module;
        private IKwasmInstance? _instance;
        private FlashVolume? _flash;
        private byte[]? _commandInputBuffer;
        private byte[]? _scratchBuffer;

        private Vessel? _boundVessel;
        private Guid _boundVesselId = Guid.Empty;
        private bool _gameEventsSubscribed;
        private bool _registeredWithExecutive;
        private bool _cleanedUp;
        private bool _executing;
        private bool _wasLoaded = true;
        private bool _wasPacked;
        private bool _resumedFromWarpPending;
        private bool _lastCoreEnabled = true;
        private float _lastCapabilityWarnTime = -100f;

        private ulong _fuelBudget = KwasmAbiConstants.DefaultFuelBudget;
        private ulong _maxCyclesPerTick;
        private bool _maxCyclesResolvedFromPrefab;
        private string? _initialFuelBudgetStr;
        private ulong _lastFuelUsed;
        private ulong _peakFuelUsed;
        private uint _tickCount;
        private int _idleSampleCountdown;

        private VmState _preBrownoutState = VmState.Running;
        private VmState _loadedVmState = VmState.Idle;
        private VmState _loadedPreBrownoutState = VmState.Running;
        private string _cachedStateBase64 = string.Empty;
        private uint _cachedStateSchemaVersion;
        private string _loadedLastError = string.Empty;
        private FaultKind _loadedFaultKind = FaultKind.RuntimeError;
        private bool _hasSavedSnapshot;
        private FaultKind _lastFaultKind = FaultKind.None;
        private string _lastError = string.Empty;
        private string _statusLine = string.Empty;
        private string _commandManifestJson = string.Empty;
        private ControlAuthority _controlAuthority = ControlAuthority.Passive;
        private TelemetryFrame _lastTelemetry = TelemetryFrame.Create();
        private ControlCommand _command = ControlCommand.Create();
        private DateTime _lastLoadedFileWriteUtc = DateTime.MinValue;

        public string CpuTag => cpuTag;

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(cpuTag))
                {
                    return cpuTag;
                }

                if (part != null && part.partInfo != null && !string.IsNullOrEmpty(part.partInfo.title))
                {
                    return part.partInfo.title + " #" + PartFlightId;
                }

                return "kFSW Core #" + PartFlightId;
            }
        }

        public string BootFile
        {
            get => bootFile;
            set => bootFile = value ?? string.Empty;
        }

        public bool CoreEnabled => coreEnabled;

        public bool AutoReloadOnRevert
        {
            get => autoReloadOnRevert;
            set => autoReloadOnRevert = value;
        }

        public bool HotReloadEnabled
        {
            get => hotReloadEnabled;
            set => hotReloadEnabled = value;
        }

        public double EcPerSecond => ecPerSecond;

        public int HardwareTier => Math.Max(1, hardwareTier);

        public int FlashQuotaBytes => flashQuotaBytes > 0 ? flashQuotaBytes : FlashVolume.DefaultQuotaBytes;

        public KfswCapabilities HardwareCapabilities => CapabilityGating.ParseCapabilities(capabilities, KfswCapabilities.Tier1);

        public KfswCapabilities EffectiveCapabilities =>
            CapabilityGating.ResolveEffective(HardwareCapabilities, KFSWGameParameters.UnlockAllCapabilities);

        public ulong FuelBudget => _fuelBudget;

        public ulong MaxCyclesPerTick
        {
            get
            {
                if (_maxCyclesPerTick == 0UL || !_maxCyclesResolvedFromPrefab)
                {
                    _maxCyclesPerTick = ResolveMaxCyclesPerTick();
                }

                return _maxCyclesPerTick;
            }
        }

        public ulong LastFuelUsed => _lastFuelUsed;

        public ulong PeakFuelUsed => _peakFuelUsed;

        public VmState State { get; private set; } = VmState.Idle;

        public FaultKind LastFaultKind => _lastFaultKind;

        public string LastError => _lastError;

        public string LoadedProgramPath => programPath;

        public string LoadedProgramSha256 => programSha256;

        public string StatusLine => _statusLine;

        public string CommandManifestJson => _commandManifestJson;

        public bool HasControlAuthority => _controlAuthority == ControlAuthority.Active;

        public TelemetryFrame LastTelemetry => _lastTelemetry;

        public LogRingBuffer LogBuffer { get; } = new LogRingBuffer(512);

        public FlashVolume Flash => _flash ??= new FlashVolume(FlashQuotaBytes);

        public Vessel? CurrentVessel => _boundVessel ?? vessel;

        public uint PartFlightId => part != null ? part.flightID : 0u;

        public ulong IpcCoreId
        {
            get
            {
                uint flightId = PartFlightId;
                if (flightId != 0u)
                {
                    return flightId;
                }

                if (part != null)
                {
                    return unchecked((uint)part.GetInstanceID()) | (1UL << 32);
                }

                return unchecked((uint)GetInstanceID()) | (1UL << 33);
            }
        }

        public bool IsFaultedOrBrownout => State == VmState.Faulted || State == VmState.Brownout;

        public double CurrentMet => _boundVessel != null
            ? TelemetryMath.SafeDouble(_boundVessel.missionTime)
            : (vessel != null ? TelemetryMath.SafeDouble(vessel.missionTime) : 0.0);

        public DateTime LastLoadedFileWriteUtc => _lastLoadedFileWriteUtc;

        public override void OnAwake()
        {
            base.OnAwake();
            _initialFuelBudgetStr ??= fuelBudgetStr;
        }

        public override void OnLoad(ConfigNode node)
        {
            _initialFuelBudgetStr ??= fuelBudgetStr;
            base.OnLoad(node);
            // Strictly metadata only: never touch vessel, KFSWExecutive, or KwasmInstance in OnLoad.
            bootFile ??= string.Empty;
            cpuTag = SanitizeCpuTag(cpuTag);
            programPath ??= string.Empty;
            programSha256 ??= string.Empty;
            capabilities ??= "RAW_CONTROL|COOKED_STEERING";
            _maxCyclesPerTick = ResolveMaxCyclesPerTick();
            _fuelBudget = GetConfiguredFuelBudget();
            fuelBudgetStr = _fuelBudget.ToString(CultureInfo.InvariantCulture);

            if (ecPerSecond < 0.0 || double.IsNaN(ecPerSecond) || double.IsInfinity(ecPerSecond))
            {
                ecPerSecond = 0.05;
            }

            _cachedStateBase64 = string.Empty;
            _cachedStateSchemaVersion = 0u;
            _loadedVmState = VmState.Idle;
            _loadedPreBrownoutState = VmState.Running;
            _loadedLastError = string.Empty;
            _loadedFaultKind = FaultKind.RuntimeError;
            _hasSavedSnapshot = false;

            if (node != null)
            {
                if (node.HasValue(StatePersistence.KeyVmState) &&
                    StatePersistence.TryParseVmState(node.GetValue(StatePersistence.KeyVmState), out VmState parsedVmState))
                {
                    _loadedVmState = parsedVmState;
                }

                if (node.HasValue(StatePersistence.KeyPreBrownoutState) &&
                    StatePersistence.TryParseVmState(node.GetValue(StatePersistence.KeyPreBrownoutState), out VmState parsedPreBrownout) &&
                    (parsedPreBrownout == VmState.Running || parsedPreBrownout == VmState.Paused))
                {
                    _loadedPreBrownoutState = parsedPreBrownout;
                }

                if (node.HasValue(StatePersistence.KeyStateSchemaVersion) &&
                    StatePersistence.TryParseSchemaVersion(node.GetValue(StatePersistence.KeyStateSchemaVersion), out uint parsedSchema))
                {
                    _cachedStateSchemaVersion = parsedSchema;
                }

                if (node.HasValue(StatePersistence.KeyStateBase64))
                {
                    string? rawBase64 = node.GetValue(StatePersistence.KeyStateBase64);
                    if (!string.IsNullOrEmpty(rawBase64))
                    {
                        if (rawBase64!.Length > StatePersistence.MaxStateBase64Length)
                        {
                            Debug.LogWarning("[kFSW] Ignored oversized stateBase64 payload (" +
                                             rawBase64.Length.ToString(CultureInfo.InvariantCulture) + " chars).");
                        }
                        else
                        {
                            _cachedStateBase64 = rawBase64;
                        }
                    }
                }

                if (node.HasValue(StatePersistence.KeyLastError))
                {
                    _loadedLastError = StatePersistence.SanitizeConfigNodeValue(node.GetValue(StatePersistence.KeyLastError), 512);
                }

                if (node.HasValue(StatePersistence.KeyFaultKind) &&
                    StatePersistence.TryParseFaultKind(node.GetValue(StatePersistence.KeyFaultKind), out FaultKind parsedFaultKind) &&
                    parsedFaultKind != FaultKind.None)
                {
                    _loadedFaultKind = parsedFaultKind;
                }
            }

            _hasSavedSnapshot = _loadedVmState != VmState.Idle && !string.IsNullOrEmpty(programPath);
            EnsureFlashVolume();
            LoadFlashFiles(node);
        }

        public override void OnSave(ConfigNode node)
        {
            cpuTag = SanitizeCpuTag(cpuTag);
            fuelBudgetStr = _fuelBudget.ToString(CultureInfo.InvariantCulture);
            base.OnSave(node);

            if (node == null)
            {
                return;
            }

            SaveFlashFiles(node);

            bool isEditorScene = HighLogic.LoadedSceneIsEditor || HighLogic.LoadedScene == GameScenes.EDITOR;

            // Preserve a loaded snapshot if OnSave runs in Flight before OnStart has restored the VM.
            if (!isEditorScene && _instance == null && _hasSavedSnapshot && _loadedVmState != VmState.Idle)
            {
                WritePersistedSnapshot(
                    node,
                    _loadedVmState,
                    _loadedPreBrownoutState,
                    _loadedVmState == VmState.Faulted ? _loadedLastError : string.Empty,
                    _loadedVmState == VmState.Faulted ? _loadedFaultKind : FaultKind.None,
                    _cachedStateBase64,
                    _cachedStateSchemaVersion);
                return;
            }

            SaveAction action = StatePersistence.GetSaveAction(isEditorScene, State);
            switch (action)
            {
                case SaveAction.MetadataOnly:
                    node.RemoveValue(StatePersistence.KeyVmState);
                    node.RemoveValue(StatePersistence.KeyPreBrownoutState);
                    node.RemoveValue(StatePersistence.KeyStateSchemaVersion);
                    node.RemoveValue(StatePersistence.KeyStateBase64);
                    node.RemoveValue(StatePersistence.KeyLastError);
                    node.RemoveValue(StatePersistence.KeyFaultKind);
                    break;

                case SaveAction.SaveLiveVm:
                    TryRefreshCachedStateFromLiveVm();
                    WritePersistedSnapshot(
                        node,
                        State,
                        _preBrownoutState,
                        string.Empty,
                        FaultKind.None,
                        _cachedStateBase64,
                        _cachedStateSchemaVersion);
                    break;

                case SaveAction.UseCachedOnly:
                    // Never invoke kfsw_save_state on a FAULTED/poisoned VM; persist the last good snapshot.
                    WritePersistedSnapshot(
                        node,
                        VmState.Faulted,
                        VmState.Running,
                        _lastError,
                        _lastFaultKind != FaultKind.None ? _lastFaultKind : FaultKind.RuntimeError,
                        _cachedStateBase64,
                        _cachedStateSchemaVersion);
                    break;
            }
        }

        public override void OnStart(StartState state)
        {
            base.OnStart(state);
            _cleanedUp = false;
            bootFile ??= string.Empty;
            cpuTag ??= string.Empty;
            programPath ??= string.Empty;
            programSha256 ??= string.Empty;
            capabilities ??= "RAW_CONTROL|COOKED_STEERING";
            _maxCyclesPerTick = ResolveMaxCyclesPerTick();
            _fuelBudget = GetConfiguredFuelBudget();
            fuelBudgetStr = _fuelBudget.ToString(CultureInfo.InvariantCulture);
            _lastCoreEnabled = coreEnabled;
            EnsureFlashVolume();

            if (state == StartState.Editor || HighLogic.LoadedSceneIsEditor)
            {
                try
                {
                    ApplyBootFileChooserOptions();
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[kFSW] Failed to initialize boot file selector in editor: " + ex.Message);
                }

                return;
            }

            if (!HighLogic.LoadedSceneIsFlight || vessel == null)
            {
                return;
            }

            EnsureBuffers();
            _dispatcher ??= new KFSWHostDispatcher(this);

            SubscribeGameEvents();
            BindVessel(vessel);
            TryRegisterExecutive();

            if (coreEnabled)
            {
                EnqueueInitialStartupLoad();
            }
        }

        public void SetControlAuthority(ControlAuthority authority)
        {
            if (_controlAuthority == authority)
            {
                return;
            }

            _controlAuthority = authority;
            if (authority != ControlAuthority.Active)
            {
                _injector.Release(_boundVessel, false);
            }
        }

        public void EnqueueLoad(string pathOrName, bool keepState = false)
        {
            EnqueueAction(new PendingAction(PendingActionKind.Load, pathOrName ?? string.Empty, keepState));
        }

        public void EnqueueReload(bool keepState)
        {
            EnqueueAction(new PendingAction(PendingActionKind.Reload, string.Empty, keepState));
        }

        public void EnqueueHalt()
        {
            EnqueueAction(new PendingAction(PendingActionKind.Halt));
        }

        public void EnqueueResume()
        {
            EnqueueAction(new PendingAction(PendingActionKind.Resume));
        }

        public void EnqueueReboot()
        {
            EnqueueAction(new PendingAction(PendingActionKind.Reboot));
        }

        public void EnqueueAbort(string reason)
        {
            EnqueueAction(new PendingAction(PendingActionKind.Abort, reason ?? string.Empty));
        }

        public void EnqueueGuestCommand(string commandLine)
        {
            EnqueueAction(new PendingAction(PendingActionKind.GuestCommand, commandLine ?? string.Empty));
        }

        public void SetFuelBudget(ulong budget)
        {
            if (!SetFuelBudget(budget, out string error))
            {
                LogBuffer.Add(LogLevel.Warn, error, CurrentMet);
            }
        }

        public bool SetFuelBudget(ulong budget, out string error)
        {
            if (budget == 0UL)
            {
                error = "CPU cycle limit must be greater than 0.";
                return false;
            }

            ulong maxCycles = MaxCyclesPerTick;
            if (budget > maxCycles)
            {
                error = FormattableString.Invariant(
                    $"Requested {budget} cycles/tick exceeds Tier {HardwareTier} hardware limit ({maxCycles} cycles/tick max).");
                return false;
            }

            _fuelBudget = budget;
            fuelBudgetStr = _fuelBudget.ToString(CultureInfo.InvariantCulture);
            error = string.Empty;
            return true;
        }

        public ulong GetConfiguredFuelBudget()
        {
            ulong parsed = ParseFuelBudget(fuelBudgetStr);
            ulong maxCycles = MaxCyclesPerTick;
            return parsed > maxCycles ? maxCycles : parsed;
        }

        public static ulong GetDefaultMaxCyclesForTier(int tier)
        {
            switch (Math.Max(1, tier))
            {
                case 1:
                    return 100_000UL;
                case 2:
                    return 500_000UL;
                default:
                    return KwasmAbiConstants.DefaultFuelBudget;
            }
        }

        public void Log(LogLevel level, string message)
        {
            LogBuffer.Add(level, message ?? string.Empty, CurrentMet);
        }

        public void SetStatusLine(string text)
        {
            _statusLine = KFSWHostDispatcher.SanitizeSingleLine(text, 160);
        }

        public void SetCpuTag(string? newTag)
        {
            if (!TrySetCpuTag(newTag, out string error))
            {
                LogBuffer.Add(LogLevel.Warn, error, CurrentMet);
            }
        }

        public bool TrySetCpuTag(string? newTag, out string error)
        {
            string sanitized = SanitizeCpuTag(newTag);
            int utf8Bytes = Encoding.UTF8.GetByteCount(sanitized);
            if (utf8Bytes > IpcRouter.MaxTagBytes)
            {
                error = "CPU tag exceeds " + IpcRouter.MaxTagBytes.ToString(CultureInfo.InvariantCulture) + " UTF-8 byte limit (" + utf8Bytes.ToString(CultureInfo.InvariantCulture) + " B).";
                return false;
            }

            cpuTag = sanitized;
            error = string.Empty;
            KFSWExecutive.Instance?.SyncCoreRegistration(this);
            return true;
        }

        internal void SyncVesselBinding()
        {
            if (_cleanedUp || part == null || vessel == null)
            {
                return;
            }

            if (vessel != _boundVessel || vessel.id != _boundVesselId)
            {
                HandleBoundVesselTransition();
            }
            else
            {
                _sampler.RefreshCaches(vessel);
                _injector.RefreshTorqueProviders(vessel);
            }
        }

        private void Update()
        {
            if (_cleanedUp || !HighLogic.LoadedSceneIsFlight)
            {
                return;
            }

            TryRegisterExecutive();

            if (part != null && vessel != null && (vessel != _boundVessel || vessel.id != _boundVesselId))
            {
                HandleBoundVesselTransition();
            }

            if (coreEnabled != _lastCoreEnabled)
            {
                HandleCoreEnabledChanged();
            }

            // FixedUpdate skips draining when paused, unloaded, or packed (on-rails timewarp).
            // Drain pending actions in Update in those cases, allowing guest commands while loaded & packed.
            bool vesselLoaded = vessel != null && vessel.loaded;
            bool vesselPacked = vessel != null && vessel.packed;
            bool isPaused = Time.timeScale == 0f || FlightDriver.Pause;
            if (CommandProcessor.ShouldDrainInUpdate(vesselLoaded, vesselPacked, isPaused))
            {
                bool allowGuestCalls = coreEnabled
                    && State != VmState.Brownout
                    && CommandProcessor.ShouldDrainGuestCommandsInUpdate(vesselLoaded, vesselPacked, isPaused);
                DrainPendingActions(allowGuestCalls);
            }
        }

        private void LateUpdate()
        {
            if (_cleanedUp || !HighLogic.LoadedSceneIsFlight)
            {
                return;
            }

            _dispatcher?.LateUpdate();
        }

        private void FixedUpdate()
        {
            if (_cleanedUp || !HighLogic.LoadedSceneIsFlight || part == null || vessel == null)
            {
                return;
            }

            TryRegisterExecutive();

            if (coreEnabled != _lastCoreEnabled)
            {
                HandleCoreEnabledChanged();
            }

            if (vessel != _boundVessel || vessel.id != _boundVesselId)
            {
                HandleBoundVesselTransition();
            }

            if (!vessel.loaded)
            {
                if (_wasLoaded)
                {
                    _wasLoaded = false;
                    _injector.Release(vessel, false);
                }

                return;
            }

            if (!_wasLoaded)
            {
                _wasLoaded = true;
                _wasPacked = vessel.packed;
                _sampler.RefreshCaches(vessel);
                _injector.RefreshTorqueProviders(vessel);
                _injector.ResetCookedSteering();
                if (IsFaultedOrBrownout)
                {
                    KFSWExecutive.Instance?.EnsureFaultTracked(this);
                }
            }

            bool isPacked = vessel.packed;
            if (_wasPacked && !isPacked)
            {
                _resumedFromWarpPending = true;
            }
            else if (!_wasPacked && isPacked)
            {
                _injector.Release(vessel, false);
            }

            _wasPacked = isPacked;
            if (isPacked)
            {
                _injector.ResetCookedSteering();
                return;
            }

            DrainPendingActions(allowGuestCalls: coreEnabled && State != VmState.Brownout);

            if (!UpdatePowerState())
            {
                SampleThrottled(vessel);
                return;
            }

            if (!coreEnabled || State != VmState.Running || _instance == null)
            {
                SampleThrottled(vessel);
                return;
            }

            _idleSampleCountdown = 0;

            _executing = true;
            try
            {
                bool resumedFromWarp = _resumedFromWarpPending;
                _resumedFromWarpPending = false;
                if (resumedFromWarp)
                {
                    _injector.ResetCookedSteering();
                }

                _sampler.Sample(
                    vessel,
                    _tickCount,
                    HasControlAuthority,
                    resumedFromWarp,
                    ref _lastTelemetry,
                    _injector.SteeringErrorRad);
                TelemetryMath.ZeroCommandFailSafe(ref _command);

                KwasmStatus status = _instance.Tick(ref _lastTelemetry, ref _command, _fuelBudget, out ulong fuelUsed);
                _lastFuelUsed = fuelUsed;
                if (fuelUsed > _peakFuelUsed)
                {
                    _peakFuelUsed = fuelUsed;
                }

                _tickCount++;

                if (status == KwasmStatus.Ok)
                {
                    TelemetryMath.SanitizeControlCommand(ref _command);
                    EnforceControlModeCapabilities(ref _command);
                    if (HasControlAuthority)
                    {
                        _injector.SetPendingCommand(ref _command, vessel);
                        _injector.ApplyDiscreteActions(vessel, ref _command);
                    }
                    else
                    {
                        _injector.Release(vessel, false);
                    }
                }
                else
                {
                    HandleVmFault(status, _instance.LastError);
                }
            }
            catch (Exception ex)
            {
                TransitionToFault(FaultKind.RuntimeError, "Tick exception: " + ex.Message);
            }
            finally
            {
                _executing = false;
            }
        }

        private void OnFlyByWire(FlightCtrlState state)
        {
            if (_cleanedUp || _boundVessel == null || state == null)
            {
                return;
            }

            _injector.ApplyFlyByWire(_boundVessel, state, coreEnabled && State == VmState.Running && HasControlAuthority);
        }

        private void HandleCoreEnabledChanged()
        {
            _lastCoreEnabled = coreEnabled;
            if (!coreEnabled)
            {
                _resumedFromWarpPending = false;
                _injector.Release(_boundVessel, true);
                if (State == VmState.Brownout)
                {
                    _lastFaultKind = FaultKind.None;
                    _lastError = string.Empty;
                    KFSWExecutive.Instance?.ClearFault(this);
                }

                if (State == VmState.Running || State == VmState.Brownout)
                {
                    State = _instance != null ? VmState.Paused : VmState.Idle;
                }

                LogBuffer.Add(LogLevel.Info, "Core disabled.", CurrentMet);
                KFSWExecutive.Instance?.SyncCoreRegistration(this);
                if (_boundVessel != null)
                {
                    KFSWExecutive.Instance?.RecomputeControlAuthority(_boundVessel);
                }
            }
            else
            {
                LogBuffer.Add(LogLevel.Info, "Core enabled.", CurrentMet);
                KFSWExecutive.Instance?.SyncCoreRegistration(this);
                if (_boundVessel != null)
                {
                    KFSWExecutive.Instance?.RecomputeControlAuthority(_boundVessel);
                }

                if (State == VmState.Idle && _instance == null)
                {
                    EnqueueInitialStartupLoad();
                }
            }
        }

        private void EnqueueInitialStartupLoad()
        {
            if (_hasSavedSnapshot)
            {
                _hasSavedSnapshot = false;
                VmState savedState = _loadedVmState;
                VmState savedPreBrownout = _loadedPreBrownoutState;
                string savedError = _loadedLastError;
                if (savedState == VmState.Faulted)
                {
                    State = VmState.Faulted;
                    _lastError = savedError;
                    _lastFaultKind = _loadedFaultKind != FaultKind.None ? _loadedFaultKind : FaultKind.RuntimeError;
                    LogBuffer.Add(
                        LogLevel.Error,
                        string.IsNullOrEmpty(savedError)
                            ? "Restored in FAULTED state. Use RELOAD or REBOOT to recover."
                            : "Restored in FAULTED state (" + savedError + "). Use RELOAD or REBOOT to recover.",
                        CurrentMet);
                    KFSWExecutive.Instance?.NotifyFault(this, _lastFaultKind, _lastError);
                }
                else
                {
                    ulong packedStates = ((ulong)savedPreBrownout << 32) | (ulong)savedState;
                    EnqueueAction(new PendingAction(PendingActionKind.LoadSaved, programPath, keepState: true, value: packedStates));
                }

                return;
            }

            TryEnqueueAutoLoad();
        }

        private void TryEnqueueAutoLoad()
        {
            if (!string.IsNullOrEmpty(programPath) &&
                autoReloadOnRevert &&
                ArchiveSettings.TryResolveWasmPath(programPath, out string resolvedPath, out _))
            {
                EnqueueLoad(resolvedPath, false);
            }
            else if (!string.IsNullOrEmpty(bootFile))
            {
                EnqueueLoad(bootFile, false);
            }
        }

        private void SampleThrottled(Vessel targetVessel)
        {
            if (_idleSampleCountdown <= 0)
            {
                _sampler.Sample(targetVessel, _tickCount, HasControlAuthority, false, ref _lastTelemetry);
                _idleSampleCountdown = IdleSampleIntervalTicks;
            }
            else
            {
                _idleSampleCountdown--;
            }
        }

        internal void OnSiblingStockAbort(Vessel targetVessel)
        {
            _injector.Release(targetVessel, true);
            if (State == VmState.Running)
            {
                State = _instance != null ? VmState.Paused : VmState.Idle;
            }
        }

        /// <summary>
        /// Enforces the idle/active ElectricCharge policy. Returns <c>true</c> if the CPU has power to run.
        /// </summary>
        private bool UpdatePowerState()
        {
            if (!coreEnabled)
            {
                return false;
            }

            if (State == VmState.Idle || State == VmState.Faulted)
            {
                // IDLE draws strictly 0 EC/s; FAULTED also draws 0 EC/s.
                return false;
            }

            if (part == null || vessel == null)
            {
                return false;
            }

            double dt = TelemetryMath.SafeDouble(TimeWarp.fixedDeltaTime);
            double safeEcPerSec = (!double.IsNaN(ecPerSecond) && !double.IsInfinity(ecPerSecond) && ecPerSecond > 0.0)
                ? ecPerSecond
                : 0.0;
            double demand = (safeEcPerSec > 0.0 && dt > 0.0) ? safeEcPerSec * dt : 0.0;

            if (!_sampler.TryGetElectricChargeId(out int ecId))
            {
                return State != VmState.Brownout;
            }

            if (State == VmState.Running || State == VmState.Paused)
            {
                if (demand <= 0.0)
                {
                    return true;
                }

                double received = part.RequestResource(ecId, demand);
                if (received < demand * 0.5)
                {
                    vessel.GetConnectedResourceTotals(ecId, out double avail, out _, true);
                    if (avail <= 1e-6)
                    {
                        _preBrownoutState = State;
                        State = VmState.Brownout;
                        _lastFaultKind = FaultKind.Brownout;
                        _lastError = "ElectricCharge depleted";
                        _resumedFromWarpPending = false;
                        _injector.Release(_boundVessel, true);
                        LogBuffer.Add(LogLevel.Error, "Brownout: ElectricCharge depleted.", CurrentMet);
                        KFSWExecutive.Instance?.NotifyFault(this, FaultKind.Brownout, _lastError);
                        return false;
                    }
                }

                return true;
            }

            // VmState.Brownout: probe for recovery.
            if (_instance == null)
            {
                State = VmState.Idle;
                _lastFaultKind = FaultKind.None;
                _lastError = string.Empty;
                KFSWExecutive.Instance?.ClearFault(this);
                return false;
            }

            if (safeEcPerSec <= 0.0)
            {
                State = _preBrownoutState == VmState.Paused ? VmState.Paused : VmState.Running;
                _lastFaultKind = FaultKind.None;
                _lastError = string.Empty;
                _injector.ResetCookedSteering();
                KFSWExecutive.Instance?.ClearFault(this);
                LogBuffer.Add(
                    LogLevel.Info,
                    State == VmState.Paused ? "Power restored; CPU remains PAUSED." : "Power restored; resuming.",
                    CurrentMet);
                return true;
            }

            if (dt <= 0.0)
            {
                return false;
            }

            vessel.GetConnectedResourceTotals(ecId, out double ecAvail, out double ecMax, true);
            double baseThreshold = Math.Max(safeEcPerSec * 2.0, 0.1);
            double threshold = ecMax > 0.0 ? Math.Min(baseThreshold, ecMax * 0.5) : baseThreshold;
            threshold = Math.Max(threshold, Math.Max(demand, 1e-6));
            if (ecAvail > threshold)
            {
                State = _preBrownoutState == VmState.Paused ? VmState.Paused : VmState.Running;
                _lastFaultKind = FaultKind.None;
                _lastError = string.Empty;
                _injector.ResetCookedSteering();
                KFSWExecutive.Instance?.ClearFault(this);
                LogBuffer.Add(
                    LogLevel.Info,
                    State == VmState.Paused ? "Power restored; CPU remains PAUSED." : "Power restored; resuming.",
                    CurrentMet);
                return true;
            }

            return false;
        }

        private void DrainPendingActions(bool allowGuestCalls)
        {
            if (_executing)
            {
                return;
            }

            _executing = true;
            _deferredActions.Clear();
            try
            {
                while (true)
                {
                    PendingAction action;
                    lock (_queueLock)
                    {
                        if (_actionQueue.Count == 0 || _actionQueue.First == null)
                        {
                            break;
                        }

                        action = _actionQueue.First.Value;
                        _actionQueue.RemoveFirst();
                    }

                    bool requiresExecutive = action.Kind == PendingActionKind.Load
                        || action.Kind == PendingActionKind.LoadSaved
                        || action.Kind == PendingActionKind.Reload
                        || action.Kind == PendingActionKind.Reboot;
                    if (requiresExecutive && KFSWExecutive.Instance == null)
                    {
                        _deferredActions.Add(action);
                        continue;
                    }

                    if (action.Kind == PendingActionKind.GuestCommand)
                    {
                        if (State == VmState.Brownout)
                        {
                            LogBuffer.Add(LogLevel.Warn, "Command rejected: CPU in BROWNOUT.", CurrentMet);
                            continue;
                        }

                        if (!allowGuestCalls)
                        {
                            _deferredActions.Add(action);
                            continue;
                        }
                    }

                    ExecuteAction(action, allowGuestCalls);
                }
            }
            finally
            {
                if (_deferredActions.Count > 0)
                {
                    lock (_queueLock)
                    {
                        for (int i = _deferredActions.Count - 1; i >= 0; i--)
                        {
                            _actionQueue.AddFirst(_deferredActions[i]);
                        }
                    }

                    _deferredActions.Clear();
                }

                _executing = false;
            }
        }

        private void ExecuteAction(PendingAction action, bool allowGuestCalls)
        {
            switch (action.Kind)
            {
                case PendingActionKind.Load:
                    LoadProgram(action.Text, action.KeepState);
                    break;

                case PendingActionKind.LoadSaved:
                {
                    VmState targetState = (VmState)(uint)(action.Value & 0xFFFFFFFFUL);
                    VmState preBrownoutState = (VmState)(uint)(action.Value >> 32);
                    if (targetState != VmState.Running && targetState != VmState.Paused && targetState != VmState.Brownout)
                    {
                        targetState = VmState.Running;
                    }

                    if (preBrownoutState != VmState.Running && preBrownoutState != VmState.Paused)
                    {
                        preBrownoutState = VmState.Running;
                    }

                    LoadProgram(action.Text, keepState: false, savedRestore: new SavedRestoreInfo(targetState, preBrownoutState));
                    break;
                }

                case PendingActionKind.Reload:
                {
                    string target = !string.IsNullOrEmpty(programPath) ? programPath : bootFile;
                    if (string.IsNullOrEmpty(target))
                    {
                        LogBuffer.Add(LogLevel.Warn, "Reload ignored: no program or boot file configured.", CurrentMet);
                        return;
                    }

                    LoadProgram(target, action.KeepState);
                    break;
                }

                case PendingActionKind.Halt:
                    ExecuteHalt();
                    break;

                case PendingActionKind.Resume:
                    ExecuteResume();
                    break;

                case PendingActionKind.Reboot:
                    ExecuteReboot();
                    break;

                case PendingActionKind.Abort:
                    ExecuteAbort(action.Text, allowGuestCalls);
                    break;

                case PendingActionKind.GuestCommand:
                    ExecuteGuestCommand(action.Text);
                    break;
            }
        }

        private void HandleLoadFailure(string message)
        {
            bool hasHealthyVm = _instance != null && State != VmState.Faulted;
            if (hasHealthyVm)
            {
                LogBuffer.Add(LogLevel.Error, "Load failed (keeping current program): " + message, CurrentMet);
            }
            else
            {
                TransitionToFault(FaultKind.LoadError, message);
            }
        }

        private void LoadProgram(string pathOrName, bool keepState, SavedRestoreInfo? savedRestore = null)
        {
            if (!coreEnabled)
            {
                LogBuffer.Add(LogLevel.Warn, "Core is disabled; enable core before loading.", CurrentMet);
                return;
            }

            if (!ArchiveSettings.TryResolveWasmPath(pathOrName, out string fullPath, out string resolveError))
            {
                bool resolvedFallback = false;
                if (savedRestore.HasValue)
                {
                    string fileName = string.Empty;
                    try
                    {
                        fileName = Path.GetFileName(pathOrName);
                    }
                    catch (ArgumentException)
                    {
                        fileName = string.Empty;
                    }

                    if (!string.IsNullOrEmpty(fileName) &&
                        !string.Equals(fileName, pathOrName, StringComparison.Ordinal) &&
                        ArchiveSettings.TryResolveWasmPath(fileName, out fullPath, out _))
                    {
                        resolvedFallback = true;
                        LogBuffer.Add(
                            LogLevel.Info,
                            "Saved program path not found; resolved '" + fileName + "' from active archive.",
                            CurrentMet);
                    }
                }

                if (!resolvedFallback)
                {
                    HandleLoadFailure(string.IsNullOrEmpty(resolveError) ? "Failed to resolve WASM path." : resolveError);
                    return;
                }
            }

            KFSWExecutive? exec = KFSWExecutive.Instance;
            if (exec == null)
            {
                HandleLoadFailure("KFSWExecutive is not initialized.");
                return;
            }

            IKwasmEngine? engine = exec.Engine;
            if (engine == null)
            {
                string reason = string.IsNullOrEmpty(exec.EngineLoadError) ? "WASM engine is unavailable." : exec.EngineLoadError;
                HandleLoadFailure(reason);
                return;
            }

            IKwasmModule? newModule = null;
            IKwasmInstance? newInstance = null;
            KFSWHostDispatcher? stagedDispatcher = null;
            string? savedStatusLine = null;
            try
            {
                FileInfo info = new FileInfo(fullPath);
                if (!info.Exists)
                {
                    HandleLoadFailure("WASM file not found: " + fullPath);
                    return;
                }

                if (info.Length > MaxWasmFileBytes)
                {
                    HandleLoadFailure("WASM file exceeds 16 MiB limit (" + info.Length.ToString(CultureInfo.InvariantCulture) + " B).");
                    return;
                }

                if (info.Length < 4L)
                {
                    HandleLoadFailure("File is too small to be a valid WASM module.");
                    return;
                }

                byte[] wasmBytes;
                using (FileStream fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length > MaxWasmFileBytes || fs.Length < 4L)
                    {
                        HandleLoadFailure("Invalid WASM file size (" + fs.Length.ToString(CultureInfo.InvariantCulture) + " B).");
                        return;
                    }

                    wasmBytes = new byte[fs.Length];
                    int offset = 0;
                    while (offset < wasmBytes.Length)
                    {
                        int read = fs.Read(wasmBytes, offset, wasmBytes.Length - offset);
                        if (read == 0)
                        {
                            break;
                        }

                        offset += read;
                    }

                    if (offset < 4 ||
                        wasmBytes[0] != 0x00 ||
                        wasmBytes[1] != 0x61 ||
                        wasmBytes[2] != 0x73 ||
                        wasmBytes[3] != 0x6D)
                    {
                        HandleLoadFailure("Invalid WASM magic header (expected \\0asm).");
                        return;
                    }

                    if (offset != wasmBytes.Length)
                    {
                        Array.Resize(ref wasmBytes, offset);
                    }
                }

                string sha256 = ComputeSha256Hex(wasmBytes);
                DateTime writeUtc = File.GetLastWriteTimeUtc(fullPath);

                EnsureBuffers();

                newModule = engine.CompileModule(wasmBytes);
                string[] envImports = newModule.GetImportedEnvFunctions() ?? Array.Empty<string>();
                string fileName = Path.GetFileName(fullPath);
                if (!CapabilityGating.CheckModuleImports(envImports, EffectiveCapabilities, fileName, out _, out string capError))
                {
                    DisposeModule(ref newModule);
                    string msg = string.IsNullOrEmpty(capError)
                        ? "Cannot load " + fileName + ": requires capabilities unsupported by Tier " + HardwareTier.ToString(CultureInfo.InvariantCulture) + " CPU."
                        : capError;
                    HandleLoadFailure(msg);
                    return;
                }

                stagedDispatcher = new KFSWHostDispatcher(this);
                newInstance = engine.Instantiate(newModule, stagedDispatcher, KwasmAbiConstants.DefaultMaxMemoryBytes);

                VmState priorState = State;
                bool hadExistingInstance = _instance != null;
                bool restored = false;
                string nextCachedStateBase64 = string.Empty;
                uint nextCachedStateSchemaVersion = 0u;

                if (savedRestore.HasValue)
                {
                    if (!string.IsNullOrEmpty(_cachedStateBase64))
                    {
                        if (StatePersistence.TryDecodeStateBase64(_cachedStateBase64, out byte[] stateBytes, out string decodeErr))
                        {
                            if (stateBytes.Length <= KwasmAbiConstants.ScratchSize)
                            {
                                KwasmStatus loadStatus = newInstance.LoadState(
                                    stateBytes,
                                    stateBytes.Length,
                                    _cachedStateSchemaVersion,
                                    KwasmAbiConstants.EmergencyFuelBudget);
                                if (loadStatus == KwasmStatus.Ok)
                                {
                                    restored = true;
                                    nextCachedStateBase64 = _cachedStateBase64;
                                    nextCachedStateSchemaVersion = _cachedStateSchemaVersion;
                                    LogBuffer.Add(LogLevel.Info, "State restored from save (" + stateBytes.Length + " B, schema v" + _cachedStateSchemaVersion + ").", CurrentMet);
                                }
                                else
                                {
                                    LogBuffer.Add(LogLevel.Warn, "Saved state restore failed (" + loadStatus + "); falling back to kfsw_init.", CurrentMet);
                                }
                            }
                            else
                            {
                                LogBuffer.Add(LogLevel.Warn, "Saved state exceeds scratch buffer size; falling back to kfsw_init.", CurrentMet);
                            }
                        }
                        else
                        {
                            LogBuffer.Add(LogLevel.Warn, "Saved state payload invalid (" + decodeErr + "); falling back to kfsw_init.", CurrentMet);
                        }
                    }
                    else
                    {
                        LogBuffer.Add(LogLevel.Info, "No saved state payload available; calling kfsw_init.", CurrentMet);
                    }
                }
                else if (keepState && _instance != null && priorState != VmState.Faulted && priorState != VmState.Idle)
                {
                    int savedLen = _instance.SaveState(_scratchBuffer!, out uint schemaVersion, KwasmAbiConstants.EmergencyFuelBudget);
                    if (savedLen > 0)
                    {
                        if (StatePersistence.EncodeStateBase64(_scratchBuffer, savedLen, out string encoded))
                        {
                            nextCachedStateBase64 = encoded;
                            nextCachedStateSchemaVersion = schemaVersion;
                        }

                        KwasmStatus loadStatus = newInstance.LoadState(_scratchBuffer!, savedLen, schemaVersion, KwasmAbiConstants.EmergencyFuelBudget);
                        if (loadStatus == KwasmStatus.Ok)
                        {
                            restored = true;
                            LogBuffer.Add(LogLevel.Info, "State preserved across reload (" + savedLen + " B, schema v" + schemaVersion + ").", CurrentMet);
                        }
                        else
                        {
                            nextCachedStateBase64 = string.Empty;
                            nextCachedStateSchemaVersion = 0u;
                            LogBuffer.Add(LogLevel.Warn, "State restore failed (" + loadStatus + "); falling back to kfsw_init.", CurrentMet);
                        }
                    }
                    else if (savedLen == (int)KwasmStatus.MissingExport || savedLen == 0)
                    {
                        LogBuffer.Add(LogLevel.Info, "No saved state available; calling kfsw_init.", CurrentMet);
                    }
                    else
                    {
                        LogBuffer.Add(LogLevel.Warn, "kfsw_save_state returned " + savedLen + "; falling back to kfsw_init.", CurrentMet);
                    }
                }
                else if (keepState && priorState == VmState.Faulted)
                {
                    LogBuffer.Add(LogLevel.Info, "Faulted VM cannot save state; restarting fresh from kfsw_init.", CurrentMet);
                }

                if (!restored)
                {
                    savedStatusLine = _statusLine;
                    _statusLine = string.Empty;
                    KwasmStatus initStatus = newInstance.Init(KwasmAbiConstants.EmergencyFuelBudget, out ulong initFuel);
                    _lastFuelUsed = initFuel;
                    if (initFuel > _peakFuelUsed)
                    {
                        _peakFuelUsed = initFuel;
                    }

                    if (initStatus != KwasmStatus.Ok && initStatus != KwasmStatus.MissingExport)
                    {
                        if (hadExistingInstance && priorState != VmState.Faulted)
                        {
                            _statusLine = savedStatusLine;
                        }

                        string err = string.IsNullOrEmpty(newInstance.LastError)
                            ? "kfsw_init failed: " + initStatus
                            : "kfsw_init failed (" + initStatus + "): " + newInstance.LastError;
                        stagedDispatcher.ClearHandlesAndVisuals();
                        stagedDispatcher = null;
                        DisposeInstance(ref newInstance);
                        DisposeModule(ref newModule);
                        HandleLoadFailure(err);
                        return;
                    }
                }

                string manifestJson = string.Empty;
                int manifestLen = newInstance.GetCommandManifest(_scratchBuffer!, KwasmAbiConstants.EmergencyFuelBudget);
                if (manifestLen > 0)
                {
                    manifestJson = Encoding.UTF8.GetString(_scratchBuffer!, 0, manifestLen);
                }
                else if (manifestLen < 0 && manifestLen != (int)KwasmStatus.MissingExport)
                {
                    LogBuffer.Add(LogLevel.Warn, "kfsw_get_command_manifest returned " + manifestLen + ".", CurrentMet);
                }

                IKwasmInstance? oldInstance = _instance;
                IKwasmModule? oldModule = _module;
                KFSWHostDispatcher? oldDispatcher = _dispatcher;
                _instance = newInstance;
                _module = newModule;
                _dispatcher = stagedDispatcher;
                newInstance = null;
                newModule = null;
                stagedDispatcher = null;

                DisposeInstance(ref oldInstance);
                DisposeModule(ref oldModule);
                oldDispatcher?.ClearHandlesAndVisuals();

                programPath = fullPath;
                programSha256 = sha256;
                _commandManifestJson = manifestJson;
                _lastLoadedFileWriteUtc = writeUtc;
                _cachedStateBase64 = restored ? nextCachedStateBase64 : string.Empty;
                _cachedStateSchemaVersion = restored ? nextCachedStateSchemaVersion : 0u;
                _lastCapabilityWarnTime = -100f;
                if (!restored)
                {
                    _tickCount = 0;
                }

                _injector.Release(_boundVessel, false);
                if (savedRestore.HasValue)
                {
                    State = savedRestore.Value.TargetState;
                    if (State == VmState.Brownout)
                    {
                        _preBrownoutState = savedRestore.Value.PreBrownoutState;
                        _lastFaultKind = FaultKind.Brownout;
                        _lastError = "ElectricCharge depleted";
                        exec.NotifyFault(this, FaultKind.Brownout, _lastError);
                    }
                    else
                    {
                        _lastFaultKind = FaultKind.None;
                        _lastError = string.Empty;
                        exec.ClearFault(this);
                    }
                }
                else if (hadExistingInstance && priorState == VmState.Paused)
                {
                    State = VmState.Paused;
                    _lastFaultKind = FaultKind.None;
                    _lastError = string.Empty;
                    exec.ClearFault(this);
                }
                else if (hadExistingInstance && priorState == VmState.Brownout)
                {
                    State = VmState.Brownout;
                }
                else
                {
                    State = VmState.Running;
                    _lastFaultKind = FaultKind.None;
                    _lastError = string.Empty;
                    exec.ClearFault(this);
                }

                LogBuffer.Add(LogLevel.Info, "Loaded " + Path.GetFileName(fullPath) + " [" + sha256.Substring(0, 12) + "].", CurrentMet);
            }
            catch (Exception ex)
            {
                if (savedStatusLine != null && _instance != null && State != VmState.Faulted)
                {
                    _statusLine = savedStatusLine;
                }

                stagedDispatcher?.ClearHandlesAndVisuals();
                stagedDispatcher = null;
                DisposeInstance(ref newInstance);
                DisposeModule(ref newModule);
                HandleLoadFailure("Load failed: " + ex.Message);
            }
        }

        private void ExecuteHalt()
        {
            _injector.Release(_boundVessel, true);
            _resumedFromWarpPending = false;
            if (State == VmState.Brownout)
            {
                if (_instance == null)
                {
                    State = VmState.Idle;
                    _lastFaultKind = FaultKind.None;
                    _lastError = string.Empty;
                    KFSWExecutive.Instance?.ClearFault(this);
                }
                else
                {
                    _preBrownoutState = VmState.Paused;
                }
            }
            else if (State == VmState.Running)
            {
                State = _instance != null ? VmState.Paused : VmState.Idle;
            }

            LogBuffer.Add(LogLevel.Info, "Program halted (PAUSED). Type RESUME or click RESUME to continue.", CurrentMet);
        }

        private void ExecuteResume()
        {
            if (_instance == null)
            {
                LogBuffer.Add(LogLevel.Warn, "No program loaded. Use LOAD <path>.", CurrentMet);
                return;
            }

            if (!coreEnabled)
            {
                LogBuffer.Add(LogLevel.Warn, "Cannot resume while kFSW Core is disabled.", CurrentMet);
                return;
            }

            if (State == VmState.Paused)
            {
                State = VmState.Running;
                _resumedFromWarpPending = false;
                LogBuffer.Add(LogLevel.Info, "Program resumed (RUNNING).", CurrentMet);
            }
            else if (State == VmState.Running)
            {
                LogBuffer.Add(LogLevel.Info, "Program is already RUNNING.", CurrentMet);
            }
            else if (State == VmState.Faulted)
            {
                LogBuffer.Add(LogLevel.Warn, "Cannot resume a FAULTED CPU. Use RELOAD or REBOOT.", CurrentMet);
            }
            else if (State == VmState.Brownout)
            {
                LogBuffer.Add(LogLevel.Warn, "Cannot resume during BROWNOUT (no ElectricCharge).", CurrentMet);
            }
            else
            {
                LogBuffer.Add(LogLevel.Warn, $"Cannot resume from state {State}.", CurrentMet);
            }
        }

        private void ExecuteReboot()
        {
            _injector.Release(_boundVessel, true);
            DisposeInstance(ref _instance);
            DisposeModule(ref _module);
            _dispatcher?.ClearHandlesAndVisuals();

            _commandManifestJson = string.Empty;
            _statusLine = string.Empty;
            _lastError = string.Empty;
            _lastFaultKind = FaultKind.None;
            _cachedStateBase64 = string.Empty;
            _cachedStateSchemaVersion = 0u;
            _loadedVmState = VmState.Idle;
            _loadedPreBrownoutState = VmState.Running;
            _loadedLastError = string.Empty;
            _loadedFaultKind = FaultKind.RuntimeError;
            _hasSavedSnapshot = false;
            _tickCount = 0;
            _lastFuelUsed = 0UL;
            _peakFuelUsed = 0UL;
            _resumedFromWarpPending = false;
            _lastCapabilityWarnTime = -100f;
            State = VmState.Idle;
            KFSWExecutive.Instance?.ClearFault(this);

            LogBuffer.Add(LogLevel.Info, "Rebooted.", CurrentMet);

            programPath = string.Empty;
            programSha256 = string.Empty;

            if (coreEnabled && !string.IsNullOrEmpty(bootFile))
            {
                LoadProgram(bootFile, false);
            }
        }

        private void ExecuteAbort(string reason, bool allowGuestCalls)
        {
            if (allowGuestCalls && _instance != null && State == VmState.Running)
            {
                try
                {
                    EnsureBuffers();
                    int len = EncodeUtf8Truncated(reason, _commandInputBuffer!, KwasmAbiConstants.CommandInputMax);
                    int result = _instance.OnAbort(_commandInputBuffer!, len, KwasmAbiConstants.EmergencyFuelBudget, out ulong fuelUsed);
                    _lastFuelUsed = fuelUsed;
                    if (fuelUsed > _peakFuelUsed)
                    {
                        _peakFuelUsed = fuelUsed;
                    }

                    if (result == KwasmAbiConstants.AbortHandled)
                    {
                        LogBuffer.Add(LogLevel.Warn, string.IsNullOrEmpty(reason) ? "Abort handled by guest." : "Abort handled by guest: " + reason, CurrentMet);
                        return;
                    }

                    if (result < 0 && result != (int)KwasmStatus.MissingExport)
                    {
                        HandleVmFault((KwasmStatus)result, _instance.LastError);
                    }
                    else
                    {
                        LogBuffer.Add(LogLevel.Warn, "Guest did not handle abort; triggering stock Abort.", CurrentMet);
                    }
                }
                catch (Exception ex)
                {
                    TransitionToFault(FaultKind.RuntimeError, "Abort handler exception: " + ex.Message);
                }
            }

            _injector.Release(_boundVessel, true);
            if (_boundVessel != null)
            {
                _injector.TriggerStockAbort(_boundVessel);
                List<ModuleKFSWCore> siblingCores = _boundVessel.FindPartModulesImplementing<ModuleKFSWCore>();
                if (siblingCores != null)
                {
                    for (int i = 0; i < siblingCores.Count; i++)
                    {
                        ModuleKFSWCore other = siblingCores[i];
                        if (other != null && other != this)
                        {
                            other.OnSiblingStockAbort(_boundVessel);
                        }
                    }
                }
            }

            LogBuffer.Add(LogLevel.Error, string.IsNullOrEmpty(reason) ? "STOCK ABORT triggered." : "STOCK ABORT triggered: " + reason, CurrentMet);
        }

        private void ExecuteGuestCommand(string commandLine)
        {
            if (_instance == null)
            {
                LogBuffer.Add(LogLevel.Warn, "No program loaded; command ignored: " + commandLine, CurrentMet);
                return;
            }

            if (State == VmState.Paused)
            {
                LogBuffer.Add(LogLevel.Warn, "Program is halted (PAUSED). Run RESUME before sending guest commands.", CurrentMet);
                return;
            }

            if (State == VmState.Faulted || State == VmState.Brownout)
            {
                LogBuffer.Add(LogLevel.Warn, "CPU is " + State + "; command ignored.", CurrentMet);
                return;
            }

            try
            {
                EnsureBuffers();
                int byteCount = Encoding.UTF8.GetByteCount(commandLine);
                if (byteCount > KwasmAbiConstants.CommandInputMax)
                {
                    LogBuffer.Add(LogLevel.Warn, "Command exceeds max length (" + KwasmAbiConstants.CommandInputMax + " B).", CurrentMet);
                    return;
                }

                int written = Encoding.UTF8.GetBytes(commandLine, 0, commandLine.Length, _commandInputBuffer!, 0);
                int responseLen = _instance.OnCommand(
                    _commandInputBuffer!,
                    written,
                    _scratchBuffer!,
                    KwasmAbiConstants.EmergencyFuelBudget,
                    out ulong fuelUsed);

                _lastFuelUsed = fuelUsed;
                if (fuelUsed > _peakFuelUsed)
                {
                    _peakFuelUsed = fuelUsed;
                }

                if (responseLen > 0)
                {
                    string response = Encoding.UTF8.GetString(_scratchBuffer!, 0, responseLen);
                    LogLevel level = response.StartsWith("ERR:", StringComparison.Ordinal) ? LogLevel.Warn : LogLevel.Info;
                    LogBuffer.Add(level, response, CurrentMet);
                }
                else if (responseLen == (int)KwasmStatus.MissingExport)
                {
                    LogBuffer.Add(LogLevel.Warn, "Loaded program does not export kfsw_on_command.", CurrentMet);
                }
                else if (responseLen == (int)KwasmStatus.ErrBufferTooSmall)
                {
                    LogBuffer.Add(LogLevel.Error, "Guest command response exceeded buffer capacity.", CurrentMet);
                }
                else if (responseLen < 0)
                {
                    HandleVmFault((KwasmStatus)responseLen, _instance.LastError);
                }
            }
            catch (Exception ex)
            {
                TransitionToFault(FaultKind.RuntimeError, "Command exception: " + ex.Message);
            }
        }

        private void HandleVmFault(KwasmStatus status, string nativeError)
        {
            FaultKind kind;
            switch (status)
            {
                case KwasmStatus.OutOfFuel:
                    kind = FaultKind.OutOfFuel;
                    break;
                case KwasmStatus.Trap:
                    kind = FaultKind.Trap;
                    break;
                default:
                    kind = FaultKind.RuntimeError;
                    break;
            }

            string msg;
            if (status == KwasmStatus.OutOfFuel)
            {
                msg = string.IsNullOrEmpty(nativeError)
                    ? "CPU cycle limit exceeded"
                    : "CPU cycle limit exceeded: " + nativeError;
            }
            else
            {
                msg = string.IsNullOrEmpty(nativeError)
                    ? status.ToString()
                    : status.ToString() + ": " + nativeError;
            }

            TransitionToFault(kind, msg);
        }

        private void TransitionToFault(FaultKind kind, string message)
        {
            State = VmState.Faulted;
            _lastFaultKind = kind;
            _lastError = message ?? string.Empty;
            _injector.Release(_boundVessel, true);
            _dispatcher?.ClearHandlesAndVisuals();
            LogBuffer.Add(LogLevel.Error, _lastError, CurrentMet);
            KFSWExecutive.Instance?.NotifyFault(this, kind, _lastError);
        }

        private void EnqueueAction(PendingAction action)
        {
            lock (_queueLock)
            {
                if (_actionQueue.Count >= MaxQueuedActions && action.Kind != PendingActionKind.Abort)
                {
                    LinkedListNode<PendingAction>? node = _actionQueue.First;
                    while (node != null)
                    {
                        if (node.Value.Kind != PendingActionKind.Abort)
                        {
                            _actionQueue.Remove(node);
                            break;
                        }

                        node = node.Next;
                    }
                }

                _actionQueue.AddLast(action);
            }
        }

        private void SubscribeGameEvents()
        {
            if (_gameEventsSubscribed)
            {
                return;
            }

            GameEvents.onPartCouple.Add(OnPartCouple);
            GameEvents.onUndock.Add(OnUndock);
            GameEvents.onStageSeparation.Add(OnStageSeparation);
            GameEvents.onVesselWasModified.Add(OnVesselWasModified);
            GameEvents.onVesselCreate.Add(OnVesselCreate);
            GameEvents.onVesselChange.Add(OnVesselChange);
            GameEvents.onGameSceneLoadRequested.Add(OnGameSceneLoadRequested);
            _gameEventsSubscribed = true;
        }

        private void TryRegisterExecutive()
        {
            if (_registeredWithExecutive || _cleanedUp)
            {
                return;
            }

            KFSWExecutive? exec = KFSWExecutive.Instance;
            if (exec != null)
            {
                exec.RegisterCore(this);
                _registeredWithExecutive = true;
            }
        }

        private void BindVessel(Vessel? target)
        {
            if (_boundVessel == target)
            {
                _boundVesselId = _boundVessel != null ? _boundVessel.id : Guid.Empty;
                if (target != null)
                {
                    _wasLoaded = target.loaded;
                    _wasPacked = target.packed;
                    _sampler.RefreshCaches(target);
                    _injector.RefreshTorqueProviders(target);
                }

                return;
            }

            if (_boundVessel != null)
            {
                _boundVessel.OnFlyByWire -= OnFlyByWire;
                _injector.Release(_boundVessel, false);
            }

            _boundVessel = target;
            _boundVesselId = _boundVessel != null ? _boundVessel.id : Guid.Empty;
            if (_boundVessel != null)
            {
                _boundVessel.OnFlyByWire += OnFlyByWire;
                _wasLoaded = _boundVessel.loaded;
                _wasPacked = _boundVessel.packed;
                _sampler.RefreshCaches(_boundVessel);
                _injector.RefreshTorqueProviders(_boundVessel);
            }
            else
            {
                _wasLoaded = false;
                _wasPacked = false;
            }
        }

        private void HandleBoundVesselTransition()
        {
            if (part == null || vessel == null)
            {
                return;
            }

            Vessel? oldVessel = _boundVessel;
            Guid oldVesselId = _boundVesselId;
            BindVessel(vessel);
            if (oldVessel != null || (oldVesselId != Guid.Empty && oldVesselId != vessel.id))
            {
                _dispatcher?.InvalidateVesselScopedHandles();
            }

            KFSWExecutive.Instance?.OnCoreVesselChanged(this, oldVessel, vessel);
        }

        private void OnPartCouple(GameEvents.FromToAction<Part, Part> data)
        {
            if (_cleanedUp || part == null || vessel == null)
            {
                return;
            }

            Vessel? toVessel = data.to != null ? data.to.vessel : null;
            Vessel? fromVessel = data.from != null ? data.from.vessel : null;
            bool involvesThisCore = (toVessel != null && (toVessel == vessel || toVessel == _boundVessel))
                || (fromVessel != null && (fromVessel == vessel || fromVessel == _boundVessel));
            if (involvesThisCore)
            {
                _dispatcher?.InvalidateVesselScopedHandles();
            }

            Vessel? affected = involvesThisCore ? vessel : (toVessel ?? fromVessel ?? vessel);
            HandleVesselTopologyChanged(affected);
        }

        private void OnUndock(EventReport report)
        {
            if (_cleanedUp || part == null || vessel == null)
            {
                return;
            }

            Vessel? originVessel = report != null && report.origin != null ? report.origin.vessel : null;
            if (originVessel == null || originVessel == vessel || originVessel == _boundVessel)
            {
                _dispatcher?.InvalidateVesselScopedHandles();
            }

            HandleVesselTopologyChanged(originVessel ?? vessel);
        }

        private void OnStageSeparation(EventReport report)
        {
            if (_cleanedUp || part == null || vessel == null)
            {
                return;
            }

            Vessel? originVessel = report != null && report.origin != null ? report.origin.vessel : null;
            if (originVessel == null || originVessel == vessel || originVessel == _boundVessel)
            {
                _dispatcher?.InvalidateVesselScopedHandles();
            }

            HandleVesselTopologyChanged(originVessel ?? vessel);
        }

        private void OnVesselWasModified(Vessel v)
        {
            if (_cleanedUp || part == null || vessel == null)
            {
                return;
            }

            HandleVesselTopologyChanged(v);
        }

        private void OnVesselCreate(Vessel v)
        {
            if (_cleanedUp || part == null || vessel == null)
            {
                return;
            }

            HandleVesselTopologyChanged(v);
        }

        private void OnVesselChange(Vessel v)
        {
            if (_cleanedUp || part == null || vessel == null)
            {
                return;
            }

            if (vessel != _boundVessel || vessel.id != _boundVesselId)
            {
                HandleBoundVesselTransition();
            }
            else if (v == vessel)
            {
                _sampler.RefreshCaches(vessel);
                _injector.RefreshTorqueProviders(vessel);
                KFSWExecutive.Instance?.SyncCoreRegistration(this);
                KFSWExecutive.Instance?.RecomputeControlAuthority(vessel);
            }
        }

        private void HandleVesselTopologyChanged(Vessel? affectedVessel)
        {
            if (part == null || vessel == null)
            {
                return;
            }

            if (vessel != _boundVessel || vessel.id != _boundVesselId)
            {
                HandleBoundVesselTransition();
            }
            else if (affectedVessel == null || affectedVessel == vessel)
            {
                _sampler.RefreshCaches(vessel);
                _injector.RefreshTorqueProviders(vessel);
                KFSWExecutive.Instance?.SyncCoreRegistration(this);
                KFSWExecutive.Instance?.RecomputeControlAuthority(vessel);
            }
        }

        private void OnGameSceneLoadRequested(GameScenes scene)
        {
            Cleanup();
        }

        private void OnDestroy()
        {
            Cleanup();
        }

        private void Cleanup()
        {
            if (_cleanedUp)
            {
                return;
            }

            _cleanedUp = true;

            if (_gameEventsSubscribed)
            {
                GameEvents.onPartCouple.Remove(OnPartCouple);
                GameEvents.onUndock.Remove(OnUndock);
                GameEvents.onStageSeparation.Remove(OnStageSeparation);
                GameEvents.onVesselWasModified.Remove(OnVesselWasModified);
                GameEvents.onVesselCreate.Remove(OnVesselCreate);
                GameEvents.onVesselChange.Remove(OnVesselChange);
                GameEvents.onGameSceneLoadRequested.Remove(OnGameSceneLoadRequested);
                _gameEventsSubscribed = false;
            }

            if (_boundVessel != null)
            {
                _boundVessel.OnFlyByWire -= OnFlyByWire;
            }

            _injector.Release(_boundVessel, false);
            _boundVessel = null;
            _boundVesselId = Guid.Empty;
            _wasLoaded = false;

            if (_registeredWithExecutive)
            {
                KFSWExecutive.Instance?.UnregisterCore(this);
                _registeredWithExecutive = false;
            }

            DisposeInstance(ref _instance);
            DisposeModule(ref _module);
            _dispatcher?.ClearHandlesAndVisuals();
            _commandManifestJson = string.Empty;
        }

        private void EnforceControlModeCapabilities(ref ControlCommand cmd)
        {
            if (cmd.ModeFlags == (uint)ControlModeFlags.None)
            {
                return;
            }

            KfswCapabilities effective = EffectiveCapabilities;
            if (CapabilityGating.CheckControlModeAllowed((ControlModeFlags)cmd.ModeFlags, effective, out KfswCapabilities missingCap))
            {
                return;
            }

            uint originalFlags = cmd.ModeFlags;
            uint allowedFlags = 0u;
            for (int bit = 0; bit < 32; bit++)
            {
                uint mask = 1u << bit;
                if ((originalFlags & mask) == 0u)
                {
                    continue;
                }

                if (CapabilityGating.CheckControlModeAllowed((ControlModeFlags)mask, effective, out _))
                {
                    allowedFlags |= mask;
                }
            }

            cmd.ModeFlags = allowedFlags;

            if ((originalFlags & (uint)ControlModeFlags.CookedSteering) != 0u &&
                (allowedFlags & (uint)ControlModeFlags.CookedSteering) == 0u)
            {
                cmd.CookedTargetEci = default;
                cmd.CookedMaxStoppingTime = 0f;
                cmd.CookedFlags = 0u;
                _injector.ResetCookedSteering();
            }

            if ((originalFlags & (uint)ControlModeFlags.RawAttitude) != 0u &&
                (allowedFlags & (uint)ControlModeFlags.RawAttitude) == 0u)
            {
                cmd.Pitch = 0f;
                cmd.Yaw = 0f;
                cmd.Roll = 0f;
            }

            if ((originalFlags & (uint)ControlModeFlags.Throttle) != 0u &&
                (allowedFlags & (uint)ControlModeFlags.Throttle) == 0u)
            {
                cmd.Throttle = 0f;
            }

            if ((originalFlags & (uint)ControlModeFlags.Translation) != 0u &&
                (allowedFlags & (uint)ControlModeFlags.Translation) == 0u)
            {
                cmd.TranslateX = 0f;
                cmd.TranslateY = 0f;
                cmd.TranslateZ = 0f;
            }

            if ((originalFlags & (uint)ControlModeFlags.Wheel) != 0u &&
                (allowedFlags & (uint)ControlModeFlags.Wheel) == 0u)
            {
                cmd.WheelThrottle = 0f;
                cmd.WheelSteer = 0f;
            }

            float now = Time.unscaledTime;
            if (now - _lastCapabilityWarnTime >= CapabilityWarnCooldownSec)
            {
                _lastCapabilityWarnTime = now;
                string missingLabel = CapabilityGating.FormatCapabilities(missingCap);
                LogBuffer.Add(
                    LogLevel.Warn,
                    "[ERR_CAPABILITY_UNSUPPORTED] Disallowed control mode masked off (requires " +
                    missingLabel +
                    ", Tier " +
                    HardwareTier.ToString(CultureInfo.InvariantCulture) +
                    ").",
                    CurrentMet);
            }
        }

        private void EnsureFlashVolume()
        {
            int targetQuota = FlashQuotaBytes;
            if (_flash == null)
            {
                _flash = new FlashVolume(targetQuota);
                return;
            }

            if (_flash.QuotaBytes == targetQuota)
            {
                return;
            }

            FlashVolume resized = new FlashVolume(targetQuota);
            IReadOnlyList<KeyValuePair<string, string>> existing = _flash.ExportBase64();
            for (int i = 0; i < existing.Count; i++)
            {
                if (!resized.TryImportBase64(existing[i].Key, existing[i].Value, out AbiError err))
                {
                    Debug.LogWarning("[kFSW] Dropped FLASH_FILE '" + existing[i].Key +
                                     "' while resizing Flash to " + targetQuota.ToString(CultureInfo.InvariantCulture) +
                                     " B (" + err + ").");
                }
            }

            _flash = resized;
        }

        private void TryRefreshCachedStateFromLiveVm()
        {
            if (_executing || _instance == null)
            {
                return;
            }

            try
            {
                EnsureBuffers();
                int savedLen = _instance.SaveState(_scratchBuffer!, out uint schemaVersion, KwasmAbiConstants.EmergencyFuelBudget);
                if (savedLen > 0)
                {
                    if (StatePersistence.EncodeStateBase64(_scratchBuffer, savedLen, out string encoded))
                    {
                        _cachedStateBase64 = encoded;
                        _cachedStateSchemaVersion = schemaVersion;
                    }
                    else
                    {
                        Debug.LogWarning("[kFSW] Failed to encode saved VM state (" +
                                         savedLen.ToString(CultureInfo.InvariantCulture) + " B); keeping cached snapshot.");
                    }
                }
                else if (savedLen == 0)
                {
                    _cachedStateBase64 = string.Empty;
                    _cachedStateSchemaVersion = schemaVersion;
                }
                else if (savedLen == (int)KwasmStatus.MissingExport)
                {
                    // Program does not implement kfsw_save_state; leave cache untouched.
                }
                else
                {
                    KwasmStatus status = (KwasmStatus)savedLen;
                    string detail = status == KwasmStatus.ErrBufferTooSmall
                        ? "state payload exceeds " + StatePersistence.MaxStatePayloadBytes.ToString(CultureInfo.InvariantCulture) + " B limit"
                        : (string.IsNullOrEmpty(_instance.LastError) ? status.ToString() : status + ": " + _instance.LastError);
                    string cacheNote = !string.IsNullOrEmpty(_cachedStateBase64)
                        ? "cached snapshot is stale"
                        : "no cached snapshot available";
                    string message = "State save failed (" + detail + "); " + cacheNote + ".";
                    Debug.LogWarning("[kFSW] " + message);
                    LogBuffer.Add(LogLevel.Error, message, CurrentMet);
                    KFSWExecutive.Instance?.PostHudText("kFSW save failed (" + status + ") \u2014 snapshot may be stale", 4f, 0u, 0xFF4444FFu);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[kFSW] Exception during kfsw_save_state: " + ex.Message + "; keeping cached snapshot.");
            }
        }

        private static void WritePersistedSnapshot(
            ConfigNode node,
            VmState vmState,
            VmState preBrownoutState,
            string lastError,
            FaultKind faultKind,
            string stateBase64,
            uint stateSchemaVersion)
        {
            node.SetValue(StatePersistence.KeyVmState, StatePersistence.FormatVmState(vmState), createIfNotFound: true);

            if (vmState == VmState.Brownout)
            {
                node.SetValue(StatePersistence.KeyPreBrownoutState, StatePersistence.FormatVmState(preBrownoutState), createIfNotFound: true);
            }
            else
            {
                node.RemoveValue(StatePersistence.KeyPreBrownoutState);
            }

            if (vmState == VmState.Faulted)
            {
                FaultKind persistedKind = faultKind != FaultKind.None ? faultKind : FaultKind.RuntimeError;
                node.SetValue(StatePersistence.KeyFaultKind, StatePersistence.FormatFaultKind(persistedKind), createIfNotFound: true);
            }
            else
            {
                node.RemoveValue(StatePersistence.KeyFaultKind);
            }

            if (vmState == VmState.Faulted && !string.IsNullOrEmpty(lastError))
            {
                node.SetValue(StatePersistence.KeyLastError, StatePersistence.SanitizeConfigNodeValue(lastError, 512), createIfNotFound: true);
            }
            else
            {
                node.RemoveValue(StatePersistence.KeyLastError);
            }

            if (!string.IsNullOrEmpty(stateBase64))
            {
                node.SetValue(StatePersistence.KeyStateSchemaVersion, stateSchemaVersion.ToString(CultureInfo.InvariantCulture), createIfNotFound: true);
                node.SetValue(StatePersistence.KeyStateBase64, stateBase64, createIfNotFound: true);
            }
            else
            {
                node.RemoveValue(StatePersistence.KeyStateSchemaVersion);
                node.RemoveValue(StatePersistence.KeyStateBase64);
            }
        }

        private void LoadFlashFiles(ConfigNode? node)
        {
            Flash.Clear();
            if (node == null)
            {
                return;
            }

            ConfigNode[] flashNodes = node.GetNodes(FlashFileNodeName);
            if (flashNodes == null || flashNodes.Length == 0)
            {
                return;
            }

            int count = flashNodes.Length;
            if (count > MaxFlashFileNodes)
            {
                Debug.LogWarning("[kFSW] FLASH_FILE node count (" +
                                 count.ToString(CultureInfo.InvariantCulture) +
                                 ") exceeds limit (" +
                                 MaxFlashFileNodes.ToString(CultureInfo.InvariantCulture) +
                                 "); ignoring excess nodes.");
                count = MaxFlashFileNodes;
            }

            long maxBase64Chars = ((Flash.QuotaBytes + 2L) / 3L) * 4L + 4096L;
            for (int i = 0; i < count; i++)
            {
                ConfigNode fileNode = flashNodes[i];
                if (fileNode == null || !fileNode.HasValue("path") || !fileNode.HasValue("data"))
                {
                    Debug.LogWarning("[kFSW] Ignored malformed FLASH_FILE node missing 'path' or 'data'.");
                    continue;
                }

                string rawPath = fileNode.GetValue("path") ?? string.Empty;
                string rawData = fileNode.GetValue("data") ?? string.Empty;
                if (rawData.Length > maxBase64Chars)
                {
                    Debug.LogWarning("[kFSW] Ignored oversized FLASH_FILE '" + rawPath + "' (" +
                                     rawData.Length.ToString(CultureInfo.InvariantCulture) + " Base64 chars).");
                    continue;
                }

                if (!Flash.TryImportBase64(rawPath, rawData, out AbiError err))
                {
                    Debug.LogWarning("[kFSW] Ignored invalid FLASH_FILE '" + rawPath + "' (" + err + ").");
                }
            }
        }

        private void SaveFlashFiles(ConfigNode node)
        {
            node.RemoveNodes(FlashFileNodeName);
            IReadOnlyList<KeyValuePair<string, string>> entries = Flash.ExportBase64();
            for (int i = 0; i < entries.Count; i++)
            {
                ConfigNode fileNode = node.AddNode(FlashFileNodeName);
                fileNode.AddValue("path", entries[i].Key);
                fileNode.AddValue("data", entries[i].Value);
            }
        }

        private static string SanitizeCpuTag(string? rawTag)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
            {
                return string.Empty;
            }

            string trimmed = rawTag!.Trim();
            bool needsSanitize = false;
            bool prevRawSlash = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (char.IsControl(ch) || ch == '{' || ch == '}' || ch == '=' || (ch == '/' && prevRawSlash))
                {
                    needsSanitize = true;
                    break;
                }

                prevRawSlash = ch == '/';
            }

            if (!needsSanitize)
            {
                return trimmed;
            }

            StringBuilder sb = new StringBuilder(trimmed.Length);
            bool prevWrittenSlash = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (char.IsControl(ch) || ch == '{' || ch == '}' || ch == '=')
                {
                    continue;
                }

                if (ch == '/')
                {
                    if (prevWrittenSlash)
                    {
                        continue;
                    }

                    prevWrittenSlash = true;
                }
                else
                {
                    prevWrittenSlash = false;
                }

                sb.Append(ch);
            }

            return sb.ToString().Trim();
        }

        private void EnsureBuffers()
        {
            _commandInputBuffer ??= new byte[KwasmAbiConstants.CommandInputMax];
            _scratchBuffer ??= new byte[KwasmAbiConstants.ScratchSize];
        }

        private void BuildBootFileOptions(List<string> options, List<string> displays)
        {
            options.Clear();
            displays.Clear();
            options.Add(string.Empty);
            displays.Add("<None>");

            var files = ArchiveSettings.ListWasmFiles();
            if (files != null)
            {
                foreach (string file in files)
                {
                    if (!string.IsNullOrEmpty(file) && !options.Contains(file))
                    {
                        options.Add(file);
                        displays.Add(file);
                    }
                }
            }

            if (!string.IsNullOrEmpty(bootFile) && !options.Contains(bootFile))
            {
                options.Add(bootFile);
                displays.Add(bootFile + " (missing)");
            }
        }

        private void ApplyBootFileChooserOptions()
        {
            BaseField? field = Fields != null ? Fields[nameof(bootFile)] : null;
            if (field?.uiControlEditor is UI_ChooseOption chooser)
            {
                BuildBootFileOptions(_bootOptionsScratch, _bootDisplaysScratch);
                chooser.options = _bootOptionsScratch.ToArray();
                chooser.display = _bootDisplaysScratch.ToArray();
            }
        }

        private ulong ResolveMaxCyclesPerTick()
        {
            Part? prefab = part != null && part.partInfo != null ? part.partInfo.partPrefab : null;
            ModuleKFSWCore? prefabCore = prefab != null && prefab != part
                ? prefab.FindModuleImplementing<ModuleKFSWCore>()
                : null;

            if (prefabCore != null &&
                TryParsePositiveFuelBudget(prefabCore.fuelBudgetStr, out ulong prefabBudget))
            {
                _maxCyclesResolvedFromPrefab = true;
                return prefabBudget;
            }

            ulong tierDefault = GetDefaultMaxCyclesForTier(HardwareTier);
            if (TryParsePositiveFuelBudget(_initialFuelBudgetStr, out ulong initialBudget))
            {
                return Math.Min(initialBudget, tierDefault);
            }

            return tierDefault;
        }

        private static bool TryParsePositiveFuelBudget(string? raw, out ulong budget)
        {
            if (!string.IsNullOrEmpty(raw) &&
                ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsed) &&
                parsed > 0UL)
            {
                budget = parsed;
                return true;
            }

            budget = 0UL;
            return false;
        }

        private static ulong ParseFuelBudget(string? raw)
        {
            return TryParsePositiveFuelBudget(raw, out ulong parsed)
                ? parsed
                : KwasmAbiConstants.DefaultFuelBudget;
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                char[] chars = new char[hash.Length * 2];
                for (int i = 0; i < hash.Length; i++)
                {
                    byte b = hash[i];
                    chars[i * 2] = HexAlphabet[b >> 4];
                    chars[(i * 2) + 1] = HexAlphabet[b & 0x0F];
                }

                return new string(chars);
            }
        }

        private static int EncodeUtf8Truncated(string? text, byte[] dst, int maxBytes)
        {
            if (string.IsNullOrEmpty(text) || maxBytes <= 0)
            {
                return 0;
            }

            string value = text!;
            char[] chars = value.ToCharArray();
            int charCount = chars.Length;
            while (charCount > 0)
            {
                int count = Encoding.UTF8.GetByteCount(chars, 0, charCount);
                if (count <= maxBytes)
                {
                    return Encoding.UTF8.GetBytes(chars, 0, charCount, dst, 0);
                }

                charCount--;
                if (charCount > 0 && char.IsHighSurrogate(chars[charCount - 1]))
                {
                    charCount--;
                }
            }

            return 0;
        }

        private static void DisposeInstance(ref IKwasmInstance? instance)
        {
            if (instance != null)
            {
                IKwasmInstance toDispose = instance;
                instance = null;
                toDispose.Dispose();
            }
        }

        private static void DisposeModule(ref IKwasmModule? module)
        {
            if (module != null)
            {
                IKwasmModule toDispose = module;
                module = null;
                toDispose.Dispose();
            }
        }
    }
}
