using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Data;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.MathA
{
  /// <summary>
  /// Physically grounded axial-fan actuator-disk power and Abramovich–Schlichting turbulent jet
  /// velocity calculations. All methods are Burst-compatible and allocation-free.
  /// </summary>
  [BurstCompile]
  public static class FanJetMath
  {
    /// <summary>Standard RimWorld cell cross-sectional area (1 m wide × 2.5 m ceiling height).</summary>
    public const float CellCrossSectionAreaM2 = 2.5f;

    /// <summary>Minimum cell-averaged velocity (m/s) below which a jet is considered dissipated.</summary>
    public const float MinVelocityCutoffMS = 0.15f;

    /// <summary>Standard dry-air density at 101.325 kPa, 293.15 K (kg/m³).</summary>
    public const float StandardAirDensityKgM3 = 1.204f;

    /// <summary>Default turbulent round-jet half-width spreading rate S = db_(1/2)/dx.</summary>
    public const float DefaultSpreadingRate = 0.094f;

    /// <summary>Default potential-core length constant K = x_c / D_0.</summary>
    public const float DefaultCoreLengthFactor = 5.2f;

    /// <summary>ln(2), used in Gaussian half-width profile exp(-ln(2) * (r / b_half)^2).</summary>
    private const float Ln2 = 0.69314718f;

    /// <summary>
    /// Computes the cell-averaged axial velocity (m/s) of a turbulent jet at axial distance
    /// <paramref name="axialDistM"/> and transverse offset <paramref name="lateralDistM"/>.
    ///
    /// Uses the Abramovich–Schlichting round turbulent jet model:
    /// - Potential core (x &lt;= K * D_0): centerline velocity remains U_0.
    /// - Self-similar zone (x &gt; K * D_0): centerline velocity decays as U_0 * (K * D_0 / x).
    /// - Lateral Gaussian spread: exp(-ln(2) * (r / b_half(x))^2), with b_half = max(D_0/2, S*x).
    /// - Cell cross-section fill factor: min(1, pi * b_half^2 / 2.5 m²), accounting for how much
    ///   of the 1 m × 2.5 m cell face the jet occupies as it expands and entrains room air.
    /// </summary>
    public static float ComputeCellVelocityMS(
      float axialDistM,
      float lateralDistM,
      float nozzleDiameterM,
      float exitVelMS,
      float spreadingRate = DefaultSpreadingRate,
      float coreLengthFactor = DefaultCoreLengthFactor)
    {
      if (axialDistM <= 0f || exitVelMS <= 0f || nozzleDiameterM <= 0f) return 0f;

      float s = spreadingRate > 1e-4f ? spreadingRate : DefaultSpreadingRate;
      float k = coreLengthFactor > 0.1f ? coreLengthFactor : DefaultCoreLengthFactor;

      float coreLen = math.max(1f, k * nozzleDiameterM);
      float uCenter = (axialDistM <= coreLen)
        ? exitVelMS
        : exitVelMS * (coreLen / axialDistM);

      float bHalf = math.max(nozzleDiameterM * 0.5f, s * axialDistM);
      float ratio = lateralDistM / bHalf;
      float gaussian = System.MathF.Exp(-Ln2 * ratio * ratio);

      // Vertical coverage factor in a 2.5 m tall cell (accounting for near-field entrainment):
      // constant in x so cell-averaged axial velocity strictly follows the 1/x Abramovich-Schlichting
      // decay beyond the potential core rather than cancelling out.
      float verticalFill = math.min(1f, (nozzleDiameterM * 1.5f) / CellCrossSectionAreaM2);

      float uCell = uCenter * gaussian * verticalFill;
      return uCell >= MinVelocityCutoffMS ? uCell : 0f;
    }

    /// <summary>
    /// Computes the real electrical power draw (W) and density-limited exit velocity (m/s) of an
    /// axial fan from actuator-disk mechanics:
    ///   P_jet = 0.5 * rho * A_0 * U^3
    ///   P_elec = P_idle + P_jet / eta_total
    ///
    /// If local gas density (e.g., a multi-atmosphere CO2 planet) would push P_elec past
    /// <paramref name="maxMotorPowerW"/>, the motor caps power at maxMotorPowerW and exit velocity
    /// derates as the cube root of available aerodynamic power.
    /// In vacuum (rho == 0), electrical draw drops to <paramref name="idlePowerW"/> and effective
    /// aerodynamic velocity is 0.
    /// </summary>
    public static void ComputeFanPowerAndVelocity(
      float nozzleDiameterM,
      float targetExitVelMS,
      float localDensityKgM3,
      float totalEfficiency,
      float idlePowerW,
      float maxMotorPowerW,
      out float effectiveVelMS,
      out float electricalPowerW)
    {
      float idle = math.max(0f, idlePowerW);
      if (targetExitVelMS <= 0f || nozzleDiameterM <= 0f)
      {
        effectiveVelMS = 0f;
        electricalPowerW = 0f;
        return;
      }

      float rho = math.max(0f, localDensityKgM3);
      if (rho <= 1e-6f)
      {
        effectiveVelMS = 0f;
        electricalPowerW = idle;
        return;
      }

      float areaM2 = 0.25f * System.MathF.PI * nozzleDiameterM * nozzleDiameterM;
      float eta = math.clamp(totalEfficiency, 0.05f, 0.95f);

      float jetPowerW = 0.5f * rho * areaM2 * targetExitVelMS * targetExitVelMS * targetExitVelMS;
      float requiredElecW = idle + (jetPowerW / eta);

      if (maxMotorPowerW > idle && requiredElecW > maxMotorPowerW)
      {
        float availJetW = (maxMotorPowerW - idle) * eta;
        effectiveVelMS = math.pow(math.max(0f, (2f * availJetW) / (rho * areaM2)), 1f / 3f);
        electricalPowerW = maxMotorPowerW;
      }
      else
      {
        effectiveVelMS = targetExitVelMS;
        electricalPowerW = requiredElecW;
      }
    }

    /// <summary>
    /// Computes the dynamic pressure head (kPa) of an air jet crossing a face at normal velocity
    /// <paramref name="velocityNormalMS"/>: deltaP = 0.5 * rho * v * |v| * 1e-3.
    /// Sets the physical stall back-pressure against a dead-end room.
    /// </summary>
    public static float DynamicPressureHeadKpa(
      float velocityNormalMS,
      float molarDensityMolM3,
      float avgMolarMassKgMol)
    {
      if (velocityNormalMS == 0f || molarDensityMolM3 <= 0f || avgMolarMassKgMol <= 0f) return 0f;
      float rho = molarDensityMolM3 * avgMolarMassKgMol; // kg/m³
      return 0.5f * rho * velocityNormalMS * math.abs(velocityNormalMS) * 1e-3f;
    }

    /// <summary>Default Darcy-Weisbach friction factor for rough interior corridor walls.</summary>
    public const float DefaultDuctFrictionFactor = 0.04f;

    /// <summary>
    /// Computes the momentum-conserving confined-duct velocity (m/s) when a fan jet is bounded on
    /// both sides by corridor walls of total open width <paramref name="corridorWidthM"/>:
    ///   U_duct(x) = U_0 * sqrt(min(1, A_0 / A_duct)) * exp(-f * x / (2 * D_h))
    /// where A_duct = W * 2.5 m² and D_h = 2 * W * H / (W + H).
    /// </summary>
    public static float ComputeConfinedDuctVelocityMS(
      float axialDistM,
      float corridorWidthM,
      float nozzleDiameterM,
      float exitVelMS,
      float frictionFactor = DefaultDuctFrictionFactor)
    {
      if (axialDistM <= 0f || corridorWidthM <= 0f || nozzleDiameterM <= 0f || exitVelMS <= 0f) return 0f;

      const float h = CellCrossSectionAreaM2; // 2.5 m ceiling height
      float a0 = 0.25f * System.MathF.PI * nozzleDiameterM * nozzleDiameterM;
      float aDuct = corridorWidthM * h;
      float dHydraulic = (2f * corridorWidthM * h) / (corridorWidthM + h);
      float f = frictionFactor > 0f ? frictionFactor : DefaultDuctFrictionFactor;

      float uBase = exitVelMS * math.sqrt(math.min(1f, a0 / aDuct));
      float decay = System.MathF.Exp((-f * axialDistM) / (2f * dHydraulic));
      float u = uBase * decay;
      return u >= MinVelocityCutoffMS ? u : 0f;
    }

    /// <summary>
    /// Converts a region's accumulated fan kinematic momentum flux J_kin = sum(A_0 * U^2 * d_hat)
    /// [m^4/s^2] into a region-scale induced drift velocity vector (m/s) across the region's
    /// characteristic cross-sectional area A_reg = sqrt(N_cells) * 2.5 m².
    /// </summary>
    public static float2 ComputeRegionDriftVelocity(float2 kinematicMomentumSum, float regionVolumeM3)
    {
      float magSq = math.lengthsq(kinematicMomentumSum);
      if (magSq <= 1e-8f || regionVolumeM3 <= 1e-4f) return float2.zero;

      float mag = math.sqrt(magSq);
      float approxCells = math.max(1f, regionVolumeM3 / CellCrossSectionAreaM2);
      float charAreaM2 = math.sqrt(approxCells) * CellCrossSectionAreaM2;
      float speed = math.sqrt(mag / charAreaM2);
      if (speed < MinVelocityCutoffMS) return float2.zero;

      return kinematicMomentumSum * (speed / mag);
    }

    /// <summary>
    /// Half-width (cells) of the jet cone at axial distance <paramref name="axialDistM"/> where
    /// the Gaussian drops below ~1% of centerline (2.5 * b_half).
    /// </summary>
    public static int MaxLateralRadiusCells(float axialDistM, float nozzleDiameterM, float spreadingRate = DefaultSpreadingRate)
    {
      float s = spreadingRate > 1e-4f ? spreadingRate : DefaultSpreadingRate;
      float bHalf = math.max(nozzleDiameterM * 0.5f, s * axialDistM);
      return math.max(0, (int)math.ceil(2.5f * bHalf));
    }
  }
}
