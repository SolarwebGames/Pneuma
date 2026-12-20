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

		[ReadOnly] public NativeArray<float> AutoIgnitionTemperature;
		[ReadOnly] public NativeArray<float> OxidizingPotency;
		[ReadOnly] public NativeArray<float> LowerExplosiveLimit;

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

		/// <summary>Share of each fuel a burning region burns per second.</summary>
		public const float BurnFractionPerSecond = 0.10f;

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

			if (rIdx == SentinelIndex || !IsBurning[rIdx]) return;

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

				// Electrons on offer from the oxidizers this fuel can burn in.
				double available = 0;
				for (int o = 0; o < GasCount; o++)
				{
					int slot = OxidizerSlot[o];
					if (slot < 0 || BurnRecipeElectrons[f * k + slot] <= 0f) continue;
					available += (double)uMoles[o * RegionStride + rIdx] * OxidizerElectronsPerMole[o];
				}
				if (available <= 0) continue;

				double maxBurn_uMol = (double)fuelUMol * BurnFractionPerSecond * (double)TimeStep;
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
	}
}
