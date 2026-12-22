using System.Runtime.InteropServices;
using kWASM.Abi;
using Xunit;

namespace kWASM.Tests
{
    public sealed class AbiLayoutTests
    {
        private static void AssertOffset<T>(string fieldName, int expectedOffset)
            where T : struct
        {
            int actual = Marshal.OffsetOf<T>(fieldName).ToInt32();
            Assert.True(
                actual == expectedOffset,
                $"{typeof(T).Name}.{fieldName}: expected offset {expectedOffset}, got {actual}.");
        }

        [Fact]
        public void Vec3d_LayoutMatchesAbi()
        {
            Assert.Equal((int)Vec3d.ExpectedSize, Marshal.SizeOf<Vec3d>());
            AssertOffset<Vec3d>(nameof(Vec3d.X), 0);
            AssertOffset<Vec3d>(nameof(Vec3d.Y), 8);
            AssertOffset<Vec3d>(nameof(Vec3d.Z), 16);
        }

        [Fact]
        public void Quatd_LayoutMatchesAbi()
        {
            Assert.Equal((int)Quatd.ExpectedSize, Marshal.SizeOf<Quatd>());
            AssertOffset<Quatd>(nameof(Quatd.X), 0);
            AssertOffset<Quatd>(nameof(Quatd.Y), 8);
            AssertOffset<Quatd>(nameof(Quatd.Z), 16);
            AssertOffset<Quatd>(nameof(Quatd.W), 24);
        }

        [Fact]
        public void TelemetryFrame_LayoutMatchesAbi()
        {
            Assert.Equal((int)TelemetryFrame.ExpectedSize, Marshal.SizeOf<TelemetryFrame>());
            Assert.Equal(416, Marshal.SizeOf<TelemetryFrame>());
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.StructSize), 0);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.TickCount), 4);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Ut), 8);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Met), 16);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Dt), 24);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.PosEci), 32);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.VelEci), 56);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.VelSrf), 80);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.AttitudeEci), 104);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.AngVelBody), 136);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.AltitudeAsl), 160);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.AltitudeRadar), 168);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Latitude), 176);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Longitude), 184);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Apoapsis), 192);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Periapsis), 200);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.TimeToAp), 208);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.TimeToPe), 216);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Inclination), 224);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Eccentricity), 232);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.SemiMajorAxis), 240);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Lan), 248);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.ArgPe), 256);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.TrueAnomaly), 264);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Mass), 272);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.MaxThrust), 280);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.CurrentThrust), 288);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Isp), 296);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.DynamicPressure), 304);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.StaticPressure), 312);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.AtmDensity), 320);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Mach), 328);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.BodyMu), 336);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.BodyRadius), 344);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.ElectricCharge), 352);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.ElectricChargeMax), 360);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.CommnetSignal), 368);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.MainBodyId), 376);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.TargetType), 380);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.BodyRotAngle), 384);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.CurrentStage), 392);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Situation), 396);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.Flags), 400);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.ActionGroups), 404);
            AssertOffset<TelemetryFrame>(nameof(TelemetryFrame.SteeringErrorRad), 408);
        }

        [Fact]
        public void ControlCommand_LayoutMatchesAbi()
        {
            Assert.Equal((int)ControlCommand.ExpectedSize, Marshal.SizeOf<ControlCommand>());
            Assert.Equal(112, Marshal.SizeOf<ControlCommand>());
            AssertOffset<ControlCommand>(nameof(ControlCommand.StructSize), 0);
            AssertOffset<ControlCommand>(nameof(ControlCommand.ModeFlags), 4);
            AssertOffset<ControlCommand>(nameof(ControlCommand.Pitch), 8);
            AssertOffset<ControlCommand>(nameof(ControlCommand.Yaw), 12);
            AssertOffset<ControlCommand>(nameof(ControlCommand.Roll), 16);
            AssertOffset<ControlCommand>(nameof(ControlCommand.Throttle), 20);
            AssertOffset<ControlCommand>(nameof(ControlCommand.TranslateX), 24);
            AssertOffset<ControlCommand>(nameof(ControlCommand.TranslateY), 28);
            AssertOffset<ControlCommand>(nameof(ControlCommand.TranslateZ), 32);
            AssertOffset<ControlCommand>(nameof(ControlCommand.WheelThrottle), 36);
            AssertOffset<ControlCommand>(nameof(ControlCommand.WheelSteer), 40);
            AssertOffset<ControlCommand>(nameof(ControlCommand.DiscreteTriggers), 44);
            AssertOffset<ControlCommand>(nameof(ControlCommand.ToggleMask), 48);
            AssertOffset<ControlCommand>(nameof(ControlCommand.ToggleValues), 52);
            AssertOffset<ControlCommand>(nameof(ControlCommand.CustomAgMask), 56);
            AssertOffset<ControlCommand>(nameof(ControlCommand.CustomAgValues), 60);
            AssertOffset<ControlCommand>(nameof(ControlCommand.CookedTargetEci), 64);
            AssertOffset<ControlCommand>(nameof(ControlCommand.CookedMaxStoppingTime), 96);
            AssertOffset<ControlCommand>(nameof(ControlCommand.CookedFlags), 100);
            AssertOffset<ControlCommand>(nameof(ControlCommand.SasMode), 104);
            AssertOffset<ControlCommand>(nameof(ControlCommand.Pad0), 108);
        }

        [Fact]
        public void PartInfo_LayoutMatchesAbi()
        {
            Assert.Equal((int)PartInfo.ExpectedSize, Marshal.SizeOf<PartInfo>());
            Assert.Equal(56, Marshal.SizeOf<PartInfo>());
            AssertOffset<PartInfo>(nameof(PartInfo.MassKg), 0);
            AssertOffset<PartInfo>(nameof(PartInfo.DryMassKg), 8);
            AssertOffset<PartInfo>(nameof(PartInfo.TempK), 16);
            AssertOffset<PartInfo>(nameof(PartInfo.MaxTempK), 24);
            AssertOffset<PartInfo>(nameof(PartInfo.FlightId), 32);
            AssertOffset<PartInfo>(nameof(PartInfo.Stage), 40);
            AssertOffset<PartInfo>(nameof(PartInfo.DecoupleStage), 44);
            AssertOffset<PartInfo>(nameof(PartInfo.Flags), 48);
            AssertOffset<PartInfo>(nameof(PartInfo.Pad0), 52);
        }

        [Fact]
        public void BodyInfo_LayoutMatchesAbi()
        {
            Assert.Equal((int)BodyInfo.ExpectedSize, Marshal.SizeOf<BodyInfo>());
            Assert.Equal(56, Marshal.SizeOf<BodyInfo>());
            AssertOffset<BodyInfo>(nameof(BodyInfo.Mu), 0);
            AssertOffset<BodyInfo>(nameof(BodyInfo.RadiusM), 8);
            AssertOffset<BodyInfo>(nameof(BodyInfo.AtmHeightM), 16);
            AssertOffset<BodyInfo>(nameof(BodyInfo.RotationPeriodS), 24);
            AssertOffset<BodyInfo>(nameof(BodyInfo.SoiRadiusM), 32);
            AssertOffset<BodyInfo>(nameof(BodyInfo.BodyId), 40);
            AssertOffset<BodyInfo>(nameof(BodyInfo.ParentBodyId), 44);
            AssertOffset<BodyInfo>(nameof(BodyInfo.Flags), 48);
            AssertOffset<BodyInfo>(nameof(BodyInfo.Pad0), 52);
        }

        [Fact]
        public void OrbitPatchInfo_LayoutMatchesAbi()
        {
            Assert.Equal((int)OrbitPatchInfo.ExpectedSize, Marshal.SizeOf<OrbitPatchInfo>());
            Assert.Equal(88, Marshal.SizeOf<OrbitPatchInfo>());
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.ApoapsisM), 0);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.PeriapsisM), 8);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.SemiMajorAxisM), 16);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.Eccentricity), 24);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.InclinationRad), 32);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.LanRad), 40);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.ArgPeRad), 48);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.StartUt), 56);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.EndUt), 64);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.BodyId), 72);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.EndTransition), 76);
            AssertOffset<OrbitPatchInfo>(nameof(OrbitPatchInfo.Reserved), 80);
        }

        [Fact]
        public void VesselBounds_LayoutMatchesAbi()
        {
            Assert.Equal((int)VesselBounds.ExpectedSize, Marshal.SizeOf<VesselBounds>());
            Assert.Equal(48, Marshal.SizeOf<VesselBounds>());
            AssertOffset<VesselBounds>(nameof(VesselBounds.MinFrd), 0);
            AssertOffset<VesselBounds>(nameof(VesselBounds.MaxFrd), 24);
        }

        [Fact]
        public void GuiEvent_LayoutMatchesAbi()
        {
            Assert.Equal((int)GuiEvent.ExpectedSize, Marshal.SizeOf<GuiEvent>());
            Assert.Equal(24, Marshal.SizeOf<GuiEvent>());
            AssertOffset<GuiEvent>(nameof(GuiEvent.WidgetH), 0);
            AssertOffset<GuiEvent>(nameof(GuiEvent.ValueF64), 8);
            AssertOffset<GuiEvent>(nameof(GuiEvent.EventType), 16);
            AssertOffset<GuiEvent>(nameof(GuiEvent.TextLen), 20);
        }

        [Fact]
        public void KwasmHostCallbacks_LayoutMatchesAbi()
        {
            Assert.Equal(8, System.IntPtr.Size);
            Assert.Equal((int)KwasmHostCallbacks.ExpectedSize, Marshal.SizeOf<KwasmHostCallbacks>());
            Assert.Equal(16, Marshal.SizeOf<KwasmHostCallbacks>());
            AssertOffset<KwasmHostCallbacks>(nameof(KwasmHostCallbacks.StructSize), 0);
            AssertOffset<KwasmHostCallbacks>(nameof(KwasmHostCallbacks.Pad0), 4);
            AssertOffset<KwasmHostCallbacks>(nameof(KwasmHostCallbacks.Dispatch), 8);
        }
    }
}
