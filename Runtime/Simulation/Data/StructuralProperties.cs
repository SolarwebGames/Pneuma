namespace SolarWeb.Pneuma.Data
{
  /// <summary>
  /// Thermal, gas and mechanical description of a structural element: a wall or machine filling a
  /// cell, a roof or floor slab, or a building standing inside a room.
  ///
  /// Heat capacity and conductance are derived from real material data rather than authored per
  /// element. A material (stuff, terrain, roof material) supplies density, specific heat and
  /// conductivity; the element's def supplies how much of that material there is — a solid thickness
  /// for slabs, a solid fraction of occupied volume for buildings. A steel wall and a wooden wall of
  /// the same def therefore differ the way the real ones do, without authoring every combination.
  /// </summary>
  public struct StructuralProperties
  {
    /// <summary>
    /// Explicit heat capacity of the whole element (J/K). Consulted only when the material data below
    /// is absent, so special cases — a radiator's coolant manifold, a cell's already-summed buildings,
    /// a floor built from several layers — can state a capacity directly.
    /// </summary>
    public float ThermalCapacity;

    /// <summary>Material thermal conductivity, W/(m·K). Conductance follows from thickness and area.</summary>
    public float ThermalConductivity;

    /// <summary>Emissivity of the exposed surface (radiators author an effective value above 1).</summary>
    public float RadiativeConductivity;
    public float FaceGasPermeability;

    /// <summary>Volume the element occupies, m³. For a building this is the gas it displaces.</summary>
    public float Volume;
    public float MaxPressureDeltaKpa;

    /// <summary>Material density, kg/m³.</summary>
    public float DensityKgM3;

    /// <summary>Material specific heat, J/(kg·K).</summary>
    public float SpecificHeatJkgK;

    /// <summary>
    /// Solid-equivalent thickness of a slab — a wall, roof or floor — in metres: the material in a
    /// hollow or framed assembly collapsed to the thickness of solid it amounts to. Both the slab's heat
    /// capacity and its conduction path depend on exactly that. Zero for bulky buildings.
    /// </summary>
    public float ThicknessM;

    /// <summary>Fraction of <see cref="Volume"/> that is solid material, for buildings that are not slabs.</summary>
    public float SolidFraction;

    /// <summary>
    /// Surface area the element exposes to a room's air, m². Sets how fast its mass trades heat with
    /// the gas. Derived per cell from the buildings standing in it.
    /// </summary>
    public float SurfaceAreaM2;

    /// <summary>
    /// Thermal resistance (m²·K/W) of an insulation layer in series with the element's solid. Belongs to
    /// the assembly, not the material: a constructed wall is framed and lined whatever it is built from,
    /// so the def authors this and a stuff never overrides it. Zero for bare solids.
    /// </summary>
    public float InsulationRSI;

    /// <summary>Depth of one cell, used as the conduction length of a solid that fills it and declares no thickness.</summary>
    public const float FullCellDepthM = 1f;

    /// <summary>Surface temperature (K) at which radiation behind insulation is linearized.</summary>
    public const float InsulatedEmissivityReferenceK = 293f;

    private const float StefanBoltzmann = 5.670374419e-8f;

    public readonly bool HasMaterialData => DensityKgM3 > 0f && SpecificHeatJkgK > 0f;

    /// <summary>Heat capacity (J/K) of this slab over <paramref name="areaM2"/>.</summary>
    public readonly float SlabCapacity(float areaM2)
    {
      if (HasMaterialData && ThicknessM > 0f)
        return DensityKgM3 * SpecificHeatJkgK * ThicknessM * areaM2;
      return ThermalCapacity;
    }

    /// <summary>Heat capacity (J/K) of this element as a bulk building occupying <see cref="Volume"/>.</summary>
    public readonly float BulkCapacity()
    {
      if (HasMaterialData && SolidFraction > 0f)
        return DensityKgM3 * SpecificHeatJkgK * Volume * SolidFraction;
      return ThermalCapacity;
    }

    /// <summary>
    /// Heat capacity (J/K) of the element filling or standing in a cell: a slab if it declares a
    /// thickness, spanning <paramref name="slabAreaM2"/>, otherwise a bulk building.
    /// </summary>
    public readonly float ElementCapacity(float slabAreaM2) =>
      ThicknessM > 0f ? SlabCapacity(slabAreaM2) : BulkCapacity();

    /// <summary>
    /// Conductance (W/K) through this element across a face of <paramref name="areaM2"/>: the solid's
    /// t/k in series with any insulation, A / (t/k + R). A solid that declares no thickness is taken to
    /// fill the whole cell.
    /// </summary>
    public readonly float SlabConductance(float areaM2)
    {
      if (ThermalConductivity <= 0f || areaM2 <= 0f) return 0f;
      float thickness = ThicknessM > 0f ? ThicknessM : FullCellDepthM;
      float insulation = InsulationRSI > 0f ? InsulationRSI : 0f;
      return areaM2 / (thickness / ThermalConductivity + insulation);
    }

    /// <summary>
    /// Emissivity the element presents to its surroundings once insulation behind the surface is counted.
    ///
    /// The simulation keeps one temperature per shell, so it cannot hold a cold outer skin separately
    /// from a warm inner lining. Radiation from the surface is linearized into a film of 4·ε·σ·T³ per m²,
    /// and the insulation's resistance put in series with it: ε_eff = ε / (1 + 4·ε·σ·T³·R). The shell
    /// then radiates what the real assembly would lose through its insulation. A bare surface (R = 0)
    /// keeps its emissivity exactly.
    /// </summary>
    public readonly float EffectiveEmissivity()
    {
      float epsilon = RadiativeConductivity;
      if (epsilon <= 0f || InsulationRSI <= 0f) return epsilon;

      float t = InsulatedEmissivityReferenceK;
      float radiativeFilm = 4f * epsilon * StefanBoltzmann * t * t * t;
      return epsilon / (1f + radiativeFilm * InsulationRSI);
    }

    /// <summary>Open air: no solid, no mass, fully permeable.</summary>
    public static StructuralProperties Empty => new()
    {
      Volume = 0f,
      ThermalCapacity = 0f,
      FaceGasPermeability = 1,
      ThermalConductivity = 0f,
      RadiativeConductivity = 0f,
      MaxPressureDeltaKpa = 0f,
    };

    /// <summary>Generic masonry slab, for roofs and walls with no authored properties.</summary>
    public static StructuralProperties DefaultWall => new()
    {
      DensityKgM3 = 2300f,
      SpecificHeatJkgK = 880f,
      ThermalConductivity = 1.7f,
      ThicknessM = 0.2f,
      RadiativeConductivity = 0f,
      FaceGasPermeability = 0f,
      Volume = 2.4f,
      MaxPressureDeltaKpa = 100f,
    };

    /// <summary>Ground under a floor with no authored properties: a metre of soil in contact with the slab.</summary>
    public static StructuralProperties DefaultGround => new()
    {
      DensityKgM3 = 1500f,
      SpecificHeatJkgK = 800f,
      ThermalConductivity = 0.5f,
      ThicknessM = 1f,
      RadiativeConductivity = 0f,
      FaceGasPermeability = 0f,
      Volume = 0f,
      MaxPressureDeltaKpa = 10000f,
    };

    /// <summary>Furniture and other walk-through buildings: mostly air, some wood, fabric and metal.</summary>
    public static StructuralProperties DefaultBuildingPassable => new()
    {
      DensityKgM3 = 800f,
      SpecificHeatJkgK = 1500f,
      ThermalConductivity = 0.2f,
      SolidFraction = 0.15f,
      RadiativeConductivity = 0f,
      FaceGasPermeability = 0.5f,
      Volume = 1.25f,
      MaxPressureDeltaKpa = float.MaxValue,
    };

    /// <summary>Machines and other cell-filling buildings: a steel casing around a mostly hollow interior.</summary>
    public static StructuralProperties DefaultBuildingImpassable => new()
    {
      DensityKgM3 = 7850f,
      SpecificHeatJkgK = 490f,
      ThermalConductivity = 50f,
      SolidFraction = 0.05f,
      RadiativeConductivity = 0f,
      FaceGasPermeability = 0f,
      Volume = 2.3f,
      MaxPressureDeltaKpa = 500f,
    };
  }
}
