using NUnit.Framework;
using SolarWeb.Pneuma.Jobs.Diffusion;
using SolarWeb.Pneuma.Jobs.Sync;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  [TestFixture]
  public class RoofPressureRatingTests
  {
    private const int WorldCellCount = 4;
    private const int SimRegionCount = 1;
    private const int SentinelRegionIndex = 10;
    private const int DynamicRegionPoolStart = 5;

    [Test]
    public void MixedRoofMaterials_RoomMinPressureRatingReflectsWeakestRoofTile()
    {
      using var env = CreateThreeCellRoomEnvironment(
        topRatings: new[] { 1200f, 100f, 1200f, 1200f },
        bottomRatings: new[] { 5000f, 5000f, 5000f, 5000f },
        wallRating: 150f);

      env.RunRecomputeAndAggregate();

      Assert.AreEqual(100f, env.FaceMaxPressureDeltaKpa[0], 0.01f, "Roof face should take minimum of constituent cell ratings.");
      Assert.AreEqual(100f, env.RoomMinPressureRating[0], 0.01f, "Room hull strength should be constrained by weakest roof tile.");
    }

    [Test]
    public void WeakFloor_RoomMinPressureRatingReflectsFloor()
    {
      using var env = CreateThreeCellRoomEnvironment(
        topRatings: new[] { 1200f, 1200f, 1200f, 1200f },
        bottomRatings: new[] { 5000f, 50f, 5000f, 5000f },
        wallRating: 150f);

      env.RunRecomputeAndAggregate();

      Assert.AreEqual(50f, env.FaceMaxPressureDeltaKpa[1], 0.01f, "Floor face should take minimum of constituent cell ratings.");
      Assert.AreEqual(50f, env.RoomMinPressureRating[0], 0.01f, "Room hull strength should be constrained by weakest floor tile.");
    }

    [Test]
    public void SplitDynamicCell_ExcludedFromParentRoofFaceRating()
    {
      using var env = CreateThreeCellRoomEnvironment(
        topRatings: new[] { 1200f, 100f, 1200f, 1200f },
        bottomRatings: new[] { 5000f, 5000f, 5000f, 5000f },
        wallRating: 150f);

      // Cell 1 (the 100 kPa tile) splits out into a dynamic region.
      env.WorldToRegionIndex[1] = DynamicRegionPoolStart;

      env.RunRecomputeAndAggregate();

      Assert.AreEqual(1200f, env.FaceMaxPressureDeltaKpa[0], 0.01f, "Split dynamic cell must not be counted in parent roof face.");
      Assert.AreEqual(150f, env.RoomMinPressureRating[0], 0.01f, "Room hull strength should now be limited by the 150 kPa wall.");
    }

    private static TestEnv CreateThreeCellRoomEnvironment(float[] topRatings, float[] bottomRatings, float wallRating)
    {
      return new TestEnv(topRatings, bottomRatings, wallRating);
    }

    private sealed class TestEnv : System.IDisposable
    {
      public NativeArray<int> DirtyFaceIndices;
      public NativeArray<float> CellThermalConductivity;
      public NativeArray<float> CellGasPermeability;
      public NativeArray<float> CellMaxPressureDeltaKpa;
      public NativeArray<float> CellMinColDia;
      public NativeArray<float> CellMaxColDia;
      public NativeArray<float> CellPumpRate;
      public NativeArray<sbyte> CellFlowDirX;
      public NativeArray<sbyte> CellFlowDirZ;
      public NativeArray<byte> CellFlags;
      public NativeArray<float> CellRadiativeConductivity;

      public NativeArray<float> CellTopPermeability;
      public NativeArray<float> CellTopConductivity;
      public NativeArray<float> CellBottomPermeability;
      public NativeArray<float> CellBottomConductivity;
      public NativeArray<float> CellTopRadiativeConductivity;
      public NativeArray<float> CellBottomRadiativeConductivity;
      public NativeArray<float> CellTopMaxPressureDeltaKpa;
      public NativeArray<float> CellBottomMaxPressureDeltaKpa;

      public NativeArray<int> WorldToRegionIndex;
      public NativeArray<int> SimToWorldIndex;
      public NativeArray<int> FaceLinkOffsets;
      public NativeArray<int> FaceLinkCounts;
      public NativeArray<int> FaceLinkWorldStart;
      public NativeArray<int3> FaceLinkDirection;

      public NativeArray<byte> FaceType;
      public NativeArray<int> RegionFaceToCellOffsets;
      public NativeArray<int> RegionFaceToCellCounts;
      public NativeArray<int> RegionFaceToCellSimA;

      public NativeArray<float> FaceGasPermeability;
      public NativeArray<float> FaceThermalConductivity;
      public NativeArray<float> FaceRadiativeConductivity;
      public NativeArray<float> FaceSurfaceArea;
      public NativeArray<float> FaceMaxPressureDeltaKpa;
      public NativeArray<float> MinCollisionDiameter;
      public NativeArray<float> MaxCollisionDiameter;
      public NativeArray<float> FaceActivePumpRate;
      public NativeArray<sbyte> FaceFlowDirection;

      public NativeArray<int> FaceRegionA;
      public NativeArray<int> FaceRegionB;
      public NativeArray<int> RegionToRoomIndex;
      public NativeArray<float> RegionVolumes;
      public NativeArray<float> RegionPressureKpa;
      public NativeArray<float> RegionTemperatureK;
      public NativeArray<float> RegionRoomTempDeltas;
      public NativeArray<float> RoomWeightedPressure;
      public NativeArray<float> RoomWeightedTemperature;
      public NativeArray<float> RoomTotalVolume;
      public NativeArray<float> RoomWeightedTempDelta;
      public NativeArray<float> RoomMinPressureRating;
      public NativeArray<float> RoomMaxCurrentDeltaP;

      public TestEnv(float[] topRatings, float[] bottomRatings, float wallRating)
      {
        // Faces: 0 = Roof (type 1), 1 = Floor (type 2), 2 = Wall (type 0, pre-rated)
        DirtyFaceIndices = new NativeArray<int>(new[] { 0, 1 }, Allocator.TempJob);

        CellThermalConductivity = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellGasPermeability = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellMaxPressureDeltaKpa = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellMinColDia = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellMaxColDia = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellPumpRate = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellFlowDirX = new NativeArray<sbyte>(WorldCellCount, Allocator.TempJob);
        CellFlowDirZ = new NativeArray<sbyte>(WorldCellCount, Allocator.TempJob);
        CellFlags = new NativeArray<byte>(WorldCellCount, Allocator.TempJob);
        CellRadiativeConductivity = new NativeArray<float>(WorldCellCount, Allocator.TempJob);

        CellTopPermeability = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellTopConductivity = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellBottomPermeability = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellBottomConductivity = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellTopRadiativeConductivity = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellBottomRadiativeConductivity = new NativeArray<float>(WorldCellCount, Allocator.TempJob);
        CellTopMaxPressureDeltaKpa = new NativeArray<float>(topRatings, Allocator.TempJob);
        CellBottomMaxPressureDeltaKpa = new NativeArray<float>(bottomRatings, Allocator.TempJob);

        WorldToRegionIndex = new NativeArray<int>(new[] { 0, 0, 0, SentinelRegionIndex }, Allocator.TempJob);
        SimToWorldIndex = new NativeArray<int>(new[] { 0, 1, 2 }, Allocator.TempJob);
        FaceLinkOffsets = new NativeArray<int>(3, Allocator.TempJob);
        FaceLinkCounts = new NativeArray<int>(3, Allocator.TempJob);
        FaceLinkWorldStart = new NativeArray<int>(0, Allocator.TempJob);
        FaceLinkDirection = new NativeArray<int3>(0, Allocator.TempJob);

        FaceType = new NativeArray<byte>(new byte[] { 1, 2, 0 }, Allocator.TempJob);
        RegionFaceToCellOffsets = new NativeArray<int>(new[] { 0, 3, 0 }, Allocator.TempJob);
        RegionFaceToCellCounts = new NativeArray<int>(new[] { 3, 3, 0 }, Allocator.TempJob);
        RegionFaceToCellSimA = new NativeArray<int>(new[] { 0, 1, 2, 0, 1, 2 }, Allocator.TempJob);

        FaceGasPermeability = new NativeArray<float>(3, Allocator.TempJob);
        FaceThermalConductivity = new NativeArray<float>(3, Allocator.TempJob);
        FaceRadiativeConductivity = new NativeArray<float>(3, Allocator.TempJob);
        FaceSurfaceArea = new NativeArray<float>(3, Allocator.TempJob);
        FaceMaxPressureDeltaKpa = new NativeArray<float>(new[] { float.MaxValue, float.MaxValue, wallRating }, Allocator.TempJob);
        MinCollisionDiameter = new NativeArray<float>(3, Allocator.TempJob);
        MaxCollisionDiameter = new NativeArray<float>(3, Allocator.TempJob);
        FaceActivePumpRate = new NativeArray<float>(3, Allocator.TempJob);
        FaceFlowDirection = new NativeArray<sbyte>(3, Allocator.TempJob);

        FaceRegionA = new NativeArray<int>(new[] { 0, 0, 0 }, Allocator.TempJob);
        FaceRegionB = new NativeArray<int>(new[] { SentinelRegionIndex, SentinelRegionIndex, SentinelRegionIndex }, Allocator.TempJob);

        RegionToRoomIndex = new NativeArray<int>(SentinelRegionIndex + 1, Allocator.TempJob);
        RegionToRoomIndex[0] = 0;
        RegionVolumes = new NativeArray<float>(SentinelRegionIndex + 1, Allocator.TempJob);
        RegionVolumes[0] = 15f;
        RegionPressureKpa = new NativeArray<float>(SentinelRegionIndex + 1, Allocator.TempJob);
        RegionPressureKpa[0] = 101.325f;
        RegionTemperatureK = new NativeArray<float>(SentinelRegionIndex + 1, Allocator.TempJob);
        RegionTemperatureK[0] = 293.15f;
        RegionRoomTempDeltas = new NativeArray<float>(SentinelRegionIndex + 1, Allocator.TempJob);

        RoomWeightedPressure = new NativeArray<float>(1, Allocator.TempJob);
        RoomWeightedTemperature = new NativeArray<float>(1, Allocator.TempJob);
        RoomTotalVolume = new NativeArray<float>(1, Allocator.TempJob);
        RoomWeightedTempDelta = new NativeArray<float>(1, Allocator.TempJob);
        RoomMinPressureRating = new NativeArray<float>(1, Allocator.TempJob);
        RoomMaxCurrentDeltaP = new NativeArray<float>(1, Allocator.TempJob);
      }

      public void RunRecomputeAndAggregate()
      {
        new RecomputeDirtyFaceMetrics
        {
          DirtyFaceIndices = DirtyFaceIndices,
          CellThermalConductivity = CellThermalConductivity,
          CellGasPermeability = CellGasPermeability,
          CellMaxPressureDeltaKpa = CellMaxPressureDeltaKpa,
          CellMinColDia = CellMinColDia,
          CellMaxColDia = CellMaxColDia,
          CellPumpRate = CellPumpRate,
          CellFlowDirX = CellFlowDirX,
          CellFlowDirZ = CellFlowDirZ,
          CellFlags = CellFlags,
          CellRadiativeConductivity = CellRadiativeConductivity,
          CellTopPermeability = CellTopPermeability,
          CellTopConductivity = CellTopConductivity,
          CellBottomPermeability = CellBottomPermeability,
          CellBottomConductivity = CellBottomConductivity,
          CellTopRadiativeConductivity = CellTopRadiativeConductivity,
          CellBottomRadiativeConductivity = CellBottomRadiativeConductivity,
          CellTopMaxPressureDeltaKpa = CellTopMaxPressureDeltaKpa,
          CellBottomMaxPressureDeltaKpa = CellBottomMaxPressureDeltaKpa,
          WorldToRegionIndex = WorldToRegionIndex,
          SimToWorldIndex = SimToWorldIndex,
          FaceLinkOffsets = FaceLinkOffsets,
          FaceLinkCounts = FaceLinkCounts,
          FaceLinkWorldStart = FaceLinkWorldStart,
          FaceLinkDirection = FaceLinkDirection,
          FaceType = FaceType,
          RegionFaceToCellOffsets = RegionFaceToCellOffsets,
          RegionFaceToCellCounts = RegionFaceToCellCounts,
          RegionFaceToCellSimA = RegionFaceToCellSimA,
          MapWidth = 2,
          MapHeight = 2,
          SentinelRegionIndex = SentinelRegionIndex,
          DynamicRegionPoolStart = DynamicRegionPoolStart,
          FaceGasPermeability = FaceGasPermeability,
          FaceThermalConductivity = FaceThermalConductivity,
          FaceRadiativeConductivity = FaceRadiativeConductivity,
          FaceSurfaceArea = FaceSurfaceArea,
          FaceMaxPressureDeltaKpa = FaceMaxPressureDeltaKpa,
          MinCollisionDiameter = MinCollisionDiameter,
          MaxCollisionDiameter = MaxCollisionDiameter,
          FaceActivePumpRate = FaceActivePumpRate,
          FaceFlowDirection = FaceFlowDirection
        }.Schedule(DirtyFaceIndices.Length, 1).Complete();

        new AggregateRoomData
        {
          RegionToRoomIndex = RegionToRoomIndex,
          RegionVolumes = RegionVolumes,
          RegionPressureKpa = RegionPressureKpa,
          RegionTemperatureK = RegionTemperatureK,
          RegionRoomTempDeltas = RegionRoomTempDeltas,
          FaceRegionA = FaceRegionA,
          FaceRegionB = FaceRegionB,
          FaceMaxPressureDeltaKpa = FaceMaxPressureDeltaKpa,
          RoomWeightedPressure = RoomWeightedPressure,
          RoomWeightedTemperature = RoomWeightedTemperature,
          RoomTotalVolume = RoomTotalVolume,
          RoomWeightedTempDelta = RoomWeightedTempDelta,
          RoomMinPressureRating = RoomMinPressureRating,
          RoomMaxCurrentDeltaP = RoomMaxCurrentDeltaP,
          SimRegionCount = SimRegionCount,
          TotalFaceCount = 3,
          RoomCount = 1,
          SentinelRegionIndex = SentinelRegionIndex
        }.Schedule().Complete();
      }

      public void Dispose()
      {
        DirtyFaceIndices.Dispose();
        CellThermalConductivity.Dispose();
        CellGasPermeability.Dispose();
        CellMaxPressureDeltaKpa.Dispose();
        CellMinColDia.Dispose();
        CellMaxColDia.Dispose();
        CellPumpRate.Dispose();
        CellFlowDirX.Dispose();
        CellFlowDirZ.Dispose();
        CellFlags.Dispose();
        CellRadiativeConductivity.Dispose();
        CellTopPermeability.Dispose();
        CellTopConductivity.Dispose();
        CellBottomPermeability.Dispose();
        CellBottomConductivity.Dispose();
        CellTopRadiativeConductivity.Dispose();
        CellBottomRadiativeConductivity.Dispose();
        CellTopMaxPressureDeltaKpa.Dispose();
        CellBottomMaxPressureDeltaKpa.Dispose();
        WorldToRegionIndex.Dispose();
        SimToWorldIndex.Dispose();
        FaceLinkOffsets.Dispose();
        FaceLinkCounts.Dispose();
        FaceLinkWorldStart.Dispose();
        FaceLinkDirection.Dispose();
        FaceType.Dispose();
        RegionFaceToCellOffsets.Dispose();
        RegionFaceToCellCounts.Dispose();
        RegionFaceToCellSimA.Dispose();
        FaceGasPermeability.Dispose();
        FaceThermalConductivity.Dispose();
        FaceRadiativeConductivity.Dispose();
        FaceSurfaceArea.Dispose();
        FaceMaxPressureDeltaKpa.Dispose();
        MinCollisionDiameter.Dispose();
        MaxCollisionDiameter.Dispose();
        FaceActivePumpRate.Dispose();
        FaceFlowDirection.Dispose();
        FaceRegionA.Dispose();
        FaceRegionB.Dispose();
        RegionToRoomIndex.Dispose();
        RegionVolumes.Dispose();
        RegionPressureKpa.Dispose();
        RegionTemperatureK.Dispose();
        RegionRoomTempDeltas.Dispose();
        RoomWeightedPressure.Dispose();
        RoomWeightedTemperature.Dispose();
        RoomTotalVolume.Dispose();
        RoomWeightedTempDelta.Dispose();
        RoomMinPressureRating.Dispose();
        RoomMaxCurrentDeltaP.Dispose();
      }
    }
  }
}
