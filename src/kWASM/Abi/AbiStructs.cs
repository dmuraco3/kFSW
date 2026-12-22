using System;
using System.Runtime.InteropServices;

namespace kWASM.Abi
{
    /// <summary>
    /// 3-component 64-bit vector. Size: 24 bytes, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3d
    {
        public const uint ExpectedSize = 24;

        /// <summary>Offset 0.</summary>
        public double X;

        /// <summary>Offset 8.</summary>
        public double Y;

        /// <summary>Offset 16.</summary>
        public double Z;

        public Vec3d(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    /// <summary>
    /// Active Hamilton quaternion (<c>v_dst = q * v_src * q*</c>). Size: 32 bytes, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Quatd
    {
        public const uint ExpectedSize = 32;

        /// <summary>Identity quaternion (0, 0, 0, 1).</summary>
        public static Quatd Identity => new Quatd(0.0, 0.0, 0.0, 1.0);

        /// <summary>Offset 0.</summary>
        public double X;

        /// <summary>Offset 8.</summary>
        public double Y;

        /// <summary>Offset 16.</summary>
        public double Z;

        /// <summary>Offset 24.</summary>
        public double W;

        public Quatd(double x, double y, double z, double w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }
    }

    /// <summary>
    /// Fixed-layout host-to-guest telemetry frame matching <c>docs/KWASM_ABI.md</c> §4.2.
    /// Total size: 416 bytes, Align: 8, zero implicit padding.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TelemetryFrame
    {
        public const uint ExpectedSize = 416;

        /// <summary>Offset 0: Always 416.</summary>
        public uint StructSize;

        /// <summary>Offset 4: Monotonic 50 Hz tick counter.</summary>
        public uint TickCount;

        /// <summary>Offset 8: Universal Time (s).</summary>
        public double Ut;

        /// <summary>Offset 16: Mission Elapsed Time (s).</summary>
        public double Met;

        /// <summary>Offset 24: Fixed physics delta time (s).</summary>
        public double Dt;

        /// <summary>Offset 32: Position relative to mainBody center (BodyInertial, m).</summary>
        public Vec3d PosEci;

        /// <summary>Offset 56: Orbital velocity (BodyInertial, m/s).</summary>
        public Vec3d VelEci;

        /// <summary>Offset 80: Surface-relative velocity (BodyInertial basis, m/s).</summary>
        public Vec3d VelSrf;

        /// <summary>Offset 104: Active Hamilton rotation from VesselBody (FRD) to BodyInertial (ECI).</summary>
        public Quatd AttitudeEci;

        /// <summary>Offset 136: Angular velocity in VesselBody (FRD, rad/s).</summary>
        public Vec3d AngVelBody;

        /// <summary>Offset 160: Altitude above sea level (m).</summary>
        public double AltitudeAsl;

        /// <summary>Offset 168: Radar altitude above terrain/water (m).</summary>
        public double AltitudeRadar;

        /// <summary>Offset 176: Geodetic latitude (rad).</summary>
        public double Latitude;

        /// <summary>Offset 184: Geodetic longitude (rad).</summary>
        public double Longitude;

        /// <summary>Offset 192: Apoapsis altitude ASL (m).</summary>
        public double Apoapsis;

        /// <summary>Offset 200: Periapsis altitude ASL (m).</summary>
        public double Periapsis;

        /// <summary>Offset 208: Time to apoapsis (s).</summary>
        public double TimeToAp;

        /// <summary>Offset 216: Time to periapsis (s).</summary>
        public double TimeToPe;

        /// <summary>Offset 224: Orbital inclination (rad).</summary>
        public double Inclination;

        /// <summary>Offset 232: Orbital eccentricity (dimensionless).</summary>
        public double Eccentricity;

        /// <summary>Offset 240: Semi-major axis (m).</summary>
        public double SemiMajorAxis;

        /// <summary>Offset 248: Longitude of ascending node (rad).</summary>
        public double Lan;

        /// <summary>Offset 256: Argument of periapsis (rad).</summary>
        public double ArgPe;

        /// <summary>Offset 264: True anomaly (rad).</summary>
        public double TrueAnomaly;

        /// <summary>Offset 272: Total vessel mass (kg).</summary>
        public double Mass;

        /// <summary>Offset 280: Current available max thrust of active engines (N).</summary>
        public double MaxThrust;

        /// <summary>Offset 288: Current actual thrust (N).</summary>
        public double CurrentThrust;

        /// <summary>Offset 296: Combined effective specific impulse of active engines (s).</summary>
        public double Isp;

        /// <summary>Offset 304: Dynamic pressure (Pa).</summary>
        public double DynamicPressure;

        /// <summary>Offset 312: Static atmospheric pressure (Pa).</summary>
        public double StaticPressure;

        /// <summary>Offset 320: Atmospheric density (kg/m^3).</summary>
        public double AtmDensity;

        /// <summary>Offset 328: Mach number (dimensionless).</summary>
        public double Mach;

        /// <summary>Offset 336: mainBody gravitational parameter GM (m^3/s^2).</summary>
        public double BodyMu;

        /// <summary>Offset 344: mainBody radius (m).</summary>
        public double BodyRadius;

        /// <summary>Offset 352: Current vessel ElectricCharge.</summary>
        public double ElectricCharge;

        /// <summary>Offset 360: Maximum vessel ElectricCharge.</summary>
        public double ElectricChargeMax;

        /// <summary>Offset 368: CommNet signal strength [0.0, 1.0].</summary>
        public double CommnetSignal;

        /// <summary>Offset 376: Non-owning FlightGlobals.Bodies index (-1 if none).</summary>
        public int MainBodyId;

        /// <summary>Offset 380: Target type (<see cref="Abi.TargetType"/>).</summary>
        public uint TargetType;

        /// <summary>Offset 384: Current mainBody.directRotAngle (rad).</summary>
        public double BodyRotAngle;

        /// <summary>Offset 392: Current KSP stage index.</summary>
        public int CurrentStage;

        /// <summary>Offset 396: Flight situation (<see cref="Abi.Situation"/>).</summary>
        public uint Situation;

        /// <summary>Offset 400: Status bitmask (<see cref="TelemetryFlags"/>).</summary>
        public uint Flags;

        /// <summary>Offset 404: Custom01-Custom10 action group bitmask (BIT0..BIT9).</summary>
        public uint ActionGroups;

        /// <summary>Offset 408: Active cooked-steering angular error (rad).</summary>
        public double SteeringErrorRad;

        /// <summary>
        /// Creates a zero-initialized <see cref="TelemetryFrame"/> with <see cref="StructSize"/> set to 416.
        /// </summary>
        public static TelemetryFrame Create()
        {
            return new TelemetryFrame
            {
                StructSize = ExpectedSize,
            };
        }
    }

    /// <summary>
    /// Fixed-layout guest-to-host control command matching <c>docs/KWASM_ABI.md</c> §4.3.
    /// Total size: 112 bytes, Align: 8, zero implicit padding.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ControlCommand
    {
        public const uint ExpectedSize = 112;

        /// <summary>Offset 0: Always 112.</summary>
        public uint StructSize;

        /// <summary>Offset 4: Mode bitmask (<see cref="ControlModeFlags"/>).</summary>
        public uint ModeFlags;

        /// <summary>Offset 8: Raw pitch [-1, 1] (+1 nose up).</summary>
        public float Pitch;

        /// <summary>Offset 12: Raw yaw [-1, 1] (+1 starboard).</summary>
        public float Yaw;

        /// <summary>Offset 16: Raw roll [-1, 1] (+1 clockwise/right).</summary>
        public float Roll;

        /// <summary>Offset 20: Main throttle [0, 1].</summary>
        public float Throttle;

        /// <summary>Offset 24: FRD fore/aft translation [-1, 1] (+1 forward).</summary>
        public float TranslateX;

        /// <summary>Offset 28: FRD starboard/port translation [-1, 1] (+1 starboard).</summary>
        public float TranslateY;

        /// <summary>Offset 32: FRD ventral/dorsal translation [-1, 1] (+1 ventral/down).</summary>
        public float TranslateZ;

        /// <summary>Offset 36: Rover throttle [-1, 1].</summary>
        public float WheelThrottle;

        /// <summary>Offset 40: Rover steering [-1, 1].</summary>
        public float WheelSteer;

        /// <summary>Offset 44: One-shot discrete triggers (<see cref="Abi.DiscreteTriggers"/>).</summary>
        public uint DiscreteTriggers;

        /// <summary>Offset 48: Standard toggle group mask (<see cref="Abi.ToggleMask"/>).</summary>
        public uint ToggleMask;

        /// <summary>Offset 52: Desired on/off value for bits set in <see cref="ToggleMask"/>.</summary>
        public uint ToggleValues;

        /// <summary>Offset 56: Custom01-Custom10 action group mask (BIT0..BIT9).</summary>
        public uint CustomAgMask;

        /// <summary>Offset 60: Desired on/off value for bits set in <see cref="CustomAgMask"/>.</summary>
        public uint CustomAgValues;

        /// <summary>Offset 64: Target attitude (VesselBody -> BodyInertial) when COOKED_STEERING is set.</summary>
        public Quatd CookedTargetEci;

        /// <summary>Offset 96: Steering stopping time tuning (0.0 = default 2.0 s).</summary>
        public float CookedMaxStoppingTime;

        /// <summary>Offset 100: Cooked steering flags (<see cref="Abi.CookedFlags"/>).</summary>
        public uint CookedFlags;

        /// <summary>Offset 104: Stock SAS mode (<see cref="Abi.SasMode"/>).</summary>
        public uint SasMode;

        /// <summary>Offset 108: Explicit padding (must be 0).</summary>
        public uint Pad0;

        /// <summary>
        /// Creates a zero-initialized <see cref="ControlCommand"/> with <see cref="StructSize"/> set to 112.
        /// </summary>
        public static ControlCommand Create()
        {
            return new ControlCommand
            {
                StructSize = ExpectedSize,
            };
        }
    }

    /// <summary>
    /// Part metadata returned by <c>host_part_get_info</c>. Size: 56 bytes, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PartInfo
    {
        public const uint ExpectedSize = 56;

        /// <summary>Offset 0: Wet mass (kg).</summary>
        public double MassKg;

        /// <summary>Offset 8: Dry mass (kg).</summary>
        public double DryMassKg;

        /// <summary>Offset 16: Temperature (K).</summary>
        public double TempK;

        /// <summary>Offset 24: Max temperature (K).</summary>
        public double MaxTempK;

        /// <summary>Offset 32: KSP part.flightID (non-owning ID).</summary>
        public ulong FlightId;

        /// <summary>Offset 40: inverseStage.</summary>
        public int Stage;

        /// <summary>Offset 44: decoupleStage.</summary>
        public int DecoupleStage;

        /// <summary>Offset 48: Flags (<see cref="PartInfoFlags"/>).</summary>
        public uint Flags;

        /// <summary>Offset 52: Explicit padding (must be 0).</summary>
        public uint Pad0;
    }

    /// <summary>
    /// Celestial body metadata returned by <c>host_body_get_info</c>. Size: 56 bytes, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BodyInfo
    {
        public const uint ExpectedSize = 56;

        /// <summary>Offset 0: Gravitational parameter GM (m^3/s^2).</summary>
        public double Mu;

        /// <summary>Offset 8: Body radius (m).</summary>
        public double RadiusM;

        /// <summary>Offset 16: Atmosphere height (m; 0 if airless).</summary>
        public double AtmHeightM;

        /// <summary>Offset 24: Rotation period (s).</summary>
        public double RotationPeriodS;

        /// <summary>Offset 32: Sphere of influence radius (m; Inf for Sun).</summary>
        public double SoiRadiusM;

        /// <summary>Offset 40: FlightGlobals.Bodies index.</summary>
        public int BodyId;

        /// <summary>Offset 44: Parent body index (-1 for Sun).</summary>
        public int ParentBodyId;

        /// <summary>Offset 48: Flags (<see cref="BodyInfoFlags"/>).</summary>
        public uint Flags;

        /// <summary>Offset 52: Explicit padding (must be 0).</summary>
        public uint Pad0;
    }

    /// <summary>
    /// Conic patch metadata returned by <c>host_orbit_get_patch_info</c>. Size: 88 bytes, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct OrbitPatchInfo
    {
        public const uint ExpectedSize = 88;

        /// <summary>Offset 0: Apoapsis altitude (m).</summary>
        public double ApoapsisM;

        /// <summary>Offset 8: Periapsis altitude (m).</summary>
        public double PeriapsisM;

        /// <summary>Offset 16: Semi-major axis (m).</summary>
        public double SemiMajorAxisM;

        /// <summary>Offset 24: Eccentricity.</summary>
        public double Eccentricity;

        /// <summary>Offset 32: Inclination (rad).</summary>
        public double InclinationRad;

        /// <summary>Offset 40: Longitude of ascending node (rad).</summary>
        public double LanRad;

        /// <summary>Offset 48: Argument of periapsis (rad).</summary>
        public double ArgPeRad;

        /// <summary>Offset 56: Patch start UT (s).</summary>
        public double StartUt;

        /// <summary>Offset 64: Patch end UT (s).</summary>
        public double EndUt;

        /// <summary>Offset 72: Reference body index.</summary>
        public int BodyId;

        /// <summary>Offset 76: Patch end transition (<see cref="OrbitEndTransition"/>).</summary>
        public uint EndTransition;

        /// <summary>Offset 80: Reserved (must be 0).</summary>
        public ulong Reserved;
    }

    /// <summary>
    /// Vessel bounding box in VesselBody FRD coordinates relative to CoM. Size: 48 bytes, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VesselBounds
    {
        public const uint ExpectedSize = 48;

        /// <summary>Offset 0.</summary>
        public Vec3d MinFrd;

        /// <summary>Offset 24.</summary>
        public Vec3d MaxFrd;
    }

    /// <summary>
    /// Retained-mode GUI event returned by <c>host_gui_poll_events</c>. Size: 24 bytes, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GuiEvent
    {
        public const uint ExpectedSize = 24;

        /// <summary>Offset 0: Widget handle.</summary>
        public ulong WidgetH;

        /// <summary>Offset 8: Numeric event value.</summary>
        public double ValueF64;

        /// <summary>Offset 16: Event type (<see cref="GuiEventType"/>).</summary>
        public uint EventType;

        /// <summary>Offset 20: UTF-8 text length (read via host_gui_widget_get_text).</summary>
        public uint TextLen;
    }

    /// <summary>
    /// Native callback table passed to <c>kwasm_instance_new</c>. Size: 16 bytes on 64-bit, Align: 8.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct KwasmHostCallbacks
    {
        public const uint ExpectedSize = 16;

        /// <summary>Offset 0: Struct size in bytes (16 on 64-bit).</summary>
        public uint StructSize;

        /// <summary>Offset 4: Explicit padding (must be 0).</summary>
        public uint Pad0;

        /// <summary>Offset 8: Pointer to static pinned <c>KwasmHostDispatchFn</c>.</summary>
        public IntPtr Dispatch;

        public static KwasmHostCallbacks Create(IntPtr dispatch)
        {
            return new KwasmHostCallbacks
            {
                StructSize = (uint)Marshal.SizeOf<KwasmHostCallbacks>(),
                Pad0 = 0,
                Dispatch = dispatch,
            };
        }
    }
}
