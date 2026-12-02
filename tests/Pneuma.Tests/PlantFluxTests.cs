using System;
using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Constants;
using SolarWeb.Pneuma.Jobs.Plants;
using Unity.Collections;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// What plants take from and give to their regions: one tick of EvaluatePlantAtmosphere →
  /// LimitPlantFlux → AccumulatePlantFlux → ApplyPlantFlux, run directly on hand-built buffers.
  ///
  /// Regions: a room the leaves sit in, two nutrient lines, and the sentinel (the open outdoors).
  /// </summary>
  [TestFixture]
  public class PlantFluxTests
  {
    private const int CO2 = 0, H2O = 1, KCl = 2, N2 = 3, O2 = 4;
    private const int GasCount = 5;
    private const int Room = 0, Line = 1, Line2 = 2, Sentinel = 3, Stride = 4;
    private const int Slots = 4;
    private const int ProfileCount = 4;
    private const float Dt = 4f / 60f;
    private const float Rate = 4300f;
    private const float Respiration = 0.15f;

    private const int Fertilized = 0; // CO2 + H2O(root) + optional KCl(root, +25%) -> O2
    private const int Rice = 1;       // CO2 + 2 H2O(root) + 0.5 N2(root) -> O2
    private const int Fungus = 2;     // O2 -> CO2, respiration reinforcing
    private const int Transpiring = 3; // CO2 + 6 H2O(root) -> O2 + 5 H2O (transpired vapor)

    [Test]
    public void Transpiration_LiftsLineWaterIntoTheRoomAsVapor()
    {
      using var f = new Fixture();
      f.Air(Room, co2: 1_000_000);
      f.Solution(Line, kClMolPerKg: 0);
      f.Group(Transpiring, Room, Line, growth: 4f, biomass: 0f);

      var before = f.Copy();
      float scale = f.Run()[0];

      Assert.Greater(scale, 0f, "Precondition: photosynthesising");
      Assert.AreEqual(-Math.Round(scale * 6f), f.LiquidDelta(before, H2O, Line), 2, "Roots draw fixation plus transpiration water");
      Assert.AreEqual(Math.Round(scale * 5f), f.GasDelta(before, H2O, Room), 2, "Leaves release the transpired water as vapor");
    }

    [Test]
    public void Transpiration_WithMask_LandsAsLiquidOnTheLeafRegion()
    {
      // Live wiring: transpired water reaches the room as liquid, so the phase-transition step
      // evaporates it and charges the latent heat (emitting vapor directly created that heat).
      using var f = new Fixture { TranspireAsLiquid = true };
      f.Air(Room, co2: 1_000_000);
      f.Solution(Line, kClMolPerKg: 0);
      f.Group(Transpiring, Room, Line, growth: 4f, biomass: 0f);

      var before = f.Copy();
      float scale = f.Run()[0];

      Assert.Greater(scale, 0f, "Precondition: photosynthesising");
      Assert.AreEqual(Math.Round(scale * 5f), f.LiquidDelta(before, H2O, Room), 2, "Transpired water lands as liquid on the leaves");
      Assert.AreEqual(0, f.GasDelta(before, H2O, Room), "and enters the air only by evaporating");
      Assert.Greater(f.GasDelta(before, O2, Room), 0, "Non-transpired outputs are still gas");
    }

    [Test]
    public void Transpiration_IsNotReversedByNightRespiration()
    {
      using var f = new Fixture();
      f.Air(Room, co2: 1_000_000);
      f.Gas(Room, H2O, 5_000_000);
      f.Solution(Line, kClMolPerKg: 0);
      f.Group(Transpiring, Room, Line, growth: 0f, biomass: 4f);

      var before = f.Copy();
      f.Run();

      Assert.Less(f.GasDelta(before, O2, Room), 0, "Precondition: respiring");
      Assert.AreEqual(0, f.GasDelta(before, H2O, Room), "Respiring plants must not pull water vapor back out of the room");
      Assert.AreEqual(0, f.LiquidDelta(before, H2O, Line), "nor put water back into the line");
    }

    // ------------------------------------------------------------------------------------

    [Test]
    public void Photosynthesis_TradesCO2ForO2_AndDrinksTheLine()
    {
      using var f = new Fixture();
      f.Air(Room, co2: 1_000_000);
      f.Solution(Line, kClMolPerKg: 0.22);
      var lineGasBefore = f.GasSnapshot(Line);
      f.Group(Fertilized, Room, Line, growth: 4f, biomass: 0f);

      var before = f.Copy();
      float scale = f.Run()[0];

      double expected = 4f * 1.25f * Rate * Dt;
      Assert.AreEqual(expected, scale, expected * 1e-4, "Full fertilizer gives the 25% boost");
      Assert.AreEqual(-Math.Round(scale), f.GasDelta(before, CO2, Room), 1, "CO2 fixed from the room");
      Assert.AreEqual(Math.Round(scale), f.GasDelta(before, O2, Room), 1, "Same O2 back into the room");
      Assert.AreEqual(-Math.Round(scale), f.LiquidDelta(before, H2O, Line), 1, "Water drunk from the line's liquid");
      Assert.AreEqual(-Math.Round(scale * 0.002f), f.LiquidDelta(before, KCl, Line), 1, "Potassium drawn from the solution");
      CollectionAssert.AreEqual(lineGasBefore, f.GasSnapshot(Line), "The line's gas is untouched");
    }

    [Test]
    public void Respiration_RunsBackwardsThroughTheLeavesOnly()
    {
      using var f = new Fixture();
      f.Air(Room, co2: 1_000_000);
      f.Solution(Line, kClMolPerKg: 0.22);
      f.Gas(Line, N2, 20_000_000);
      f.Group(Rice, Room, Line, growth: 0f, biomass: 4f);
      f.Group(Fertilized, Room, Line2, growth: 0f, biomass: 4f);
      var lineGas = f.GasSnapshot(Line);
      var line2Gas = f.GasSnapshot(Line2);

      var before = f.Copy();
      f.Run();

      double night = 2 * Respiration * 4f * Rate * Dt;
      Assert.AreEqual(-night, f.GasDelta(before, O2, Room), 2, "Unlit plants breathe oxygen");
      Assert.AreEqual(night, f.GasDelta(before, CO2, Room), 2, "and breathe out the same CO2");
      CollectionAssert.AreEqual(lineGas, f.GasSnapshot(Line), "Respiration must not emit N2, H2O or KCl into the line");
      CollectionAssert.AreEqual(line2Gas, f.GasSnapshot(Line2), "nor into an empty one");
      Assert.AreEqual(0, f.LiquidDelta(before, H2O, Line), "nor change its liquid");
      Assert.AreEqual(0, f.LiquidDelta(before, KCl, Line));
    }

    [Test]
    public void Overdraw_ProducesNoMoreO2ThanTheCO2ItHad()
    {
      using var f = new Fixture();
      // A small pocket: ~100 Pa of CO2, fully supplied by pressure but tiny in quantity.
      f.Gas(Room, N2, 1_000_000);
      f.Gas(Room, CO2, 1_000);
      f.Pressure(Room, 101.3f);
      f.Solution(Line, kClMolPerKg: 0);
      f.Group(Fertilized, Room, Line, growth: 40f, biomass: 0f);

      var before = f.Copy();
      f.Run();

      Assert.AreEqual(-1_000, f.GasDelta(before, CO2, Room), 2, "All the CO2 is used");
      Assert.AreEqual(1_000, f.GasDelta(before, O2, Room), 2, "and no more O2 made than that");
      Assert.Less(f.Efficiency[0], 0.2f, "The plant cannot grow on CO2 it did not get");
    }

    [Test]
    public void SharedLine_SplitsWhatItHolds()
    {
      using var f = new Fixture();
      f.Air(Room, co2: 10_000_000);
      f.Solution(Line, kClMolPerKg: 0);
      f.Gas(Line, N2, 2_000);
      f.Pressure(Line, 100f); // N2 is all the line's gas: 100 kPa partial, fully supplied by pressure
      f.Group(Rice, Room, Line, growth: 20f, biomass: 0f);
      f.Group(Rice, Room, Line, growth: 20f, biomass: 0f, rootOut: Line2); // a second group on the same line

      var before = f.Copy();
      var scales = f.Run();

      long n2Drawn = -f.GasDelta(before, N2, Line);
      Assert.LessOrEqual(n2Drawn, 2_000, "Two groups cannot draw more N2 than the line holds");
      Assert.Greater(n2Drawn, 1_990);
      Assert.AreEqual(scales[0], scales[1], 1e-3f, "Equal groups split it equally");
      Assert.AreEqual(-f.GasDelta(before, CO2, Room), f.GasDelta(before, O2, Room), 2, "Every O2 still has its CO2");
      Assert.AreEqual(2 * n2Drawn, f.GasDelta(before, O2, Room), 4, "O2 limited to what the N2 allowed (0.5 per turnover)");
    }

    [Test]
    public void OptionalInput_Absent_DoesNotLimit()
    {
      using var f = new Fixture();
      f.Air(Room, co2: 1_000_000);
      f.Solution(Line, kClMolPerKg: 0);
      f.Group(Fertilized, Room, Line, growth: 4f, biomass: 0f);

      var before = f.Copy();
      float scale = f.Run()[0];

      Assert.AreEqual(1f, f.Efficiency[0], 1e-4f);
      Assert.AreEqual(4f * Rate * Dt, scale, 1f, "Missing fertilizer leaves the base rate alone");
      Assert.AreEqual(Math.Round(scale), f.GasDelta(before, O2, Room), 1);
      Assert.AreEqual(0, f.LiquidDelta(before, KCl, Line));
    }

    [Test]
    public void FungusInVacuum_MakesNoCO2FromNothing()
    {
      using var f = new Fixture();
      f.Gas(Room, N2, 1_000_000);
      f.Gas(Room, O2, 100); // far below the fungus's 15 kPa minimum, and tiny
      f.Pressure(Room, 101.3f);
      f.Group(Fungus, Room, PlantRootRegions.Soil, growth: 0f, biomass: 40f);

      var before = f.Copy();
      f.Run();

      Assert.AreEqual(-100, f.GasDelta(before, O2, Room), 1, "It uses what oxygen there is");
      Assert.AreEqual(100, f.GasDelta(before, CO2, Room), 1, "and makes only that much CO2");
    }

    [Test]
    public void OutdoorPlants_TouchNoRegion()
    {
      using var f = new Fixture();
      f.Air(Room, co2: 1_000_000);
      f.Group(Fertilized, Sentinel, PlantRootRegions.Soil, growth: 4f, biomass: 4f);

      var before = f.Copy();
      f.Run();

      for (int g = 0; g < GasCount; g++)
        for (int r = 0; r < Stride; r++)
          Assert.AreEqual(0, f.GasDelta(before, g, r), $"gas {g} region {r}");
    }

    /// <summary>
    /// Gas exchange follows growth's own response to efficiency: fertility scaled by e through
    /// f*s + (1 - s), then the starvation gate. A rice plant at sensitivity 0.4 on hydroponic
    /// fertility 2.8 has Fertile 1.12 and Fixed 0.6 per unit of rate.
    /// </summary>
    [TestCase(1000f, 1f)]   // N2 at 1000 Pa: fully fed
    [TestCase(250f, 0.5f)]  // half fed: 0.5*1.12 + 0.6 = 1.16, not 0.5*1.72
    [TestCase(50f, 0.1f)]   // starving: gate 0.1/0.25 = 0.4
    public void Exchange_FollowsTheGrowthCurve(float n2Pa, float e)
    {
      using var f = new Fixture();
      f.Air(Room, co2: 1_000_000);
      f.Solution(Line, kClMolPerKg: 0);
      // Line gas: N2 at n2Pa in 100 kPa, the rest O2, which this crop's roots ignore.
      f.Gas(Line, N2, (long)(n2Pa * 1000));
      f.Gas(Line, O2, (long)((100_000f - n2Pa) * 1000));
      f.Pressure(Line, 100f);
      f.Group(Rice, Room, Line, growth: 1.72f, biomass: 0f, fertile: 1.12f, fixedPart: 0.6f);

      float scale = f.Run()[0];

      float gate = Math.Min(1f, e / 0.25f);
      float expected = (e * 1.12f + 0.6f) * gate * Rate * Dt;
      Assert.AreEqual(e, f.Efficiency[0], 1e-3f, "Precondition: efficiency");
      Assert.AreEqual(expected, scale, expected * 2e-3f);
    }

    // ------------------------------------------------------------------------------------

    private sealed class Fixture : IDisposable
    {
      private const Allocator A = Allocator.Persistent;
      private readonly List<IDisposable> owned = new();

      public NativeArray<long> UMoles, Liquid;
      private NativeArray<float> pressure;
      private readonly List<(int p, int leaf, int rIn, int rOut, float growth, float biomass, float fertile, float fixedPart)> groups = new();
      public float[] Efficiency = Array.Empty<float>();

      // Registry
      private NativeArray<int> inIds, outIds, inCounts, outCounts;
      private NativeArray<float> inRatio, inMinPa, inBonus, outRatio;
      private NativeArray<bool> inRoot, outRoot, outTranspired;
      private NativeArray<float> radAffinity, chemTol, rate, resp, threshold, zerosPG, zerosG, solubility, molarMass;

      public Fixture()
      {
        UMoles = Own(new NativeArray<long>(GasCount * Stride, A));
        Liquid = Own(new NativeArray<long>(GasCount * Stride, A));
        pressure = Own(new NativeArray<float>(Stride, A));
        pressure[Sentinel] = 101.3f;
        UMoles[N2 * Stride + Sentinel] = 1_000_000;

        int n = ProfileCount * Slots;
        inIds = Own(new NativeArray<int>(n, A)); outIds = Own(new NativeArray<int>(n, A));
        inRatio = Own(new NativeArray<float>(n, A)); inMinPa = Own(new NativeArray<float>(n, A));
        inBonus = Own(new NativeArray<float>(n, A)); outRatio = Own(new NativeArray<float>(n, A));
        inRoot = Own(new NativeArray<bool>(n, A)); outRoot = Own(new NativeArray<bool>(n, A));
        outTranspired = Own(new NativeArray<bool>(n, A));
        inCounts = Own(new NativeArray<int>(ProfileCount, A)); outCounts = Own(new NativeArray<int>(ProfileCount, A));
        for (int i = 0; i < n; i++) { inIds[i] = -1; outIds[i] = -1; }

        In(Fertilized, CO2, 1f, 40f, false); In(Fertilized, H2O, 1f, 100f, true); In(Fertilized, KCl, 0.002f, 0f, true, 0.25f);
        Out(Fertilized, O2, 1f);
        In(Rice, CO2, 1f, 40f, false); In(Rice, H2O, 2f, 200f, true); In(Rice, N2, 0.5f, 500f, true);
        Out(Rice, O2, 1f);
        In(Fungus, O2, 1f, 15000f, false);
        Out(Fungus, CO2, 1f);
        In(Transpiring, CO2, 1f, 40f, false); In(Transpiring, H2O, 6f, 100f, true);
        Out(Transpiring, O2, 1f); Out(Transpiring, H2O, 5f, transpired: true);

        radAffinity = Own(new NativeArray<float>(new[] { -1f, -1f, -0.5f, -1f }, A));
        chemTol = Own(new NativeArray<float>(ProfileCount, A));
        rate = Own(new NativeArray<float>(new[] { Rate, Rate, Rate, Rate }, A));
        resp = Own(new NativeArray<float>(new[] { Respiration, Respiration, -Respiration, Respiration }, A));
        threshold = Own(new NativeArray<float>(new[] { 0.25f, 0.25f, 0.25f, 0.25f }, A));
        zerosPG = Own(new NativeArray<float>(ProfileCount * GasCount, A));
        zerosG = Own(new NativeArray<float>(GasCount, A));
        solubility = Own(new NativeArray<float>(new[] { 0f, 0f, 4.6f, 0f, 0f }, A));
        molarMass = Own(new NativeArray<float>(new[] { 44.01f, 18.015f, 74.551f, 28.014f, 31.998f }, A));
      }

      private void In(int p, int gas, float ratio, float minPa, bool root, float bonus = 0f)
      {
        int slot = p * Slots + inCounts[p]++;
        inIds[slot] = gas; inRatio[slot] = ratio; inMinPa[slot] = minPa; inRoot[slot] = root; inBonus[slot] = bonus;
      }

      private void Out(int p, int gas, float ratio, bool transpired = false)
      {
        int slot = p * Slots + outCounts[p]++;
        outIds[slot] = gas; outRatio[slot] = ratio; outTranspired[slot] = transpired;
      }

      private T Own<T>(T disposable) where T : IDisposable { owned.Add(disposable); return disposable; }

      /// <summary>Pass ApplyPlantFlux a transpired-gas mask (H2O), as the live simulator does.</summary>
      public bool TranspireAsLiquid;

      public void Gas(int region, int gas, long uMoles) => UMoles[gas * Stride + region] = uMoles;
      public void Pressure(int region, float kPa) => pressure[region] = kPa;

      /// <summary>~101 kPa of N2/O2 with the given CO2.</summary>
      public void Air(int region, long co2)
      {
        Gas(region, N2, 780_000_000);
        Gas(region, O2, 210_000_000);
        Gas(region, CO2, co2);
        Pressure(region, 101.3f);
      }

      /// <summary>18 kg of water at the given KCl molality under an N2 head space.</summary>
      public void Solution(int region, double kClMolPerKg)
      {
        Liquid[H2O * Stride + region] = 1_000_000_000L;
        Liquid[KCl * Stride + region] = (long)(kClMolPerKg * 18.015 * 1e6);
        if (UMoles[N2 * Stride + region] == 0) Gas(region, N2, 20_000_000);
        Pressure(region, 100f);
      }

      public void Group(int profile, int leaf, int rootIn, float growth, float biomass,
                        int rootOut = -999, float fertile = -1f, float fixedPart = -1f)
        => groups.Add((profile, leaf, rootIn, rootOut == -999 ? rootIn : rootOut, growth, biomass, fertile, fixedPart));

      public (long[] gas, long[] liquid) Copy() => (UMoles.ToArray(), Liquid.ToArray());

      public long GasDelta((long[] gas, long[] liquid) before, int gas, int region)
        => UMoles[gas * Stride + region] - before.gas[gas * Stride + region];

      public long LiquidDelta((long[] gas, long[] liquid) before, int gas, int region)
        => Liquid[gas * Stride + region] - before.liquid[gas * Stride + region];

      public long[] GasSnapshot(int region)
      {
        var s = new long[GasCount];
        for (int g = 0; g < GasCount; g++) s[g] = UMoles[g * Stride + region];
        return s;
      }

      /// <summary>Runs one tick and returns each group's flux scale after limiting.</summary>
      public float[] Run()
      {
        int n = groups.Count;
        var t = Allocator.TempJob;
        var profile = new NativeArray<int>(n, t); var leaf = new NativeArray<int>(n, t);
        var rIn = new NativeArray<int>(n, t); var rOut = new NativeArray<int>(n, t);
        var mature = new NativeArray<int>(n, t); var none = new NativeArray<int>(n, t);
        var growth = new NativeArray<float>(n, t); var biomass = new NativeArray<float>(n, t);
        bool split = groups.TrueForAll(g => g.fertile >= 0f);
        var fertile = split ? new NativeArray<float>(n, t) : default;
        var fixedPart = split ? new NativeArray<float>(n, t) : default;
        var eff = new NativeArray<float>(n, t); var chem = new NativeArray<float>(n, t);
        var rad = new NativeArray<float>(n, t); var flux = new NativeArray<float>(n, t);
        var demand = new NativeArray<double>(GasCount * Stride, t);
        var netFlux = new NativeArray<long>(GasCount * Stride, t);
        try
        {
          for (int i = 0; i < n; i++)
          {
            var g = groups[i];
            profile[i] = g.p; leaf[i] = g.leaf; rIn[i] = g.rIn; rOut[i] = g.rOut;
            mature[i] = 1; growth[i] = g.growth; biomass[i] = g.biomass;
            if (split) { fertile[i] = g.fertile; fixedPart[i] = g.fixedPart; }
          }

          var evaluate = new EvaluatePlantAtmosphere
          {
            TimeStep = Dt, GasCount = GasCount, SentinelRegionIndex = Sentinel, RegionStride = Stride,
            MaxReagentsPerProfile = Slots,
            PerProfileCorrosiveness = zerosPG, PerProfileBioInterference = zerosPG, IonizingPotential = zerosG,
            InputGasIds = inIds, InputMinPressuresPa = inMinPa, InputGrowthBonus = inBonus,
            InputIsRoot = inRoot, InputCounts = inCounts,
            RadiationAffinity = radAffinity, ChemicalTolerance = chemTol,
            ReactionRateUMolPerSecond = rate, RespirationFraction = resp,
            GroupProfileIdx = profile, GroupLeafRegionIdx = leaf,
            GroupRootInRegionIdx = rIn, GroupRootOutRegionIdx = rOut,
            GroupCountMature = mature, GroupCountGrowing = none, GroupCountSowing = none,
            GroupSumGrowthRate = growth, GroupSumBiomass = biomass,
            GroupSumGrowthFertile = fertile, GroupSumGrowthFixed = fixedPart, StarvationThreshold = threshold,
            RegionUMoles = UMoles, RegionPressureKpa = pressure, RegionLiquidUMoles = Liquid,
            GasSolubility = solubility, GasMolarMass = molarMass,
            GroupEfficiency = eff, GroupChemicalStress = chem, GroupRadiologicalStress = rad, GroupFluxScale = flux
          };
          for (int i = 0; i < n; i++) evaluate.Execute(i);

          new LimitPlantFlux
          {
            GroupCount = n, RegionStride = Stride, SentinelRegionIndex = Sentinel, MaxReagentsPerProfile = Slots,
            InputGasIds = inIds, InputMolarRatios = inRatio, InputIsRoot = inRoot, InputGrowthBonus = inBonus,
            InputCounts = inCounts,
            OutputGasIds = outIds, OutputMolarRatios = outRatio, OutputIsRoot = outRoot, OutputCounts = outCounts,
            OutputIsTranspired = outTranspired,
            GroupProfileIdx = profile, GroupLeafRegionIdx = leaf, GroupRootInRegionIdx = rIn,
            RegionUMoles = UMoles, RegionLiquidUMoles = Liquid,
            GroupFluxScale = flux, GroupEfficiency = eff, Demand = demand
          }.Execute();

          var accumulate = new AccumulatePlantFlux
          {
            GroupCount = n, SentinelRegionIndex = Sentinel, RegionStride = Stride, MaxReagentsPerProfile = Slots,
            InputGasIds = inIds, InputMolarRatios = inRatio, InputIsRoot = inRoot, InputCounts = inCounts,
            OutputGasIds = outIds, OutputMolarRatios = outRatio, OutputIsRoot = outRoot, OutputCounts = outCounts,
            OutputIsTranspired = outTranspired,
            GroupProfileIdx = profile, GroupLeafRegionIdx = leaf, GroupRootInRegionIdx = rIn, GroupRootOutRegionIdx = rOut,
            GroupFluxScale = flux, FluxAccumulator = netFlux
          };
          for (int g = 0; g < GasCount; g++) accumulate.Execute(g);

          var mask = TranspireAsLiquid ? new NativeArray<byte>(GasCount, t) : default;
          if (TranspireAsLiquid) mask[H2O] = 1;
          var apply = new ApplyPlantFlux
          {
            RegionStride = Stride, SentinelRegionIndex = Sentinel,
            PlantNetFlux = netFlux, RegionUMoles = UMoles, RegionLiquidUMoles = Liquid,
            TranspiredGasMask = mask
          };
          for (int g = 0; g < GasCount; g++) apply.Execute(g);
          if (mask.IsCreated) mask.Dispose();

          Efficiency = eff.ToArray();
          return flux.ToArray();
        }
        finally
        {
          foreach (var d in new IDisposable[] { profile, leaf, rIn, rOut, mature, none, growth, biomass,
                     eff, chem, rad, flux, demand, netFlux })
            d.Dispose();
          if (split) { fertile.Dispose(); fixedPart.Dispose(); }
        }
      }

      public void Dispose()
      {
        foreach (var d in owned) d.Dispose();
      }
    }
  }
}
