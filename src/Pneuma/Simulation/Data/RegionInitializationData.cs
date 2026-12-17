using System.Collections.Generic;

namespace SolarWeb.Pneuma.Data
{
	public struct RegionInitializationData
	{
		public int SimIndex;
		public int RoomID;
		public float TemperatureK;
		public float EnclosingTemperatureK;
		public float InternalMassTemperatureK;
		public float MaxPressureKpa;
		public List<int> RegionCells;

		/// <summary>
		/// True for a region made of map cells (a room, the limbo region): its liquid and solid sit on
		/// the floor as puddles and ice and do not ride the air between regions. False for virtual
		/// regions such as pipe networks and vessels. See RegionPhysicsBuffer.SettledCondensate.
		/// </summary>
		public bool SettledCondensate;

		/// <summary>
		/// True for a region that floods: liquid deeper than a puddle flows between it and other
		/// floodable regions (and a submerged sentinel). See RegionPhysicsBuffer.Floodable.
		/// </summary>
		public bool Floodable;
	}
}