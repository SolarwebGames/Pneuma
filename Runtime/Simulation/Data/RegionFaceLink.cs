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
		public float RegulatorKpa = -1f;
		public float MaxPressureDeltaKpa = float.MaxValue;

		public float WindExposureX = 0f;
		public float WindExposureZ = 0f;

		public bool IsSpecializedLink =>
				MinCollisionDiameter > 0f ||
				MaxCollisionDiameter < float.MaxValue ||
				FlowDirection != 0 ||
				ActivePumpRate != 0f;
	}
}