using System;
using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Mathematics;
using static SolarWeb.Pneuma.Tests.FloodingTests;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Phase change driven by each species' own data rather than by fitted coefficients only some
  /// species carry: a boiling point and heat of vaporization give a vapour curve, a melting point
  /// gives a solid branch (frost forms and ice sublimes), and an undeclared heat of fusion follows
  /// Richards' rule.
  /// </summary>
  [TestFixture]
  public class PhaseCurveTests
  {
    private const float R = 8.314462618f;

    // Water's Antoine coefficients (bar, K), valid above freezing.
    private const float WaterA = 5.40221f, WaterB = 1838.675f, WaterC = -31.737f;
    private const float WaterFusion = 6010f;

    private static float PartialKpa(AtmosphereGrid g, int gas, int r) =>
        (float)FloodingTests.Gas(g, gas, r) / g.RegionGasComposition.TotalUMoles[r] * g.RegionGasComposition.PressureKpa[r];

    private static long Solid(AtmosphereGrid g, int gas, int r) => g.SolidComposition.uMoles[Idx(g, gas, r)];
    private static long Liquid(AtmosphereGrid g, int gas, int r) => g.LiquidComposition.uMoles[Idx(g, gas, r)];

    private static void RunHeld(AtmosphereManager manager, AtmosphereGrid grid, int r, float holdK, float seconds)
    {
      int ticks = (int)math.round(seconds / TickSeconds);
      for (int i = 0; i < ticks; i++)
      {
        grid.RegionPhysicsBuffer.TemperatureK[r] = holdK;
        manager.Tick(TickSeconds);
      }
    }

    /// <summary>A sim whose water has a vapour curve and real fusion heat.</summary>
    private static AtmosphereManager WaterSim(out AtmosphereGrid grid, float tempK) =>
        CreateSim(out grid, submerged: false, sentinelFaces: 0, tempK: tempK, customizeGases: (_, gases) =>
        {
          var p = gases[H2O].Properties;
          p.AntoineA = WaterA; p.AntoineB = WaterB; p.AntoineC = WaterC;
          p.EnthalpyOfFusion_Jmol = WaterFusion;
          gases[H2O].Properties = p;
        });

    /// <summary>Saturation pressure over ice as the job computes it (see ComputePhaseTransitions).</summary>
    private static float IcePressureKpa(AtmosphereGrid grid, float tempK)
    {
      const float mp = 273.15f;
      float pLiquidAtMp = (float)Math.Pow(10, WaterA - WaterB / (WaterC + mp)) * 100f;
      return pLiquidAtMp * (float)Math.Exp(-(SublimationHeat(mp) / R) * (1 / tempK - 1 / mp));
    }

    // Vaporization at the melting point by Kirchhoff from Antoine's B at 298.15 K, plus fusion.
    // cVapor (Cv) 25.3 and cLiquid 3R·3 atoms = 74.8 J/mol/K, as the registry derives them.
    private static float SublimationHeat(float mp)
    {
      float cVapor = 33.6f - 8.314f, cLiquid = 3f * R * 3f;
      float latent = WaterB * R * 2.302585093f + (cVapor - cLiquid) * (mp - 298.15f);
      return latent + WaterFusion;
    }

    [Test]
    public void BoilingPointAndHeatOfVaporization_GiveACurveThroughOneAtmosphere()
    {
      var p = new GasProperties { BoilingPoint_K = 77.36f, EnthalpyOfVaporization_Jmol = 5560f, MeltingPoint_K = 63.15f };
      GasPhysicsAnalyzer.DerivePhaseCurves(ref p);

      float atTb = (float)Math.Pow(10, p.AntoineA - p.AntoineB / (p.AntoineC + 77.36f)) * 100f;
      Assert.AreEqual(101.325f, atTb, 0.05f, "It boils at its normal boiling point at 1 atm");
      Assert.AreEqual(5560f, p.AntoineB * R * 2.302585093f, 1f, "The curve's slope is its heat of vaporization");
      Assert.AreEqual(77.36f, p.VaporLatentReferenceK, 1e-3f, "and that heat is taken at the boiling point");
      Assert.AreEqual(R * 63.15f, p.EnthalpyOfFusion_Jmol, 0.01f, "Richards' rule fills the missing heat of fusion");
    }

    [Test]
    public void DeclaredAntoineCoefficients_AreLeftAlone()
    {
      var p = new GasProperties
      {
        AntoineA = WaterA, AntoineB = WaterB, AntoineC = WaterC,
        BoilingPoint_K = 373.15f, EnthalpyOfVaporization_Jmol = 40650f,
        MeltingPoint_K = 273.15f, EnthalpyOfFusion_Jmol = WaterFusion
      };
      GasPhysicsAnalyzer.DerivePhaseCurves(ref p);
      Assert.AreEqual(WaterA, p.AntoineA);
      Assert.AreEqual(WaterB, p.AntoineB);
      Assert.AreEqual(298.15f, p.VaporLatentReferenceK);
      Assert.AreEqual(WaterFusion, p.EnthalpyOfFusion_Jmol);
    }

    [Test]
    public void UndeclaredMeltingPoint_OfAMolecule_IsNoSolidPhase()
    {
      // The atoms melt at 63 K and 54 K. A monatomic species melts where its element does; a
      // molecule's melting point has nothing to do with its atoms', so left undeclared it has none.
      using var manager = CreateSim(out var grid, submerged: false, sentinelFaces: 0, customizeGases: (atoms, gases) =>
      {
        for (int i = 0; i < atoms.Count; i++)
        {
          var a = atoms[i].Properties;
          a.MeltingPoint_K = atoms[i].Symbol == "N" ? 63.15f : atoms[i].Symbol == "O" ? 54.36f : 14f;
          atoms[i].Properties = a;
        }
      });
      Assert.AreEqual(0f, manager.GasRegistry.GasData.MeltingPoint_K[N2], "N2 declares none: no solid phase");
      Assert.AreEqual(0f, manager.GasRegistry.GasData.MeltingPoint_K[O2], "O2 declares none: no solid phase");
      Assert.AreEqual(273.15f, manager.GasRegistry.GasData.MeltingPoint_K[H2O], "Water's declared value stands");
    }

    [Test]
    public void OnlyAFreeElement_IsAnOxidizerByItsAtoms()
    {
      // Neither declares a potency: free oxygen gets one from its atoms, water (oxygen already bound)
      // gets none, so a room of steam does not feed a fire.
      using var manager = CreateSim(out _, submerged: false, sentinelFaces: 0);
      Assert.AreEqual(1f, manager.GasRegistry.GasData.OxidizingPotency[O2], 1e-6f, "O2 oxidizes");
      Assert.AreEqual(0f, manager.GasRegistry.GasData.OxidizingPotency[H2O], "H2O does not");
    }

    [Test]
    public void GasWithOnlyABoilingPoint_CondensesBelowIt()
    {
      // Nitrogen with no Antoine data: below its boiling point it liquefies until its partial
      // pressure falls to the Clausius-Clapeyron value. 70 K: 101.325·exp(−(5560/R)(1/70 − 1/77.36)).
      const float tb = 77.36f, hvap = 5560f, holdK = 70f;
      using var manager = CreateSim(out var grid, submerged: false, sentinelFaces: 0, tempK: holdK,
          customizeGases: (_, gases) =>
          {
            var p = gases[N2].Properties;
            p.BoilingPoint_K = tb; p.EnthalpyOfVaporization_Jmol = hvap; p.MeltingPoint_K = 63.15f;
            gases[N2].Properties = p;
          });
      long before = FloodingTests.Gas(grid, N2, A) + Liquid(grid, N2, A) + Solid(grid, N2, A);

      RunHeld(manager, grid, A, holdK, 120f);

      float expected = 101.325f * (float)Math.Exp(-(hvap / R) * (1 / holdK - 1 / tb));
      Assert.Greater(Liquid(grid, N2, A), 0L, "Nitrogen liquefies below its boiling point");
      Assert.AreEqual(expected, PartialKpa(grid, N2, A), expected * 0.05f, "down to its vapour pressure");
      Assert.AreEqual(before, FloodingTests.Gas(grid, N2, A) + Liquid(grid, N2, A) + Solid(grid, N2, A), 2,
          "Not a micromole of nitrogen made or lost");
    }

    [Test]
    public void AboveItsCriticalTemperature_DenseGasDoesNotCondense()
    {
      // Oxygen at 198 K (a pipe in -75 °C space) is past its 154.6 K critical point. The bare curve
      // puts its vapour pressure near 14 MPa there, so 15 MPa would have liquefied it.
      const float holdK = 198.15f;
      using var manager = CreateSim(out var grid, submerged: false, sentinelFaces: 0, tempK: holdK,
          roomPressureKpa: 15000f, customizeGases: (_, gases) =>
          {
            var p = gases[O2].Properties;
            p.BoilingPoint_K = 90.2f; p.EnthalpyOfVaporization_Jmol = 6820f; p.MeltingPoint_K = 54.36f;
            p.CriticalTemperature_K = 154.6f;
            gases[O2].Properties = p;
          });
      // Pure oxygen: move the room's nitrogen into its oxygen row.
      long n2 = FloodingTests.Gas(grid, N2, A);
      grid.RegionGasComposition.uMoles[Idx(grid, N2, A)] = 0;
      grid.RegionGasComposition.uMoles[Idx(grid, O2, A)] += n2;

      RunHeld(manager, grid, A, holdK, 30f);

      Assert.AreEqual(0L, Liquid(grid, O2, A), "Supercritical oxygen stays a gas at any pressure");
    }

    [Test]
    public void VapourBelowFreezing_DepositsAsFrost_AtTheIceCurve()
    {
      const float holdK = 263.15f;
      using var manager = WaterSim(out var grid, holdK);
      // Air at -10 °C holding 1 kPa of water vapour: three times what ice allows.
      long vapour = (long)(1.0f / grid.RegionGasComposition.PressureKpa[A] * grid.RegionGasComposition.TotalUMoles[A]);
      grid.RegionGasComposition.uMoles[Idx(grid, H2O, A)] = vapour;
      grid.RegionGasComposition.TotalUMoles[A] += vapour;
      long before = FloodingTests.Gas(grid, H2O, A);

      RunHeld(manager, grid, A, holdK, 60f);

      float expected = IcePressureKpa(grid, holdK);
      Assert.Greater(Solid(grid, H2O, A), 0L, "The excess deposits straight to ice");
      Assert.AreEqual(0L, Liquid(grid, H2O, A), "with no liquid on the way");
      Assert.AreEqual(expected, PartialKpa(grid, H2O, A), expected * 0.05f,
          "leaving the vapour at ice's saturation pressure, below supercooled water's");
      Assert.AreEqual(before, FloodingTests.Gas(grid, H2O, A) + Solid(grid, H2O, A), 2, "Not a micromole made or lost");
    }

    [Test]
    public void Brine_FreezesBelowPureWater_ByItsMolality()
    {
      // At -3 °C pure water freezes; with 2 mol/kg of a dissolved salt its freezing point is
      // 1.86 · 2 = 3.7 K lower, so the brine stays liquid.
      const float holdK = 270.15f;
      const int Salt = 3;
      long water = VolumeToUMol(1f);
      double waterKg = water * 1e-6 * 18.015e-3;

      long IceAfter(bool salted)
      {
        using var manager = CreateSim(out var grid, submerged: false, sentinelFaces: 0, tempK: holdK,
            customizeGases: (atoms, gases) =>
            {
              var w = gases[H2O].Properties;
              w.EnthalpyOfFusion_Jmol = WaterFusion;
              gases[H2O].Properties = w;
              atoms.Add(new AtomDefinition { Name = "Potassium", Symbol = "K", AtomicNumber = 19, Properties = new AtomicProperties { AtomicMass_u = 39.098f } });
              atoms.Add(new AtomDefinition { Name = "Chlorine", Symbol = "Cl", AtomicNumber = 17, Properties = new AtomicProperties { AtomicMass_u = 35.45f } });
              gases.Add(new GasDefinition { Id = Salt, Name = "KCl", ChemicalFormula = "KCl", Properties = new GasProperties
                { MolarMass = 74.55f, CollisionDiameterAngstroms = 4f, DiffusionConstant = 1f, MeltingPoint_K = 1043f,
                  SolubilityMolPerKgSolvent = 4.6f, LiquidMolarVolume_m3 = 2.7e-5f } });
            });
        Water(grid, A, water);
        if (salted) grid.LiquidComposition.uMoles[Idx(grid, Salt, A)] = (long)(2.0 * waterKg * 1e6);
        RunHeld(manager, grid, A, holdK, 300f);
        return Solid(grid, H2O, A);
      }

      Assert.Greater(IceAfter(salted: false), water / 2, "Pure water at -3 °C freezes");
      Assert.AreEqual(0L, IceAfter(salted: true), "Brine at 2 mol/kg does not freeze until about -3.7 °C");
    }

    [Test]
    public void IceInDryAir_Sublimes_AndCoolsTheRoom()
    {
      const float startK = 263.15f;
      using var manager = WaterSim(out var grid, startK);
      long ice = 10_000_000; // 10 mol: more than the room's 25 m3 of air can take up (~3 mol at -10 °C)
      grid.SolidComposition.uMoles[Idx(grid, H2O, A)] = ice;
      manager.Tick(TickSeconds);
      float t0 = grid.RegionPhysicsBuffer.TemperatureK[A];

      for (int i = 0; i < (int)(60f / TickSeconds); i++) manager.Tick(TickSeconds);

      long vapour = FloodingTests.Gas(grid, H2O, A);
      Assert.Greater(vapour, 0L, "Ice below its melting point sublimes into dry air");
      Assert.AreEqual(0L, Liquid(grid, H2O, A), "without melting first");
      Assert.AreEqual(ice, vapour + Solid(grid, H2O, A), 2, "Not a micromole made or lost");
      Assert.Less(grid.RegionPhysicsBuffer.TemperatureK[A], t0 - 0.05f,
          "The heat of sublimation comes out of the room");
      float tNow = grid.RegionPhysicsBuffer.TemperatureK[A];
      Assert.AreEqual(IcePressureKpa(grid, tNow), PartialKpa(grid, H2O, A), IcePressureKpa(grid, tNow) * 0.05f,
          "until the air holds ice's vapour pressure at the room's new temperature");
    }
  }
}
