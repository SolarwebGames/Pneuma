using SolarWeb.Pneuma.Data;
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Grid
{
  public class TopologyBuffer : IDisposable
  {
    /// <summary>
    /// Solid conductance (W/K) straight across each cell's building, k·A/t over one 2.5 m² cell side.
    /// Link walks sum its reciprocal in series; a cell with no solid in it breaks the path.
    /// </summary>
    public NativeArray<float> CellThermalConductivity;

    /// <summary>Heat capacity (J/K) of the buildings in each cell — a wall's mass, or a room's furniture.</summary>
    public NativeArray<float> CellThermalCapacity;

    /// <summary>Film conductance (W/K at one atmosphere) between each cell's buildings and the air around them.</summary>
    public NativeArray<float> CellStructuralConductance;
    public NativeArray<float> CellGasPermeability;
    public NativeArray<float> CellFlowArea;
    public NativeArray<float> CellMaxPressureDeltaKpa;
    public NativeArray<float> CellMinColDia;
    public NativeArray<float> CellMaxColDia;
    public NativeArray<float> CellPumpRate;
    public NativeArray<float> CellPumpPowerW;
    public NativeArray<float> CellPumpMaxHeadKpa;
    public NativeArray<sbyte> CellFlowDirX;
    public NativeArray<sbyte> CellFlowDirZ;
    public NativeArray<byte> CellFlags; // bit0=isBarrier, bit2=hasBuilding, bit3=isSimulated

    public NativeArray<float> CellTopPermeability;

    /// <summary>Solid conductance (W/K) through the roof slab over each cell.</summary>
    public NativeArray<float> CellTopConductivity;
    public NativeArray<float> CellBottomPermeability;

    /// <summary>Solid conductance (W/K) through the floor slab under each cell, down into whatever supports it.</summary>
    public NativeArray<float> CellBottomConductivity;

    /// <summary>
    /// Per-cell radiative emissivity of the roof and floor surfaces, aggregated into
    /// FaceRadiativeConductivity for the roof/floor faces to the environment. Without these a
    /// room can only shed heat by conduction and never radiates to the sky or to space.
    /// </summary>
    public NativeArray<float> CellTopRadiativeConductivity;
    public NativeArray<float> CellBottomRadiativeConductivity;

    /// <summary>Maximum pressure differential (kPa) the roof and floor slabs over and under each cell can withstand.</summary>
    public NativeArray<float> CellTopMaxPressureDeltaKpa;
    public NativeArray<float> CellBottomMaxPressureDeltaKpa;

    /// <summary>Heat capacity (J/K) of the roof and floor slabs over and under each cell — the bulk of a room's shell.</summary>
    public NativeArray<float> CellTopCapacity;
    public NativeArray<float> CellBottomCapacity;

    /// <summary>
    /// Emissivity of the building filling each cell. A wall radiates from its outer face when a
    /// horizontal face's link walk ends outdoors, so its material decides how fast it sheds heat there.
    /// </summary>
    public NativeArray<float> CellRadiativeConductivity;

    public NativeArray<int> FaceLinkOffsets;
    public NativeArray<int> FaceLinkCounts;
    public NativeArray<int> FaceLinkWorldStart;
    public NativeArray<int3> FaceLinkDirection;

    public void Initialize(int worldCellCount, int stride, int faceStride, int linkCount)
    {
      CellThermalConductivity.Resize(worldCellCount);
      CellThermalCapacity.Resize(worldCellCount);
      CellStructuralConductance.Resize(worldCellCount);
      CellGasPermeability.Resize(worldCellCount);
      CellFlowArea.Resize(worldCellCount);
      CellMaxPressureDeltaKpa.Resize(worldCellCount);
      CellMinColDia.Resize(worldCellCount);
      CellMaxColDia.Resize(worldCellCount);
      CellPumpRate.Resize(worldCellCount);
      CellPumpPowerW.Resize(worldCellCount);
      CellPumpMaxHeadKpa.Resize(worldCellCount);
      CellFlowDirX.Resize(worldCellCount);
      CellFlowDirZ.Resize(worldCellCount);
      CellFlags.Resize(worldCellCount);

      CellTopPermeability.Resize(worldCellCount);
      CellTopConductivity.Resize(worldCellCount);
      CellBottomPermeability.Resize(worldCellCount);
      CellBottomConductivity.Resize(worldCellCount);
      CellTopRadiativeConductivity.Resize(worldCellCount);
      CellBottomRadiativeConductivity.Resize(worldCellCount);
      CellTopMaxPressureDeltaKpa.Resize(worldCellCount);
      CellBottomMaxPressureDeltaKpa.Resize(worldCellCount);
      CellTopCapacity.Resize(worldCellCount);
      CellBottomCapacity.Resize(worldCellCount);
      CellRadiativeConductivity.Resize(worldCellCount);

      FaceLinkOffsets.Resize(faceStride);
      FaceLinkCounts.Resize(faceStride);
      FaceLinkWorldStart.Resize(linkCount);
      FaceLinkDirection.Resize(linkCount);
    }

    public void Dispose()
    {
      CellThermalConductivity.SafeDispose();
      CellThermalCapacity.SafeDispose();
      CellStructuralConductance.SafeDispose();
      CellGasPermeability.SafeDispose();
      CellFlowArea.SafeDispose();
      CellMaxPressureDeltaKpa.SafeDispose();
      CellMinColDia.SafeDispose();
      CellMaxColDia.SafeDispose();
      CellPumpRate.SafeDispose();
      CellPumpPowerW.SafeDispose();
      CellPumpMaxHeadKpa.SafeDispose();
      CellFlowDirX.SafeDispose();
      CellFlowDirZ.SafeDispose();
      CellFlags.SafeDispose();

      CellTopPermeability.SafeDispose();
      CellTopConductivity.SafeDispose();
      CellBottomPermeability.SafeDispose();
      CellBottomConductivity.SafeDispose();
      CellTopRadiativeConductivity.SafeDispose();
      CellBottomRadiativeConductivity.SafeDispose();
      CellTopMaxPressureDeltaKpa.SafeDispose();
      CellBottomMaxPressureDeltaKpa.SafeDispose();
      CellTopCapacity.SafeDispose();
      CellBottomCapacity.SafeDispose();
      CellRadiativeConductivity.SafeDispose();

      FaceLinkOffsets.SafeDispose();
      FaceLinkCounts.SafeDispose();
      FaceLinkWorldStart.SafeDispose();
      FaceLinkDirection.SafeDispose();
    }
  }
}
