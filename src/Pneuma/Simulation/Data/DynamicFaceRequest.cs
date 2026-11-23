namespace SolarWeb.Pneuma.Data
{
	/// <summary>
	/// One face for a detached dynamic region, supplied by the host rather than derived from the
	/// static cell-face cache.
	///
	/// <see cref="Simulation.RegionGraphMutator.ProcessSplit"/> builds a normal split's faces by
	/// walking <c>GridLookups.CellFaceOffsets/Counts/Indices</c> for the cell being carved out. A
	/// detached cell (a doorway) has no <c>simIdx</c> and therefore no entry in that cache, so the
	/// host has to describe the coupling itself.
	/// </summary>
	public struct DynamicFaceRequest
	{
		/// <summary>
		/// The region on the far side: a static region, another dynamic region, or
		/// <c>SentinelRegionIndex</c> for an opening onto vacuum/outdoors.
		/// </summary>
		public int NeighborRegion;

		/// <summary>0 = horizontal, 1 = roof, 2 = floor. Matches <c>RegionFaceBuffer.FaceType</c>.</summary>
		public byte FaceType;

		public float Permeability;
		public float ThermalConductivity;

		/// <summary>
		/// Only roof and floor faces see the sky, so this is normally 0 for a horizontal face.
		/// Consumed per-face by the dynamic ComputeFaceRadiativeFlux job.
		/// </summary>
		public float RadiativeConductivity;

		public float SurfaceArea;
	}
}
