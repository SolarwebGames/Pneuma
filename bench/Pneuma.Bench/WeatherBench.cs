using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Bench
{
  /// <summary>
  /// <c>--weather [steps]</c>: times <see cref="PlanetaryWeatherSimulation.Step"/> at the game's cadence
  /// (250 ticks = 250/60 s per step) on a seeded, Ketha-like 30-gas planet, and prints an FNV-1a hash of
  /// the exported grid state plus the system list. The hash must not change for an exact optimization.
  /// </summary>
  internal static class WeatherBench
  {
    private const double Dt = 250 / 60.0;

    private static readonly string[] Formulas =
    {
      "N2", "O2", "H2O", "CO2", "O2S", "Cl2", "CH4", "Ar", "NH3", "H2S", "CO", "H2", "He", "Ne", "N2O",
      "NO2", "O3", "HCl", "HF", "SO3", "C2H6", "C2H2", "HCN", "Kr", "Xe", "CS2", "OCS", "PH3", "SiH4", "N2H4",
    };

    public static void Run(int steps)
    {
      if (int.TryParse(Environment.GetEnvironmentVariable("PNEUMA_WEATHER_THREADS"), out int threads)) PlanetaryAtmosphereGrid.MaxParallelism = threads;
      var planet = new PlanetaryAtmosphere(new ExternalEnvironment
      {
        Name = "Bench",
        TemperatureK = 250f,
        TotalPressureKpa = 60f,
        GasProportions = new List<ExternalEnvironment.GasProportion>
        {
          new("N2") { Proportion = 0.80f }, new("CO2") { Proportion = 0.15f }, new("H2O") { Proportion = 0.05f },
        },
      }, 1.3e8);
      planet.SetComposition(new Dictionary<string, double>
      {
        ["N2"] = 0.70, ["CO2"] = 0.17, ["H2O"] = 0.03, ["O2S"] = 0.03, ["Cl2"] = 0.01, ["CH4"] = 0.03, ["Ar"] = 0.02, ["NH3"] = 0.01,
      }, 60f);

      var sim = new PlanetaryWeatherSimulation(0xBEEF);
      sim.Grid.TrackGases(Formulas);
      sim.SetSolarClock(0);

      // Spin up (also JIT tier-up) without timing, then measure.
      for (int i = 0; i < 60; i++) sim.Step(planet, Dt);
      var times = new List<double>(steps);
      for (int i = 0; i < steps; i++)
      {
        long t0 = Stopwatch.GetTimestamp();
        sim.Step(planet, Dt);
        times.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
      }
      times.Sort();
      Console.WriteLine($"Weather step ({PlanetaryAtmosphereGrid.LatCount}x{PlanetaryAtmosphereGrid.LonCount}, {Formulas.Length} gases, {sim.Systems.Count} systems): " +
                        $"mean={times.Average():F3} ms  p50={times[times.Count / 2]:F3}  max={times[^1]:F3}");
      var lf = typeof(PlanetaryAtmosphereGrid).GetField("liveGasCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
      Console.WriteLine($"cores={Environment.ProcessorCount} liveGasFields={lf?.GetValue(sim.Grid)}");
      Console.WriteLine($"State hash: {Hash(sim):X16}");
      Console.WriteLine($"Derived hash (deposits, precipitation, cloud flow): {DerivedHash(sim):X16}");
    }

    private static ulong DerivedHash(PlanetaryWeatherSimulation sim)
    {
      ulong h = 1469598103934665603UL;
      void Mix(ReadOnlySpan<float> a) { foreach (byte b in System.Runtime.InteropServices.MemoryMarshal.AsBytes(a)) { h ^= b; h *= 1099511628211UL; } }
      var deposits = sim.ExportState().Deposits;
      foreach (double mol in deposits.Moles) { h ^= (ulong)BitConverter.DoubleToInt64Bits(mol); h *= 1099511628211UL; }
      Mix(sim.Grid.PrecipitationRate); Mix(sim.CloudFlow.OriginA); Mix(sim.CloudFlow.OriginB);
      return h;
    }

    private static ulong Hash(PlanetaryWeatherSimulation sim)
    {
      ulong h = 1469598103934665603UL;
      void Mix(ReadOnlySpan<byte> bytes) { foreach (byte b in bytes) { h ^= b; h *= 1099511628211UL; } }
      void MixF(float[] a) => Mix(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()));
      var st = sim.Grid.ExportState();
      MixF(st.TempAnomalyC); MixF(st.CloudDensity); MixF(st.Moisture); MixF(st.ConvectiveCloud); MixF(st.GasAnomalies);
      foreach (var s in sim.Systems)
        MixF(new[] { s.LatitudeRad, s.LongitudeRad, s.Intensity });
      return h;
    }
  }
}
