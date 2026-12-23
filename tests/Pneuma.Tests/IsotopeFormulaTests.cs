using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>An isotope is written with its mass number in brackets: "He3" is three helium atoms, "He[3]" is one of helium-3.</summary>
  [TestFixture]
  public class IsotopeFormulaTests
  {
    private static AtomDefinition Helium(string symbol, float mass) => new()
    {
      Name = symbol, Symbol = symbol, AtomicNumber = 2,
      Properties = new AtomicProperties { AtomicMass_u = mass, AtomicRadius_pm = 31f, Group = 18, Period = 1 }
    };

    private static GasDefinition Gas(string formula) => new()
    {
      Name = formula, ChemicalFormula = formula, Properties = new GasProperties { CollisionDiameterAngstroms = 2.576f, LJWellDepth_K = 10.22f }
    };

    [Test]
    public void Helium3_IsOneLightAtom_KeptApartFromHelium4()
    {
      var atoms = new AtomicRegistry();
      atoms.Initialize(new List<AtomDefinition> { Helium("He", 4.0026f), Helium("He[3]", 3.016f) });
      var gases = new List<GasDefinition> { Gas("He"), Gas("He[3]") };
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gases.Count, atoms.TotalAtomCount);
      var registry = new GasRegistry();
      registry.Initialize(gases, atoms, stoichiometry);
      try
      {
        var he4 = registry.GetGasFromFormula("He");
        var he3 = registry.GetGasFromFormula("He[3]");
        Assert.Multiple(() =>
        {
          Assert.That(he3.Id, Is.Not.EqualTo(he4.Id));
          Assert.That(he3.Properties.MolarMass, Is.EqualTo(3.016f).Within(1e-3f));
          Assert.That(he3.Properties.AtomCount, Is.EqualTo(1));
          Assert.That(he3.Properties.MolarHeatCapacityCp, Is.EqualTo(he4.Properties.MolarHeatCapacityCp), "both are monatomic");
          Assert.That(he3.Properties.DiffusionConstant, Is.GreaterThan(he4.Properties.DiffusionConstant), "the lighter isotope diffuses faster");
        });
      }
      finally
      {
        registry.Dispose();
        stoichiometry.Dispose();
      }
    }
  }
}
