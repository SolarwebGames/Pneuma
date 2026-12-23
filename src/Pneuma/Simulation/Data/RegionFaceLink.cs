namespace SolarWeb.Pneuma.Data
{
	public class RegionFaceLink
	{
		/// <summary>
		/// FaceType of a vessel wall — a pipe run, tank or radiator — facing the air around it. RegionA
		/// must be the vessel and RegionB the space it sits in: the vessel's shell carries the face on
		/// one side and that space's GAS carries it on the other, because a pipe in a room trades heat
		/// with the room's air rather than its walls. TotalConductance is then a surface film in W/K at
		/// one standard atmosphere. Mirrored by ThermalMath.VesselFaceType, which cannot reference this.
		/// </summary>
		public const byte VesselFaceType = 3;

		/// <summary>
		/// FaceType of a spacecraft radiator panel wall facing the space around it. Behaves like
		/// <see cref="VesselFaceType"/>, except that when facing the sentinel it radiates to the
		/// shadowed orbital sky (<c>RadiatorSkyTemperatureK</c>) rather than the sunlit hull sink.
		/// Mirrored by ThermalMath.RadiatorFaceType.
		/// </summary>
		public const byte RadiatorFaceType = 4;

		/// <summary>True for vessel-wall face types (pipes, tanks, and radiator panels).</summary>
		public static bool IsVesselFace(byte faceType) => faceType == VesselFaceType || faceType == RadiatorFaceType;

		public int RegionA;
		public int RegionB;
		public byte FaceType;
		public float TotalPermeability;
		public float TotalConductance;
		public float TotalRadiativeConductance;
		public float TotalSurfaceArea;

		public float MinCollisionDiameter = 0f;
		public float MaxCollisionDiameter = float.MaxValue;

		public Unity.Mathematics.int3 Direction;
		public sbyte FlowDirection = 0;
		public float ActivePumpRate = 0f;
		/// <summary>
		/// Maximum pressure differential (kPa) the pump can overcome. At this back-pressure the
		/// effective pump rate reaches zero via linear falloff. 0 = unlimited.
		/// </summary>
		public float MaxPumpPressureKpa = 0f;
		/// <summary>
		/// Maximum electrical/shaft power (W) the pump can inject as compression heating (First Law
		/// of Thermodynamics). 0 = uncapped (ideal isothermal compression work).
		/// </summary>
		public float MaxPumpPowerW = 0f;
		public float RegulatorKpa = -1f;
		/// <summary>
		/// How <see cref="RegulatorKpa"/> is applied: <see cref="RegulatorModes.CapDestination"/> (the
		/// default) stops flow once the receiving side reaches it; <see cref="RegulatorModes.HoldSource"/>
		/// (a relief / back-pressure valve) only lets flow while the sending side is above it, and only
		/// enough to bring it down to it.
		/// </summary>
		public byte RegulatorMode = RegulatorModes.CapDestination;

		/// <summary>
		/// How far down its vessel this face's port sits on the RegionA side: 0 at the top (the
		/// default), 1 at the bottom. Only matters where RegionA holds a settled pool
		/// (RegionPhysicsBuffer.RetainsLiquidPool): a port under the liquid surface passes liquid and
		/// no gas, one above it passes gas. Stored as depth rather than height so that a face that
		/// never sets it draws from the gas space, which is how every vessel behaved before ports had
		/// a position.
		/// </summary>
		public float PortDepthA = 0f;
		/// <summary>As <see cref="PortDepthA"/>, for the RegionB side.</summary>
		public float PortDepthB = 0f;
		public float MaxPressureDeltaKpa = float.MaxValue;

		/// <summary>
		/// World cell this face opens at when one side is the outdoors and the face has no wall links
		/// to walk (an outdoor pipe vent); -1 otherwise. Gas leaving through it appears there.
		/// </summary>
		public int OutdoorWorldIndex = -1;

		public float WindExposureX = 0f;
		public float WindExposureZ = 0f;

		public bool IsSpecializedLink =>
				MinCollisionDiameter > 0f ||
				MaxCollisionDiameter < float.MaxValue ||
				FlowDirection != 0 ||
				ActivePumpRate != 0f;
	}
}