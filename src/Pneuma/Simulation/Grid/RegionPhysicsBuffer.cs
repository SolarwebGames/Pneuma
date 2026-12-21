using SolarWeb.Pneuma.Data;
using System;
using Unity.Collections;

public class RegionPhysicsBuffer : IDisposable
{
  public NativeArray<float> RegionVolumes;
  public NativeArray<float> TemperatureK;
  public NativeArray<float> PreviousTemperatureK;
  public NativeArray<float> RoomCurrentTemperatureK;
  public NativeArray<float> AverageMolarMass;
  public NativeArray<float> MolarFractions; // (GasCount * RegionStride)
  public NativeArray<float> SpeedOfSound;
  public NativeArray<float> InvVolConst;
  public NativeArray<float> TFactor;
  public NativeArray<float> MixtureMolarCp;
  public NativeArray<float> MixtureThermalConductivity;

  /// <summary>
  /// Heat capacity (J/K) of the liquid and solid a region holds. They share the gas node's
  /// temperature, so ThermalMath.GetRegionThermalCapacity adds this to the gas capacity.
  /// Recomputed every tick by SyncAndPrecomputeRegions.
  /// </summary>
  public NativeArray<float> CondensedHeatCapacity;

  /// <summary>
  /// Volume (m^3) the region's liquid occupies. The gas has the rest (LiquidMath.GasVolume), so
  /// pressure rises as liquid fills a region. Recomputed every tick by SyncAndPrecomputeRegions.
  /// </summary>
  public NativeArray<float> LiquidVolumeM3;

  /// <summary>
  /// Volume (m³) of a region's solid condensate — ice. Takes room from the gas like the liquid, and
  /// with it sets the region's condensed level (LiquidMath.CondensedLevel); it does not flow.
  /// </summary>
  public NativeArray<float> SolidVolumeM3;

  /// <summary>
  /// Per region, heat (J) the gas node's float temperature could not represent on its last apply;
  /// added to the next one (ThermalMath.ApplyHeat with a carry). Keeps slow heat flows into
  /// large-capacity regions from rounding away.
  /// </summary>
  public NativeArray<float> GasHeatCarryJ;

  /// <summary>
  /// Per region, the net moles (µmol) ApplyRegionAdvectiveThermal last priced the gas temperature
  /// at beyond TotalUMoles, i.e. its static faces' net inflow, and the AtmosphereGrid.AdvectionStamp
  /// of the tick it did so. ApplyDynamicAdvectiveThermal continues from that count, so heat over both
  /// kinds of face lands on one consistent capacity; a stale stamp means the static job skipped the
  /// region this tick and priced nothing.
  /// </summary>
  public NativeArray<float> AdvectedNetUMoles;
  public NativeArray<int> AdvectedNetStamp;

  /// <summary>Heat (J) owed to the gas node by condensed-phase transport; applied and zeroed by ApplyConservativeRegionFlux.</summary>
  public NativeArray<float> PendingCondensedHeatJ;
  /// <summary>Capacity (J/K) of condensed phase arriving this tick; applied and zeroed with PendingCondensedHeatJ.</summary>
  public NativeArray<float> PendingCondensedArrivingJK;
  /// <summary>Net change (J/K) in condensed capacity from this tick's transport; folded into CondensedHeatCapacity on apply.</summary>
  public NativeArray<float> PendingCondensedCapacityDeltaJK;
  /// <summary>Diagnostic, J per tick: work done pushing liquid into the region against a higher pressure.</summary>
  public NativeArray<float> LiquidPumpWorkJ;
  public NativeArray<float> EnclosingThermalCapacity;
  public NativeArray<float> EnclosingTemperatureK;
  public NativeArray<float> PreviousEnclosingTemperatureK;
  public NativeArray<float> EnclosingThermalConductance; // W/K, gas↔structure interface
  public NativeArray<float> EnclosingGasHeatFlux;        // transient, J per tick

  public NativeArray<float> InternalMassThermalCapacity;
  public NativeArray<float> InternalMassTemperatureK;
  public NativeArray<float> PreviousInternalMassTemperatureK;
  public NativeArray<float> InternalMassThermalConductance; // W/K, gas↔mass interface
  public NativeArray<float> InternalMassGasHeatFlux;        // transient, J per tick

  /// <summary>
  /// Derived, never saved: the temperature a pawn, plant or item in the region feels, its air and
  /// surfaces blended by ThermalMath.OperativeTemperatureK. Refilled by ComputeOperativeTemperature
  /// before the danger scan and the room aggregation read it. Devices that measure the air read
  /// TemperatureK.
  /// </summary>
  public NativeArray<float> OperativeTemperatureK;

  /// <summary>
  /// Derived per-region cell-averaged fan airspeed (m/s), populated by FanJetFieldManager.
  /// Scales forced-convection surface films and operative temperature convective share.
  /// </summary>
  public NativeArray<float> MeanAirSpeedMS;

  // Advective heat terms, split out per region so the heat budget can attribute a tick instead of
  // lumping everything transport did into one residual. All transient, J per tick, overwritten by
  // ApplyRegionAdvectiveThermal / ApplyDynamicAdvectiveThermal each tick they touch a region.
  public NativeArray<float> AdvectiveEnthalpyJoules;
  public NativeArray<float> FlowWorkJoules;
  public NativeArray<float> PumpWorkJoules;

  public NativeArray<float> MaxPressureKpa;

  /// <summary>
  /// 1 where the region's liquid is a settled pool rather than dispersed through its gas: a tank or
  /// other vessel whose outlets draw from the gas space above the liquid. Bulk gas leaving such a
  /// region carries only spray (AccumulateRegionDiffusionFlux.PoolSprayMolPerGasMol), not a share of
  /// the pool. 0 everywhere else — pipes and rooms, where condensate is carried along with the flow,
  /// which is what lets a refrigerant loop move liquid through an expansion valve. Set by the host
  /// when it builds a vessel's region; cleared whenever a slot is reused.
  /// </summary>
  public NativeArray<byte> RetainsLiquidPool;

  /// <summary>
  /// Per region, 1 where condensed matter is settled: puddles and ice lying in a room. It leaves only
  /// by phase change (or through the host's things), never by riding the air or flowing to another
  /// region. Rooms are several regions exchanging air every tick, and treating their water and ice as
  /// an aerosol smeared one melting ice chunk across every region of the room and through its doors.
  /// </summary>
  public NativeArray<byte> SettledCondensate;

  /// <summary>
  /// Per region, 1 where the region can flood: a room whose liquid, once deeper than a puddle
  /// (LiquidMath.MinFloodFlowDepthM), flows across its faces to other floodable regions and to a
  /// submerged sentinel, driven by the pressure at the floor (gas pressure plus the liquid's head).
  /// Below that depth the liquid stays settled (see SettledCondensate). Set by the host for map
  /// rooms; inherited by dynamic regions split from them.
  /// </summary>
  public NativeArray<byte> Floodable;

  public NativeArray<bool> IsHighGradient;

  public void Initialize(int gasCount, int stride)
  {
    RegionVolumes.Resize(stride);
    TemperatureK.Resize(stride);
    PreviousTemperatureK.Resize(stride);
    RoomCurrentTemperatureK.Resize(stride);
    AverageMolarMass.Resize(stride);
    MolarFractions.Resize(stride * gasCount);
    IsHighGradient.Resize(stride);
    SpeedOfSound.Resize(stride);
    InvVolConst.Resize(stride);
    TFactor.Resize(stride);
    MixtureMolarCp.Resize(stride);
    MixtureThermalConductivity.Resize(stride);
    CondensedHeatCapacity.Resize(stride);
    LiquidVolumeM3.Resize(stride);
    SolidVolumeM3.Resize(stride);
    PendingCondensedHeatJ.Resize(stride);
    GasHeatCarryJ.Resize(stride);
    AdvectedNetUMoles.Resize(stride);
    AdvectedNetStamp.Resize(stride);
    PendingCondensedArrivingJK.Resize(stride);
    PendingCondensedCapacityDeltaJK.Resize(stride);
    LiquidPumpWorkJ.Resize(stride);

    EnclosingThermalCapacity.Resize(stride);
    EnclosingTemperatureK.Resize(stride);
    PreviousEnclosingTemperatureK.Resize(stride);
    EnclosingThermalConductance.Resize(stride);
    EnclosingGasHeatFlux.Resize(stride);

    InternalMassThermalCapacity.Resize(stride);
    InternalMassTemperatureK.Resize(stride);
    PreviousInternalMassTemperatureK.Resize(stride);
    InternalMassThermalConductance.Resize(stride);
    InternalMassGasHeatFlux.Resize(stride);
    OperativeTemperatureK.Resize(stride);
    MeanAirSpeedMS.Resize(stride);

    AdvectiveEnthalpyJoules.Resize(stride);
    FlowWorkJoules.Resize(stride);
    PumpWorkJoules.Resize(stride);

    MaxPressureKpa.Resize(stride);
    RetainsLiquidPool.Resize(stride);
    SettledCondensate.Resize(stride);
    Floodable.Resize(stride);
  }

  public void Dispose()
  {
    RegionVolumes.SafeDispose();
    TemperatureK.SafeDispose();
    PreviousTemperatureK.SafeDispose();
    RoomCurrentTemperatureK.SafeDispose();
    AverageMolarMass.SafeDispose();
    MolarFractions.SafeDispose();
    IsHighGradient.SafeDispose();
    SpeedOfSound.SafeDispose();
    InvVolConst.SafeDispose();
    TFactor.SafeDispose();
    MixtureMolarCp.SafeDispose();
    MixtureThermalConductivity.SafeDispose();
    CondensedHeatCapacity.SafeDispose();
    LiquidVolumeM3.SafeDispose();
    SolidVolumeM3.SafeDispose();
    PendingCondensedHeatJ.SafeDispose();
    GasHeatCarryJ.SafeDispose();
    AdvectedNetUMoles.SafeDispose();
    AdvectedNetStamp.SafeDispose();
    PendingCondensedArrivingJK.SafeDispose();
    PendingCondensedCapacityDeltaJK.SafeDispose();
    LiquidPumpWorkJ.SafeDispose();

    EnclosingThermalCapacity.SafeDispose();
    EnclosingTemperatureK.SafeDispose();
    PreviousEnclosingTemperatureK.SafeDispose();
    EnclosingThermalConductance.SafeDispose();
    EnclosingGasHeatFlux.SafeDispose();

    InternalMassThermalCapacity.SafeDispose();
    InternalMassTemperatureK.SafeDispose();
    PreviousInternalMassTemperatureK.SafeDispose();
    InternalMassThermalConductance.SafeDispose();
    InternalMassGasHeatFlux.SafeDispose();
    OperativeTemperatureK.SafeDispose();
    MeanAirSpeedMS.SafeDispose();

    AdvectiveEnthalpyJoules.SafeDispose();
    FlowWorkJoules.SafeDispose();
    PumpWorkJoules.SafeDispose();

    MaxPressureKpa.SafeDispose();
    RetainsLiquidPool.SafeDispose();
    SettledCondensate.SafeDispose();
    Floodable.SafeDispose();
  }
}