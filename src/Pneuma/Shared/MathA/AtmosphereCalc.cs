using SolarWeb.Pneuma.Constants;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.MathA
{
	public static class AtmosphereCalc
	{
		public static double IdealGasLaw(double pressurePa, double cellVolume, double temperature)
		{
			return (pressurePa * cellVolume) / (AtmosphereConstants.R * temperature);
		}

		/// <summary>
		/// Calculates a multiplier for heat capacity that increases as temperature rises.
		/// This models the increased energy required to excite high-energy states at extreme temperatures.
		/// At 100°C (373.15K) and below, it is 1.0. At 50,000°C, it is approximately 50.0.
		/// </summary>
		public static float GetTemperatureCapacityFactor(float tempK)
		{
			if (tempK <= CapacityFactorOnsetK) return 1.0f;
			return 1.0f + (tempK - CapacityFactorOnsetK) / CapacityFactorScaleK;
		}

		/// <summary>Temperature (K) above which <see cref="GetTemperatureCapacityFactor"/> starts to rise: 100 °C.</summary>
		public const float CapacityFactorOnsetK = 373.15f;

		/// <summary>Kelvin over which the capacity factor gains one whole unit.</summary>
		public const float CapacityFactorScaleK = 1000f;

		/// <summary>
		/// Energy content per joule-per-kelvin of base capacity, in kelvin-equivalents: the integral of
		/// <see cref="GetTemperatureCapacityFactor"/> from 0 K to <paramref name="tempK"/>. A node of base
		/// capacity C holds C * SpecificEnergyK(T) joules.
		///
		/// Heat must be added and removed along this curve, not as joules / (C * factor(T)) at whatever
		/// temperature the node happens to be at. With the capacity growing with temperature, that
		/// explicit form is not a state function: a lump dropped into a few moles of air at factor 1
		/// lifts it tens of thousands of kelvin, and the films then drain it at ~100x the capacity, so
		/// the walls receive ~100x the energy the air gave up. A heater in its own 0.01 m³ cell ran a
		/// room past 800 °C that way.
		///
		/// Identical to the temperature itself up to <see cref="CapacityFactorOnsetK"/>, so everything
		/// at ordinary temperatures behaves bit-for-bit as before.
		/// </summary>
		public static float SpecificEnergyK(float tempK)
		{
			if (tempK <= CapacityFactorOnsetK) return tempK;
			float x = tempK - CapacityFactorOnsetK;
			return tempK + x * x / (2f * CapacityFactorScaleK);
		}

		/// <summary>Inverse of <see cref="SpecificEnergyK"/>: the temperature (K) holding that energy content.</summary>
		public static float TemperatureFromSpecificEnergyK(float specificEnergyK)
		{
			if (specificEnergyK <= CapacityFactorOnsetK) return specificEnergyK;
			// x + x^2/(2k) = d  =>  x = 2d / (1 + sqrt(1 + 2d/k)), the cancellation-free root.
			float d = specificEnergyK - CapacityFactorOnsetK;
			return CapacityFactorOnsetK + 2f * d / (1f + math.sqrt(1f + 2f * d / CapacityFactorScaleK));
		}

		/// <summary><see cref="SpecificEnergyK"/> minus the temperature: the energy the capacity factor adds, zero below the onset.</summary>
		public static float ExcessSpecificEnergyK(float tempK)
		{
			if (tempK <= CapacityFactorOnsetK) return 0f;
			float x = tempK - CapacityFactorOnsetK;
			return x * x / (2f * CapacityFactorScaleK);
		}
	}
}
