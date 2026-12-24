using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Combustion
{
	/// <summary>
	/// Burns the fuel in every burning region with whatever oxidizers it holds, by the recipes
	/// CombustionChemistry derived: each oxidizer takes a share of each fuel's burn in proportion to
	/// the electrons it can accept, the fuel's atoms go to that oxidizer's products, and the heat is
	/// Hess's law (plus what an unstable oxidizer such as O3 or N2O frees as it gives up its atoms).
	/// How fast it burns is the time a flame front needs to cross the region (see FlameSpeed).
	/// Atoms are conserved: oxidizer atoms end in the products, its other atoms leave as their element.
	/// </summary>
	[BurstCompile(OptimizeFor = OptimizeFor.Performance)]
	public struct ProcessRegionCombustion : IJobParallelForDefer
	{
		[ReadOnly] public NativeArray<int> ActiveRegionIndices;
		[NativeDisableParallelForRestriction] public NativeArray<long> uMoles;
		[ReadOnly] public NativeArray<long> TotalUMoles;
		/// <summary>Merged total (residual + overlay cells) used for concentration / fraction
		/// checks so that overlay gas correctly dilutes or concentrates fuel percentages.
		/// Heat-capacity calculations still use the raw TotalUMoles so that the region
		/// temperature change reflects only the region's own thermal mass.</summary>
		[ReadOnly] public NativeArray<long> EffectiveTotalUMoles;
		public NativeArray<float> TemperatureK;
		[ReadOnly] public NativeArray<bool> IsBurning;
		public NativeArray<float> BurnIntensity;
		public NativeArray<float> FlameFrontSpeed;
		[ReadOnly] public NativeArray<float> RegionVolumes;

		[ReadOnly] public NativeArray<float> AutoIgnitionTemperature;
		[ReadOnly] public NativeArray<float> OxidizingPotency;
		[ReadOnly] public NativeArray<float> LowerExplosiveLimit;

		[ReadOnly] public NativeArray<float> BurningVelocity_ms;
		[ReadOnly] public NativeArray<float> FlameReferenceTemperature_K;
		[ReadOnly] public NativeArray<float> FlameActivation_K;
		[ReadOnly] public NativeArray<float> RichLimitEquivalence;
		[ReadOnly] public NativeArray<float> RichLimitLogFactor;

		public int OxidizerSlotCount;
		[ReadOnly] public NativeArray<int> OxidizerSlot;
		[ReadOnly] public NativeArray<float> OxidizerElectronsPerMole;
		[ReadOnly] public NativeArray<int> OxidizerLeftoverGas;
		[ReadOnly] public NativeArray<float> OxidizerLeftoverMoles;
		[ReadOnly] public NativeArray<float> OxidizerHeat_Jmol;
		[ReadOnly] public NativeArray<float> BurnRecipeElectrons;
		[ReadOnly] public NativeArray<float> BurnRecipeHeat_Jmol;
		[ReadOnly] public NativeArray<int> BurnRecipeProductOffsets;
		[ReadOnly] public NativeArray<int> BurnRecipeProductGas;
		[ReadOnly] public NativeArray<float> BurnRecipeProductMoles;

		/// <summary>A burning region's fire goes out once each fuel is below this share of its LEL.</summary>
		public const float BurnoutFractionOfLel = 0.05f;

		[ReadOnly] public NativeArray<float> MixtureMolarCp;
		/// <summary>Per region, heat capacity (J/K) of held liquid and solid, at the gas node's temperature.</summary>
		[ReadOnly] public NativeArray<float> CondensedHeatCapacity;
		[ReadOnly] public NativeArray<float> PressureKpa;

		public int GasCount;
		public int RegionStride;
		public float TimeStep;
		public int SentinelIndex;
		public float MinCombustionPressureKpa;

		public void Execute(int index)
		{
			int rIdx = ActiveRegionIndices[index];
			BurnIntensity[rIdx] = 0;

			if (rIdx == SentinelIndex || !IsBurning[rIdx])
			{
				FlameFrontSpeed[rIdx] = 0f;
				return;
			}

			long effectiveUMol = EffectiveTotalUMoles[rIdx];
			if (effectiveUMol <= 1000) return;

			if (PressureKpa[rIdx] < MinCombustionPressureKpa) return;

			long totalUMol = TotalUMoles[rIdx];
			double invTotal = 1.0 / (double)effectiveUMol;
			int k = OxidizerSlotCount;

			double totalElectrons = 0;
			for (int o = 0; o < GasCount; o++)
				if (OxidizerSlot[o] >= 0)
					totalElectrons += (double)uMoles[o * RegionStride + rIdx] * OxidizerElectronsPerMole[o];
			if (totalElectrons <= 100) return;

			double electronDemand = MeasureFlame(rIdx, invTotal, out float frontSpeed);
			if (electronDemand <= 0) return;

			// The charge ahead of the front keeps its original strength, but this well-stirred region
			// looks weaker as products dilute it, so a fire keeps the fastest front it has had.
			frontSpeed = math.max(frontSpeed, FlameFrontSpeed[rIdx]);
			FlameFrontSpeed[rIdx] = frontSpeed;
			double burnedFraction = FlameSpeed.BurnedFraction(frontSpeed, RegionVolumes[rIdx], TimeStep);

			double totalHeatGenerated_J = 0;
			double totalFuelBurned_uMol = 0;

			for (int f = 0; f < GasCount; f++)
			{
				if (AutoIgnitionTemperature[f] <= 0f || OxidizingPotency[f] > 0.5f) continue;

				long fuelUMol = uMoles[f * RegionStride + rIdx];
				if (fuelUMol <= 0) continue;

				// The flammability limits decide whether a mixture can ignite (DetectIgnition), not
				// whether a burning one goes out. A flame front eats the unburned charge at its original
				// strength; this well-stirred region only looks leaner because its own products dilute
				// the average. Checking the LEL here put a closed-vessel 7.2% CH4 burn out at 5%, a third
				// burned. So a burning region burns every fuel down to a trace (fuels below their own LEL
				// too, which a flame carries along), limited only by oxidizer.
				double fuelPercentage = ((double)fuelUMol * invTotal) * 100.0;
				if (fuelPercentage < (double)LowerExplosiveLimit[f] * BurnoutFractionOfLel) continue;

				double available = AvailableElectrons(f, rIdx);
				if (available <= 0) continue;

				// Fuel the oxidizer cannot reach is not part of the charge the front burns.
				double maxBurn_uMol = (double)fuelUMol * math.min(1.0, available / electronDemand) * burnedFraction;
				double burned_uMol = 0;

				for (int o = 0; o < GasCount; o++)
				{
					int slot = OxidizerSlot[o];
					if (slot < 0) continue;
					int recipe = f * k + slot;
					double electronsPerFuel = BurnRecipeElectrons[recipe];
					if (electronsPerFuel <= 0) continue;

					int oIdx = o * RegionStride + rIdx;
					double electronsPerOx = OxidizerElectronsPerMole[o];
					double have = (double)uMoles[oIdx] * electronsPerOx;
					if (have <= 0) continue;

					double burn = maxBurn_uMol * (have / available);
					double need = burn * electronsPerFuel;
					if (need > have) { burn = have / electronsPerFuel; need = have; }
					if (burn < 1.0) continue;

					double oxUsed = need / electronsPerOx;
					uMoles[oIdx] -= (long)oxUsed;
					int leftover = OxidizerLeftoverGas[o];
					if (leftover >= 0)
						uMoles[leftover * RegionStride + rIdx] += (long)(oxUsed * OxidizerLeftoverMoles[o]);

					for (int i = BurnRecipeProductOffsets[recipe]; i < BurnRecipeProductOffsets[recipe + 1]; i++)
						uMoles[BurnRecipeProductGas[i] * RegionStride + rIdx] += (long)(burn * BurnRecipeProductMoles[i]);

					totalHeatGenerated_J += burn * 1e-6 * BurnRecipeHeat_Jmol[recipe] + oxUsed * 1e-6 * OxidizerHeat_Jmol[o];
					burned_uMol += burn;
				}

				uMoles[f * RegionStride + rIdx] -= (long)burned_uMol;
				totalFuelBurned_uMol += burned_uMol;
			}

			if (totalFuelBurned_uMol > 0)
			{
				if (totalHeatGenerated_J != 0)
				{
					// Cv, not Cp: combustion releases heat into a rigid region, so the gas absorbing it
					// cannot expand. Kept inline rather than calling GetRegionThermalCapacity because
					// that helper adds a vacuum/structural floor, and a fire has no business being
					// damped by the walls it has not reached yet. Cv = Cp - R is exact for every gas
					// in the registry — see GetRegionThermalCapacity.
					// Liquid and solid in the region sit at the gas node's temperature, so they share the heat.
					float airCapacity = math.max(1f, MixtureMolarCp[rIdx] - 8.314f) * (float)(totalUMol * 1e-6)
					                  + (CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[rIdx] : 0f);
					// Along the integrated capacity curve, so a fire's heat is what the region holds
					// afterwards at any temperature (see AtmosphereCalc.SpecificEnergyK).
					if (airCapacity > 1e-6f)
					{
						TemperatureK[rIdx] = ThermalMath.AddEnergy(TemperatureK[rIdx], airCapacity, (float)totalHeatGenerated_J);
					}
				}

				float finalIntensity = (float)(totalFuelBurned_uMol / (double)TimeStep);
				BurnIntensity[rIdx] = finalIntensity;
			}
		}

		/// <summary>Electrons on offer from the oxidizers this fuel can burn in.</summary>
		private double AvailableElectrons(int fuel, int rIdx)
		{
			double available = 0;
			for (int o = 0; o < GasCount; o++)
			{
				int slot = OxidizerSlot[o];
				if (slot < 0 || BurnRecipeElectrons[fuel * OxidizerSlotCount + slot] <= 0f) continue;
				available += (double)uMoles[o * RegionStride + rIdx] * OxidizerElectronsPerMole[o];
			}
			return available;
		}

		/// <summary>
		/// The electrons (µmol) it would take to burn all the fuel here, and the speed of the flame front
		/// this mixture carries: each fuel's own, weighted by the heat it brings.
		/// </summary>
		private double MeasureFlame(int rIdx, double invTotal, out float frontSpeed)
		{
			frontSpeed = 0f;
			double demand = 0, reachable = 0, heat = 0;
			for (int f = 0; f < GasCount; f++)
			{
				if (!FuelDemand(f, rIdx, invTotal, out double fuelDemand, out double fuelHeat, out double available)) continue;
				demand += fuelDemand;
				heat += fuelHeat;
				reachable = math.max(reachable, available);
			}
			if (demand <= 0 || heat <= 0) return 0;

			double equivalence = demand / reachable;
			float flameK = FlameSpeed.FlameTemperatureK(MixtureMolarCp[rIdx],
				(float)(heat * math.min(1.0, 1.0 / equivalence) * invTotal));

			double velocity = 0;
			for (int f = 0; f < GasCount; f++)
			{
				if (!FuelDemand(f, rIdx, invTotal, out _, out double fuelHeat, out _)) continue;
				velocity += fuelHeat / heat * FlameSpeed.BurningVelocity(BurningVelocity_ms[f], FlameReferenceTemperature_K[f],
					FlameActivation_K[f], RichLimitEquivalence[f], RichLimitLogFactor[f], flameK, (float)equivalence);
			}
			frontSpeed = FlameSpeed.FrontSpeed((float)velocity, flameK);
			return demand;
		}

		/// <summary>Electrons and heat (µmol, µJ) of burning all of one fuel in the region's mix of oxidizers.</summary>
		private bool FuelDemand(int f, int rIdx, double invTotal, out double demand, out double heat, out double available)
		{
			demand = heat = available = 0;
			if (AutoIgnitionTemperature[f] <= 0f || OxidizingPotency[f] > 0.5f) return false;
			double fuel = uMoles[f * RegionStride + rIdx];
			if (fuel <= 0 || fuel * invTotal * 100.0 < (double)LowerExplosiveLimit[f] * BurnoutFractionOfLel) return false;
			available = AvailableElectrons(f, rIdx);
			if (available <= 0) return false;

			for (int o = 0; o < GasCount; o++)
			{
				int slot = OxidizerSlot[o];
				if (slot < 0) continue;
				int recipe = f * OxidizerSlotCount + slot;
				double electronsPerFuel = BurnRecipeElectrons[recipe];
				if (electronsPerFuel <= 0) continue;
				double burn = fuel * uMoles[o * RegionStride + rIdx] * OxidizerElectronsPerMole[o] / available;
				double need = burn * electronsPerFuel;
				demand += need;
				heat += burn * BurnRecipeHeat_Jmol[recipe] + need / OxidizerElectronsPerMole[o] * OxidizerHeat_Jmol[o];
			}
			return demand > 0;
		}
	}
}
