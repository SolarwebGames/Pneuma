using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Xml.Serialization;
using Unity.Collections;

namespace SolarWeb.Pneuma.Data
{
	public class ExternalEnvironment : IDisposable
	{
		public struct GasProportion
		{
			public int GasId;
			public string? Formula;
			public float Proportion;

			public GasProportion(string? formula = null)
			{
				GasId = -1;
				Formula = formula;
				Proportion = 0;
			}

			public GasProportion(int gasId = -1)
			{
				GasId = gasId;
				Formula = null;
				Proportion = 0;
			}
		}

		public string Name = string.Empty;
		public float TemperatureK;
		public float TotalPressureKpa;
		public List<GasProportion> GasProportions = new();

		[IgnoreDataMember, XmlIgnore]
		public NativeArray<float> GasProportionsById;
		[IgnoreDataMember, XmlIgnore]
		public NativeArray<long> uMolesInOneCell;
		public long TotalUMolesInOneCell;
		public uint MoleculeMask;

		/// <summary>
		/// Depth (m) of the map's floor below the surface of a liquid body covering the whole map.
		/// 0 for an ordinary map under open air. When positive (and <see cref="LiquidProportions"/> is
		/// set) the outdoors is liquid: the sentinel region passes liquid rather than gas into the map,
		/// and <see cref="TotalPressureKpa"/> is the pressure at the liquid's surface.
		/// </summary>
		public float LiquidDepthM;

		/// <summary>
		/// Mole fractions of the liquid covering a submerged map, dissolved gases included (water 0.99998,
		/// O2 0.000005, ...). Ignored unless <see cref="LiquidDepthM"/> is positive.
		/// </summary>
		public List<GasProportion> LiquidProportions = new();

		/// <summary>Per gas, µmol of the covering liquid in one full cell. All zero when not submerged.</summary>
		[IgnoreDataMember, XmlIgnore]
		public NativeArray<long> LiquidUMolesInOneCell;

		/// <summary>Density (kg/m^3) of the covering liquid, from its composition. Set by Bake.</summary>
		[IgnoreDataMember, XmlIgnore]
		public float LiquidDensityKgM3;

		/// <summary>True when this environment declares a covering liquid (before or without baking).</summary>
		public bool HasLiquidBody => LiquidDepthM > 0f && LiquidProportions != null && LiquidProportions.Count > 0;

		/// <summary>True once baked with a covering liquid: the outdoors is a liquid body.</summary>
		[IgnoreDataMember, XmlIgnore]
		public bool IsSubmerged;

		private const float CellVolume = 2.5f; // 1 * 1 * 2.5 meters

		/// <summary>
		/// Pressure (kPa) the sentinel's gas is held at. Under open air, the ambient pressure. On a
		/// submerged map, the pressure in the liquid at the height of a cell's ceiling: the surface
		/// pressure plus the head of the liquid above it. Gas in a room escapes to a submerged outdoors
		/// only above this pressure, as bubbles out of the top of an opening.
		/// </summary>
		public float SentinelGasPressureKpa => IsSubmerged
			? TotalPressureKpa + SolarWeb.Pneuma.MathA.LiquidMath.HeadKpa(LiquidDensityKgM3,
				Math.Max(0f, LiquidDepthM - SolarWeb.Pneuma.MathA.LiquidMath.CellHeightM))
			: TotalPressureKpa;

		/// <summary>Pressure (kPa) at the map's floor: the surface pressure plus the full head of the liquid.</summary>
		public float FloorPressureKpa => IsSubmerged
			? TotalPressureKpa + SolarWeb.Pneuma.MathA.LiquidMath.HeadKpa(LiquidDensityKgM3, LiquidDepthM)
			: TotalPressureKpa;

		public void Bake(GasRegistry gasRegistry, Allocator allocator = Allocator.Persistent)
		{
			if (TotalPressureKpa == 0 || TemperatureK == 0)
			{
				throw new Exception($"Total pressure and temperature must be above 0.");
			}


			if (GasProportionsById.IsCreated) GasProportionsById.Dispose();
			if (uMolesInOneCell.IsCreated) uMolesInOneCell.Dispose();
			MoleculeMask = 0;

			int totalGasCount = gasRegistry.GasCount;

			// The covering liquid first: the sentinel's gas pressure depends on its density.
			BakeLiquid(gasRegistry, allocator);

			GasProportionsById = new NativeArray<float>(totalGasCount, allocator);
			uMolesInOneCell = new NativeArray<long>(totalGasCount, allocator);

			for (int i = 0; i < GasProportions.Count; i++)
			{
				var gasProportion = GasProportions[i];
				if (!string.IsNullOrEmpty(gasProportion.Formula))
				{
					gasProportion.GasId = gasRegistry.GetGasFromFormula(gasProportion.Formula!).Id;
					GasProportions[i] = gasProportion;
				}
			}

			for (int i = 0; i < totalGasCount; i++)
			{
				uMolesInOneCell[i] = 0;
			}

			for (int g = 0; g < gasRegistry.GasCount; g++)
			{
				var proportionIndex = GasProportions.FindIndex(x => x.GasId == g);
				if (proportionIndex > -1)
				{
					var proportion = GasProportions[proportionIndex];
					GasProportionsById[g] = proportion.Proportion;
				}
			}

			long totalMicromoles = 0;
			double pressurePa = SentinelGasPressureKpa * 1000.0;
			if (TotalPressureKpa > 0 && TemperatureK > 0)
			{
				double moles = MathA.AtmosphereCalc.IdealGasLaw(pressurePa, CellVolume, TemperatureK);
				totalMicromoles += (long)(moles * 1_000_000.0);
			}

			TotalUMolesInOneCell = totalMicromoles;

			for (int i = 0; i < GasProportionsById.Length; i++)
			{
				uMolesInOneCell[i] = (long)(totalMicromoles * GasProportionsById[i]);
				if (uMolesInOneCell[i] > 0)
				{
					MoleculeMask |= (uint)(1 << i);
				}
			}
		}

		private void BakeLiquid(GasRegistry gasRegistry, Allocator allocator)
		{
			if (LiquidUMolesInOneCell.IsCreated) LiquidUMolesInOneCell.Dispose();
			int gasCount = gasRegistry.GasCount;
			LiquidUMolesInOneCell = new NativeArray<long>(gasCount, allocator);
			IsSubmerged = false;
			LiquidDensityKgM3 = SolarWeb.Pneuma.MathA.LiquidMath.DefaultLiquidDensityKgM3;
			if (LiquidDepthM <= 0f || LiquidProportions == null || LiquidProportions.Count == 0) return;

			var fractions = new float[gasCount];
			float fractionSum = 0f;
			for (int i = 0; i < LiquidProportions.Count; i++)
			{
				var p = LiquidProportions[i];
				int id = p.GasId;
				if (!string.IsNullOrEmpty(p.Formula)) id = gasRegistry.GetGasFromFormula(p.Formula!).Id;
				if (id < 0 || id >= gasCount || p.Proportion <= 0f) continue;
				fractions[id] += p.Proportion;
				fractionSum += p.Proportion;
			}
			if (fractionSum <= 0f) return;

			// Molar volume and mass of the mixture: moles in a cell follow from its volume.
			double molarVolume = 0, molarMassKg = 0;
			for (int g = 0; g < gasCount; g++)
			{
				if (fractions[g] <= 0f) continue;
				double x = fractions[g] / fractionSum;
				float mm = gasRegistry.AllGases[g].Properties.MolarMass;
				molarVolume += x * SolarWeb.Pneuma.MathA.LiquidMath.LiquidMolarVolume(
					gasRegistry.AllGases[g].Properties.LiquidMolarVolume_m3, mm);
				molarMassKg += x * mm * 1e-3;
			}
			if (molarVolume <= 0) return;

			double molesPerCell = CellVolume / molarVolume;
			for (int g = 0; g < gasCount; g++)
				LiquidUMolesInOneCell[g] = (long)(molesPerCell * (fractions[g] / fractionSum) * 1_000_000.0);

			LiquidDensityKgM3 = (float)(molarMassKg / molarVolume);
			IsSubmerged = true;
		}

		public static void CopyToGrid(ExternalEnvironment environment, AtmosphereGrid grid, GasRegistry gasRegistry)
		{
			float initialMassCapacity = 0;
			for (int g = 0; g < grid.GasCount; g++)
			{
				long molesUMol = environment.uMolesInOneCell[g];
				var gas = gasRegistry.AllGases[g];
				initialMassCapacity += (molesUMol / 1000000f) * gas.Properties.MolarMass;

				var regionIndex = grid.GetRegionUMoleIndex(g, grid.SentinelRegionIndex);
				grid.RegionGasComposition.uMoles[regionIndex] = molesUMol;
			}

			float averageMolarMass = initialMassCapacity / (environment.TotalUMolesInOneCell / 1000000f);

			grid.RegionPhysicsBuffer.TemperatureK[grid.SentinelRegionIndex]    = environment.TemperatureK;
			grid.RegionPhysicsBuffer.EnclosingTemperatureK[grid.SentinelRegionIndex] = environment.TemperatureK;
			grid.RegionPhysicsBuffer.InternalMassTemperatureK[grid.SentinelRegionIndex] = environment.TemperatureK;
			grid.RegionPhysicsBuffer.PreviousTemperatureK[grid.SentinelRegionIndex] = environment.TemperatureK;
			grid.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[grid.SentinelRegionIndex] = environment.TemperatureK;
			grid.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[grid.SentinelRegionIndex] = environment.TemperatureK;
			grid.RegionPhysicsBuffer.RegionVolumes[grid.SentinelRegionIndex]   = CellVolume;
			grid.RegionGasComposition.PressureKpa[grid.SentinelRegionIndex]    = environment.SentinelGasPressureKpa;
			grid.RegionGasComposition.TotalUMoles[grid.SentinelRegionIndex]    = environment.TotalUMolesInOneCell;
			grid.RegionPhysicsBuffer.AverageMolarMass[grid.SentinelRegionIndex] = averageMolarMass;
		}

		public static ExternalEnvironment Lerp(ExternalEnvironment a, ExternalEnvironment b, float t)
		{
			t = Math.Max(0, Math.Min(1, t));
			var result = new ExternalEnvironment
			{
				Name = t < 0.5f ? a.Name : b.Name,
				TemperatureK = a.TemperatureK + (b.TemperatureK - a.TemperatureK) * t,
				TotalPressureKpa = a.TotalPressureKpa + (b.TotalPressureKpa - a.TotalPressureKpa) * t,
				GasProportions = new List<GasProportion>()
			};
			// A weather or condition overlay has no sea of its own: blending it in must not drain the
			// baseline's. The liquid body blends only between two environments that both have one.
			bool aWet = a.HasLiquidBody, bWet = b.HasLiquidBody;
			if (aWet && bWet)
			{
				result.LiquidDepthM = a.LiquidDepthM + (b.LiquidDepthM - a.LiquidDepthM) * t;
				result.LiquidProportions = MergeProportions(
					new[] { a.LiquidProportions, b.LiquidProportions }, new[] { 1f - t, t });
			}
			else if (aWet || bWet)
			{
				var wet = aWet ? a : b;
				result.LiquidDepthM = wet.LiquidDepthM;
				result.LiquidProportions = new List<GasProportion>(wet.LiquidProportions);
			}

			var merged = new Dictionary<string, float>();

			if (a.GasProportions != null)
			{
				foreach (var gp in a.GasProportions)
				{
					if (!string.IsNullOrEmpty(gp.Formula))
						merged[gp.Formula!] = gp.Proportion * (1f - t);
				}
			}

			if (b.GasProportions != null)
			{
				foreach (var gp in b.GasProportions)
				{
					if (string.IsNullOrEmpty(gp.Formula)) continue;
					if (merged.ContainsKey(gp.Formula!))
						merged[gp.Formula!] += gp.Proportion * t;
					else
						merged[gp.Formula!] = gp.Proportion * t;
				}
			}

			foreach (var kvp in merged)
			{
				if (kvp.Value > 0f)
				{
					result.GasProportions.Add(new GasProportion(kvp.Key) { Proportion = kvp.Value });
				}
			}

			return result;
		}

		/// <summary>
		/// Returns a new environment whose temperature, pressure, and gas proportions
		/// are the arithmetic mean of all supplied environments. Useful for blending
		/// multiple simultaneous atmospheric incidents into a single ambient target.
		/// Gas proportions are averaged per-formula; since each input environment's
		/// proportions sum to 1, the result's proportions also sum to 1.
		/// </summary>
		public static ExternalEnvironment Average(IEnumerable<ExternalEnvironment> environments)
		{
			float tempK       = 0f;
			float pressureKpa = 0f;
			float depthM      = 0f;
			var   liquids     = new List<List<GasProportion>>();
			int   count       = 0;
			var   proportions = new Dictionary<string, float>();
			var   names       = new List<string>();

			foreach (var env in environments)
			{
				tempK       += env.TemperatureK;
				pressureKpa += env.TotalPressureKpa;
				if (env.HasLiquidBody)
				{
					depthM += env.LiquidDepthM;
					liquids.Add(env.LiquidProportions);
				}
				count++;

				if (!string.IsNullOrEmpty(env.Name)) names.Add(env.Name);

				if (env.GasProportions == null) continue;
				foreach (var gp in env.GasProportions)
				{
					if (string.IsNullOrEmpty(gp.Formula)) continue;
					proportions.TryGetValue(gp.Formula!, out float existing);
					proportions[gp.Formula!] = existing + gp.Proportion;
				}
			}

			if (count == 0) throw new ArgumentException("Cannot average an empty collection of environments.");

			float inv = 1f / count;
			var result = new ExternalEnvironment
			{
				Name             = string.Join("+", names),
				TemperatureK     = tempK       * inv,
				TotalPressureKpa = pressureKpa * inv,
				GasProportions   = new List<GasProportion>(),
			};
			// As in Lerp, only the environments with a liquid body define it.
			if (liquids.Count > 0)
			{
				float wetInv = 1f / liquids.Count;
				var weights = new float[liquids.Count];
				for (int i = 0; i < weights.Length; i++) weights[i] = wetInv;
				result.LiquidDepthM = depthM * wetInv;
				result.LiquidProportions = MergeProportions(liquids, weights);
			}

			foreach (var kvp in proportions)
			{
				float avg = kvp.Value * inv;
				if (avg > 0f)
					result.GasProportions.Add(new GasProportion(kvp.Key) { Proportion = avg });
			}

			return result;
		}

		/// <summary>Weighted sum of proportion lists by formula. Lists may be null.</summary>
		private static List<GasProportion> MergeProportions(IList<List<GasProportion>> lists, IList<float> weights)
		{
			var merged = new Dictionary<string, float>();
			for (int i = 0; i < lists.Count; i++)
			{
				var list = lists[i];
				if (list == null) continue;
				foreach (var gp in list)
				{
					if (string.IsNullOrEmpty(gp.Formula)) continue;
					merged.TryGetValue(gp.Formula!, out float existing);
					merged[gp.Formula!] = existing + gp.Proportion * weights[i];
				}
			}
			var result = new List<GasProportion>();
			foreach (var kvp in merged)
				if (kvp.Value > 0f) result.Add(new GasProportion(kvp.Key) { Proportion = kvp.Value });
			return result;
		}

		public void Dispose()
		{
			if (GasProportionsById.IsCreated) GasProportionsById.Dispose();
			if (uMolesInOneCell.IsCreated) uMolesInOneCell.Dispose();
			if (LiquidUMolesInOneCell.IsCreated) LiquidUMolesInOneCell.Dispose();
		}
	}
}