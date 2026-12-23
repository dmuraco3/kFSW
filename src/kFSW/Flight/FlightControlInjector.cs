using System.Collections.Generic;
using kFSW.Core;
using kWASM.Abi;
using KSP.UI.Screens;

namespace kFSW.Flight
{
    /// <summary>
    /// Buffers the latest <see cref="ControlCommand"/> from a running WASM instance, applies discrete
    /// one-shot/toggle actions once per tick, and injects continuous axes inside <c>vessel.OnFlyByWire</c>.
    /// </summary>
    public sealed class FlightControlInjector
    {
        private readonly CookedSteeringController _cookedSteering = new CookedSteeringController();
        private ControlCommand _pending;
        private bool _hasPending;
        private bool _cookedDirty;
        private bool _wasThrottleActive;
        private float _lastCommandedThrottle;
        private readonly List<Part> _stagePartsScratch = new List<Part>(32);

        public double SteeringErrorRad => _cookedSteering.SteeringErrorRad;

        public FlightControlInjector()
        {
            TelemetryMath.ZeroCommandFailSafe(ref _pending);
        }

        public void RefreshTorqueProviders(Vessel? vessel)
        {
            _cookedSteering.RefreshTorqueProviders(vessel);
        }

        public void ResetCookedSteering()
        {
            _cookedSteering.Reset();
            _cookedDirty = false;
        }

        public void SetPendingCommand(ref ControlCommand cmd, Vessel? vessel = null)
        {
            _pending = cmd;
            TelemetryMath.SanitizeControlCommand(ref _pending);
            _hasPending = true;

            if ((_pending.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0u)
            {
                _cookedDirty = true;
                _cookedSteering.PreviewSteeringError(vessel, in _pending);
            }
            else
            {
                _cookedSteering.Reset();
                _cookedDirty = false;
            }
        }

        public void Release(Vessel? vessel, bool cutThrottleToZero)
        {
            TelemetryMath.ZeroCommandFailSafe(ref _pending);
            _hasPending = false;
            _cookedSteering.Reset();
            _cookedDirty = false;

            if (cutThrottleToZero)
            {
                if (vessel != null)
                {
                    if (vessel.ctrlState != null)
                    {
                        vessel.ctrlState.mainThrottle = 0f;
                    }

                    if (vessel.isActiveVessel && FlightInputHandler.state != null)
                    {
                        FlightInputHandler.state.mainThrottle = 0f;
                    }
                }

                _lastCommandedThrottle = 0f;
                _wasThrottleActive = false;
            }
            else if (_wasThrottleActive)
            {
                if (vessel != null && vessel.isActiveVessel && FlightInputHandler.state != null)
                {
                    FlightInputHandler.state.mainThrottle = _lastCommandedThrottle;
                }

                _wasThrottleActive = false;
            }
        }

        /// <summary>
        /// Applies discrete toggles, custom action groups, SAS mode changes, staging, and stock abort.
        /// Must be called strictly once per physics tick after <c>kwasm_tick</c>, never inside <c>OnFlyByWire</c>.
        /// </summary>
        public void ApplyDiscreteActions(Vessel vessel, ref ControlCommand cmd)
        {
            if (vessel == null)
            {
                return;
            }

            ActionGroupList? groups = vessel.ActionGroups;
            bool cookedActive = (cmd.ModeFlags & (uint)ControlModeFlags.CookedSteering) != 0u;
            bool overrideSas = cookedActive || (cmd.ModeFlags & (uint)ControlModeFlags.OverrideSas) != 0u;
            bool toggleMaskSetsSasOff = (cmd.ToggleMask & (uint)ToggleMask.Sas) != 0u &&
                                        (cmd.ToggleValues & (uint)ToggleMask.Sas) == 0u;

            if (groups != null && overrideSas && groups[KSPActionGroup.SAS])
            {
                groups.SetGroup(KSPActionGroup.SAS, false);
            }

            if (groups != null && cmd.ToggleMask != 0u)
            {
                if (!overrideSas)
                {
                    ApplyToggle(groups, cmd.ToggleMask, cmd.ToggleValues, (uint)ToggleMask.Sas, KSPActionGroup.SAS);
                }
                else if (toggleMaskSetsSasOff)
                {
                    groups.SetGroup(KSPActionGroup.SAS, false);
                }

                ApplyToggle(groups, cmd.ToggleMask, cmd.ToggleValues, (uint)ToggleMask.Rcs, KSPActionGroup.RCS);
                ApplyToggle(groups, cmd.ToggleMask, cmd.ToggleValues, (uint)ToggleMask.Gear, KSPActionGroup.Gear);
                ApplyToggle(groups, cmd.ToggleMask, cmd.ToggleValues, (uint)ToggleMask.Brakes, KSPActionGroup.Brakes);
                ApplyToggle(groups, cmd.ToggleMask, cmd.ToggleValues, (uint)ToggleMask.Lights, KSPActionGroup.Light);
            }

            if (groups != null && cmd.CustomAgMask != 0u)
            {
                KSPActionGroup[] customGroups = TelemetrySampler.CustomActionGroups;
                for (int i = 0; i < customGroups.Length; i++)
                {
                    uint bit = 1u << i;
                    if ((cmd.CustomAgMask & bit) != 0u)
                    {
                        groups.SetGroup(customGroups[i], (cmd.CustomAgValues & bit) != 0u);
                    }
                }
            }

            if (!overrideSas && !toggleMaskSetsSasOff && cmd.SasMode != (uint)SasMode.Unchanged && vessel.Autopilot != null)
            {
                if (TryMapSasMode((SasMode)cmd.SasMode, out VesselAutopilot.AutopilotMode mode) &&
                    vessel.Autopilot.CanSetMode(mode))
                {
                    if (groups != null && !groups[KSPActionGroup.SAS])
                    {
                        vessel.Autopilot.Enable(mode);
                    }
                    else
                    {
                        vessel.Autopilot.SetMode(mode);
                    }
                }
            }

            uint triggers = cmd.DiscreteTriggers;
            if ((triggers & (uint)DiscreteTriggers.Stage) != 0u)
            {
                TriggerNextStage(vessel);
            }

            if ((triggers & (uint)DiscreteTriggers.Abort) != 0u)
            {
                TriggerStockAbort(vessel);
            }
        }

        /// <summary>
        /// Fires stock <see cref="KSPActionGroup.Abort"/> directly and cuts throttle to zero without re-entering guest code.
        /// </summary>
        public void TriggerStockAbort(Vessel vessel)
        {
            if (vessel == null)
            {
                return;
            }

            if (vessel.ActionGroups != null)
            {
                vessel.ActionGroups.SetGroup(KSPActionGroup.Abort, true);
            }

            _pending.Throttle = 0f;
            _pending.ModeFlags &= ~(uint)(ControlModeFlags.Throttle | ControlModeFlags.CookedSteering | ControlModeFlags.RawAttitude);
            _cookedSteering.Reset();
            _cookedDirty = false;
            _lastCommandedThrottle = 0f;
            _wasThrottleActive = false;

            if (vessel.ctrlState != null)
            {
                vessel.ctrlState.mainThrottle = 0f;
            }

            if (vessel.isActiveVessel && FlightInputHandler.state != null)
            {
                FlightInputHandler.state.mainThrottle = 0f;
            }
        }

        public void ApplyFlyByWire(Vessel vessel, FlightCtrlState state, bool hasControlAuth)
        {
            if (vessel == null || state == null)
            {
                return;
            }

            if (!hasControlAuth || !_hasPending)
            {
                if (_wasThrottleActive)
                {
                    SyncActiveVesselThrottle(vessel, state, _lastCommandedThrottle);
                    _wasThrottleActive = false;
                }

                return;
            }

            ControlModeFlags mode = (ControlModeFlags)_pending.ModeFlags;

            if ((mode & ControlModeFlags.CookedSteering) != 0)
            {
                // Auto-disable stock SAS if re-enabled mid-tick to avoid dual-controller oscillation.
                if (vessel.ActionGroups != null && vessel.ActionGroups[KSPActionGroup.SAS])
                {
                    vessel.ActionGroups.SetGroup(KSPActionGroup.SAS, false);
                }

                if (_cookedDirty)
                {
                    _cookedSteering.Step(
                        vessel,
                        in _pending,
                        TelemetryMath.SafeDouble(TimeWarp.fixedDeltaTime),
                        out _,
                        out _,
                        out _);
                    _cookedDirty = false;
                }

                _cookedSteering.ApplyCached(state);
            }
            else if ((mode & ControlModeFlags.RawAttitude) != 0)
            {
                state.pitch = _pending.Pitch;
                state.yaw = _pending.Yaw;
                state.roll = _pending.Roll;
            }

            if ((mode & ControlModeFlags.Throttle) != 0)
            {
                state.mainThrottle = _pending.Throttle;
                _lastCommandedThrottle = _pending.Throttle;
                _wasThrottleActive = true;
            }
            else if (_wasThrottleActive)
            {
                SyncActiveVesselThrottle(vessel, state, _lastCommandedThrottle);
                _wasThrottleActive = false;
            }

            if ((mode & ControlModeFlags.Translation) != 0)
            {
                TelemetryMath.MapFrdTranslationToKsp(
                    _pending.TranslateX,
                    _pending.TranslateY,
                    _pending.TranslateZ,
                    out float kspX,
                    out float kspY,
                    out float kspZ);
                state.X = kspX;
                state.Y = kspY;
                state.Z = kspZ;
            }

            if ((mode & ControlModeFlags.Wheel) != 0)
            {
                state.wheelThrottle = _pending.WheelThrottle;
                state.wheelSteer = _pending.WheelSteer;
            }
        }

        private void TriggerNextStage(Vessel vessel)
        {
            if (vessel.isActiveVessel)
            {
                StageManager.ActivateNextStage();
                return;
            }

            int currentStage = vessel.currentStage;
            if (currentStage <= 0)
            {
                return;
            }

            List<Part>? parts = vessel.parts;
            if (parts == null)
            {
                return;
            }

            int targetStage = -1;
            _stagePartsScratch.Clear();
            for (int stage = currentStage - 1; stage >= 0; stage--)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    Part p = parts[i];
                    if (p != null && p.vessel == vessel && p.inverseStage == stage)
                    {
                        _stagePartsScratch.Add(p);
                    }
                }

                if (_stagePartsScratch.Count > 0)
                {
                    targetStage = stage;
                    break;
                }
            }

            if (targetStage < 0)
            {
                vessel.currentStage = 0;
                return;
            }

            vessel.currentStage = targetStage;
            for (int i = 0; i < _stagePartsScratch.Count; i++)
            {
                Part p = _stagePartsScratch[i];
                if (p != null && p.vessel == vessel)
                {
                    p.activate(targetStage, vessel);
                }
            }

            _stagePartsScratch.Clear();
        }

        private static void SyncActiveVesselThrottle(Vessel vessel, FlightCtrlState state, float throttle)
        {
            state.mainThrottle = throttle;
            if (vessel.isActiveVessel && FlightInputHandler.state != null)
            {
                FlightInputHandler.state.mainThrottle = throttle;
            }
        }

        private static void ApplyToggle(
            ActionGroupList groups,
            uint mask,
            uint values,
            uint bit,
            KSPActionGroup group)
        {
            if ((mask & bit) != 0u)
            {
                groups.SetGroup(group, (values & bit) != 0u);
            }
        }

        private static bool TryMapSasMode(SasMode sasMode, out VesselAutopilot.AutopilotMode mode)
        {
            // Explicit mapping because KSP's AutopilotMode orders RadialIn/RadialOut opposite to KWASM_ABI.md.
            switch (sasMode)
            {
                case SasMode.StabilityAssist:
                    mode = VesselAutopilot.AutopilotMode.StabilityAssist;
                    return true;
                case SasMode.Prograde:
                    mode = VesselAutopilot.AutopilotMode.Prograde;
                    return true;
                case SasMode.Retrograde:
                    mode = VesselAutopilot.AutopilotMode.Retrograde;
                    return true;
                case SasMode.Normal:
                    mode = VesselAutopilot.AutopilotMode.Normal;
                    return true;
                case SasMode.Antinormal:
                    mode = VesselAutopilot.AutopilotMode.Antinormal;
                    return true;
                case SasMode.RadialOut:
                    mode = VesselAutopilot.AutopilotMode.RadialOut;
                    return true;
                case SasMode.RadialIn:
                    mode = VesselAutopilot.AutopilotMode.RadialIn;
                    return true;
                case SasMode.Target:
                    mode = VesselAutopilot.AutopilotMode.Target;
                    return true;
                case SasMode.AntiTarget:
                    mode = VesselAutopilot.AutopilotMode.AntiTarget;
                    return true;
                case SasMode.Maneuver:
                    mode = VesselAutopilot.AutopilotMode.Maneuver;
                    return true;
                default:
                    mode = VesselAutopilot.AutopilotMode.StabilityAssist;
                    return false;
            }
        }
    }
}
