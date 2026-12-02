using NUnit.Framework;
using SolarWeb.Pneuma.Constants;
using SolarWeb.Pneuma.Jobs.Plants;
using Unity.Collections;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// How dissolved nutrients in a hydroponic line set a plant group's metabolic efficiency
  /// (EvaluatePlantAtmosphere). Required inputs limit growth when short (Liebig); an optional one,
  /// a fertilizer with a growth bonus, multiplies growth when present and costs nothing when absent.
  ///
  /// Two regions: a room the leaves sit in (CO2 well above the 40 Pa minimum) and a nutrient line
  /// the roots draw on, holding 18 kg of liquid water and whatever KCl a test dissolves in it.
  /// </summary>
  [TestFixture]
  public class PlantNutrientTests
  {
    private const int CO2 = 0, H2O = 1, KCl = 2, N2 = 3;
    private const int GasCount = 4;
    private const int Room = 0, Line = 1, Sentinel = 3, Stride = 4;
    private const int Slots = 4; // PlantMetabolismRegistry.MaxReagentsPerProfile

    private const int FertilizedProfile = 0; // CO2, H2O (root), KCl optional +25% (root)
    private const int PotassiumHungry = 1;   // CO2, H2O (root), KCl required (root)

    private const long WaterUMoles = 1_000_000_000L; // 18.015 kg

    /// <summary>KCl to dissolve in the line's 18 kg of water for a given molality.</summary>
    private static long KClFor(double molPerKg) => (long)(molPerKg * 18.015 * 1e6);

    [Test]
    public void OptionalFertilizer_Absent_LeavesGrowthAlone()
    {
      Assert.AreEqual(1f, Evaluate(FertilizedProfile, dissolvedKCl: 0), 1e-4f,
          "A crop on plain water should grow as it always did");
    }

    [Test]
    public void OptionalFertilizer_AtFullStrength_GivesItsBonus()
    {
      Assert.AreEqual(1.25f, Evaluate(FertilizedProfile, dissolvedKCl: KClFor(0.22)), 1e-3f,
          "The start tank's ~0.22 mol/kg is well past saturation, so the full 25% applies");
    }

    [Test]
    public void OptionalFertilizer_Dilute_GivesPartOfItsBonus()
    {
      float half = EvaluatePlantAtmosphere.RootSoluteSaturationMolality / 2f;
      Assert.AreEqual(1.125f, Evaluate(FertilizedProfile, dissolvedKCl: KClFor(half)), 2e-3f,
          "Half the saturating concentration should give half the bonus");
    }

    [Test]
    public void OptionalFertilizer_InSoil_GivesNothing()
    {
      Assert.AreEqual(1f, Evaluate(FertilizedProfile, dissolvedKCl: KClFor(0.22), rootRegion: PlantRootRegions.Soil), 1e-4f,
          "Soil plants have no nutrient line to gain from");
    }

    [Test]
    public void RequiredNutrient_Absent_Starves()
    {
      Assert.AreEqual(0f, Evaluate(PotassiumHungry, dissolvedKCl: 0), 1e-4f,
          "A potassium-hungry crop on plain water should get nothing");
    }

    [Test]
    public void RequiredNutrient_Dissolved_FeedsByConcentration()
    {
      Assert.AreEqual(1f, Evaluate(PotassiumHungry, dissolvedKCl: KClFor(0.22)), 1e-4f,
          "Dissolved at the start tank's strength it should be fully supplied, though none of it is vapor");
      float quarter = EvaluatePlantAtmosphere.RootSoluteSaturationMolality / 4f;
      Assert.AreEqual(0.25f, Evaluate(PotassiumHungry, dissolvedKCl: KClFor(quarter)), 2e-3f,
          "At a quarter of the saturating concentration it should be a quarter supplied");
    }

    [Test]
    public void RootInput_InTheLine_IsNotAChemicalHazard_ToItsConsumer()
    {
      // KCl made corrosive, with some of it as vapor in the nutrient line (as dissolved NH3's
      // equilibrium vapor sits over the station's nutrient solution). Both profiles declare KCl as
      // a root input, required or optional, so neither should take chemical stress from it.
      Evaluate(PotassiumHungry, KClFor(0.22), out float hungryChem, corrosiveGas: KCl, lineVapor: 1_000_000L);
      Evaluate(FertilizedProfile, KClFor(0.22), out float fertilizedChem, corrosiveGas: KCl, lineVapor: 1_000_000L);
      Assert.AreEqual(0f, hungryChem, 1e-9f, "A required root nutrient in its own line must not poison the roots");
      Assert.AreEqual(0f, fertilizedChem, 1e-9f, "An optional root fertilizer in its own line must not poison the roots");
    }

    [Test]
    public void NonInput_InTheLine_IsStillAChemicalHazard()
    {
      Evaluate(PotassiumHungry, KClFor(0.22), out float chem, corrosiveGas: N2, lineVapor: 0);
      Assert.Greater(chem, 0f, "A corrosive gas the crop does not feed on still stresses its roots");
    }

    [Test]
    public void RootInput_AtTheLeaf_IsStillAChemicalHazard()
    {
      Evaluate(PotassiumHungry, KClFor(0.22), out float chem, corrosiveGas: KCl, roomVapor: 1_000_000L);
      Assert.Greater(chem, 0f, "The root-input exemption must not extend to the leaves' air");
    }

    // Salinity: rice-like tolerance, 30 mmol/kg threshold, 1.2% growth lost per mmol/kg above it,
    // so growth reaches zero at ~113 mmol/kg.
    private const float SaltThreshold = 0.030f, SaltSlope = 12f, SaltBurn = 0.005f;

    [Test]
    public void Salinity_BelowThreshold_CostsNothing()
    {
      Assert.AreEqual(1f, Evaluate(PotassiumHungry, KClFor(0.020), out float chem, saltThreshold: SaltThreshold, saltSlope: SaltSlope, saltBurn: SaltBurn), 1e-4f,
          "A correctly dosed line (~20 mmol/kg) is under the tolerance threshold");
      Assert.AreEqual(0f, chem, 1e-9f);
    }

    [Test]
    public void Salinity_AboveThreshold_CostsGrowthLinearly()
    {
      float eff = Evaluate(PotassiumHungry, KClFor(0.080), out float chem, saltThreshold: SaltThreshold, saltSlope: SaltSlope, saltBurn: SaltBurn);
      Assert.AreEqual(1f - SaltSlope * (0.080f - SaltThreshold), eff, 2e-3f, "Maas–Hoffman: 1 - slope * (EC - threshold)");
      Assert.AreEqual(0f, chem, 1e-9f, "Below the zero-growth point there is no burn yet");
    }

    [Test]
    public void Salinity_UndilutedStock_StopsGrowthAndBurnsRoots()
    {
      float eff = Evaluate(PotassiumHungry, KClFor(1.0), out float chem, saltThreshold: SaltThreshold, saltSlope: SaltSlope, saltBurn: SaltBurn);
      Assert.AreEqual(0f, eff, 1e-4f, "Stock-strength solution in the line should stop growth");
      Assert.AreEqual(SaltBurn, chem, 1e-6f, "Far past the zero-growth point the roots take the full burn rate");
    }

    private static float Evaluate(int profile, long dissolvedKCl, int rootRegion = Line) =>
        Evaluate(profile, dissolvedKCl, out _, rootRegion: rootRegion);

    /// <summary>
    /// Runs EvaluatePlantAtmosphere for one group and returns its efficiency, with its chemical
    /// stress in <paramref name="chemicalStress"/>. <paramref name="corrosiveGas"/>, when set, is
    /// made fully corrosive for both profiles; <paramref name="lineVapor"/> and
    /// <paramref name="roomVapor"/> add that much of it as gas to the line and the room.
    /// </summary>
    private static float Evaluate(int profile, long dissolvedKCl, out float chemicalStress, int rootRegion = Line,
        int corrosiveGas = -1, long lineVapor = 0, long roomVapor = 0,
        float saltThreshold = 0f, float saltSlope = 0f, float saltBurn = 0f)
    {
      var a = Allocator.Persistent;
      var inputGasIds = new NativeArray<int>(2 * Slots, a);
      var minPa = new NativeArray<float>(2 * Slots, a);
      var bonus = new NativeArray<float>(2 * Slots, a);
      var isRoot = new NativeArray<bool>(2 * Slots, a);
      var inputCounts = new NativeArray<int>(2, a);
      for (int i = 0; i < 2 * Slots; i++) inputGasIds[i] = -1;

      void Input(int p, int s, int gas, float pa, bool root, float growthBonus = 0f)
      {
        int slot = p * Slots + s;
        inputGasIds[slot] = gas; minPa[slot] = pa; isRoot[slot] = root; bonus[slot] = growthBonus;
      }
      Input(FertilizedProfile, 0, CO2, 40f, root: false);
      Input(FertilizedProfile, 1, H2O, 100f, root: true);
      Input(FertilizedProfile, 2, KCl, 0f, root: true, growthBonus: 0.25f);
      inputCounts[FertilizedProfile] = 3;
      Input(PotassiumHungry, 0, CO2, 40f, root: false);
      Input(PotassiumHungry, 1, H2O, 150f, root: true);
      Input(PotassiumHungry, 2, KCl, 200f, root: true);
      inputCounts[PotassiumHungry] = 3;

      var uMoles = new NativeArray<long>(GasCount * Stride, a);
      var liquid = new NativeArray<long>(GasCount * Stride, a);
      var pressure = new NativeArray<float>(Stride, a);
      // Room: ~101 kPa of air with 0.1% CO2 (~101 Pa).
      uMoles[N2 * Stride + Room] = 999_000_000L;
      uMoles[CO2 * Stride + Room] = 1_000_000L;
      pressure[Room] = 101.3f;
      // Line: N2 head space over the solution.
      uMoles[N2 * Stride + Line] = 20_000_000L;
      pressure[Line] = 100f;
      pressure[Sentinel] = 101.3f;
      uMoles[N2 * Stride + Sentinel] = 1_000_000L;
      liquid[H2O * Stride + Line] = WaterUMoles;
      liquid[KCl * Stride + Line] = dissolvedKCl;
      if (corrosiveGas >= 0)
      {
        uMoles[corrosiveGas * Stride + Line] += lineVapor;
        uMoles[corrosiveGas * Stride + Room] += roomVapor;
      }

      var solubility = new NativeArray<float>(new[] { 0f, 0f, 4.6f, 0f }, a);
      var molarMass = new NativeArray<float>(new[] { 44.01f, 18.015f, 74.551f, 28.014f }, a);

      var zerosPerProfileGas = new NativeArray<float>(2 * GasCount, a);
      var corrosiveness = new NativeArray<float>(2 * GasCount, a);
      if (corrosiveGas >= 0)
      {
        corrosiveness[FertilizedProfile * GasCount + corrosiveGas] = 1f;
        corrosiveness[PotassiumHungry * GasCount + corrosiveGas] = 1f;
      }
      var zerosGas = new NativeArray<float>(GasCount, a);
      var radAffinity = new NativeArray<float>(new[] { -1f, -1f }, a);
      var chemTol = new NativeArray<float>(2, a);
      var rate = new NativeArray<float>(new[] { 4300f, 4300f }, a);
      var resp = new NativeArray<float>(new[] { 0.15f, 0.15f }, a);
      var saltThr = new NativeArray<float>(new[] { saltThreshold, saltThreshold }, a);
      var saltSl = new NativeArray<float>(new[] { saltSlope, saltSlope }, a);
      var saltBu = new NativeArray<float>(new[] { saltBurn, saltBurn }, a);

      var groupProfile = new NativeArray<int>(new[] { profile }, a);
      var leaf = new NativeArray<int>(new[] { Room }, a);
      var rootIn = new NativeArray<int>(new[] { rootRegion }, a);
      var rootOut = new NativeArray<int>(new[] { rootRegion }, a);
      var mature = new NativeArray<int>(new[] { 4 }, a);
      var none = new NativeArray<int>(1, a);
      var growth = new NativeArray<float>(new[] { 4f }, a);
      var biomass = new NativeArray<float>(new[] { 4f }, a);

      var eff = new NativeArray<float>(1, a);
      var chem = new NativeArray<float>(1, a);
      var rad = new NativeArray<float>(1, a);
      var flux = new NativeArray<float>(1, a);

      try
      {
        var job = new EvaluatePlantAtmosphere
        {
          TimeStep = 4f / 60f, GasCount = GasCount, SentinelRegionIndex = Sentinel, RegionStride = Stride,
          MaxReagentsPerProfile = Slots,
          PerProfileCorrosiveness = corrosiveness, PerProfileBioInterference = zerosPerProfileGas,
          IonizingPotential = zerosGas,
          InputGasIds = inputGasIds, InputMinPressuresPa = minPa, InputGrowthBonus = bonus,
          InputIsRoot = isRoot, InputCounts = inputCounts,
          RadiationAffinity = radAffinity, ChemicalTolerance = chemTol,
          ReactionRateUMolPerSecond = rate, RespirationFraction = resp,
          SaltThresholdMolality = saltThr, SaltSlopePerMolality = saltSl, SaltBurnDamagePerTick = saltBu,
          GroupProfileIdx = groupProfile, GroupLeafRegionIdx = leaf,
          GroupRootInRegionIdx = rootIn, GroupRootOutRegionIdx = rootOut,
          GroupCountMature = mature, GroupCountGrowing = none, GroupCountSowing = none,
          GroupSumGrowthRate = growth, GroupSumBiomass = biomass,
          RegionUMoles = uMoles, RegionPressureKpa = pressure, RegionLiquidUMoles = liquid,
          GasSolubility = solubility, GasMolarMass = molarMass,
          GroupEfficiency = eff, GroupChemicalStress = chem, GroupRadiologicalStress = rad, GroupFluxScale = flux
        };
        job.Execute(0);
        chemicalStress = chem[0];
        return eff[0];
      }
      finally
      {
        foreach (var arr in new System.IDisposable[] { inputGasIds, minPa, bonus, isRoot, inputCounts, uMoles, liquid,
                   pressure, solubility, molarMass, zerosPerProfileGas, corrosiveness, zerosGas, radAffinity, chemTol, rate, resp, saltThr, saltSl, saltBu,
                   groupProfile, leaf, rootIn, rootOut, mature, none, growth, biomass, eff, chem, rad, flux })
          arr.Dispose();
      }
    }
  }
}
