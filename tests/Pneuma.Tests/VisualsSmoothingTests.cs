using NUnit.Framework;
using SolarWeb.Pneuma.Jobs.UI;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  [TestFixture]
  public class VisualsSmoothingTests
  {
    [Test]
    public void BlurScalar_BlendsAcrossSameRoomRegions_AndStopsAtWallsAndClosedRooms()
    {
      // 10x1 strip:
      // x = 0..2: reg 0, room 0, value = 100
      // x = 3..5: reg 1, room 0, value = 200  (open region seam at 2<->3, SAME room)
      // x = 6:    wall (reg -1, invalid)      (1-tile wall separating rooms)
      // x = 7..9: reg 2, room 1, value = 500  (sealed room on other side of wall)
      const int width = 10;
      const int height = 1;
      const int sentinelReg = 3;

      var worldToRegion = new NativeArray<int>(width * height, Allocator.TempJob);
      var regionToRoom = new NativeArray<int>(4, Allocator.TempJob);
      var bufA = new NativeArray<float>(width * height, Allocator.TempJob);
      var bufB = new NativeArray<float>(width * height, Allocator.TempJob);
      var valid = new NativeArray<byte>(width * height, Allocator.TempJob);

      try
      {
        regionToRoom[0] = 0;
        regionToRoom[1] = 0;
        regionToRoom[2] = 1;
        regionToRoom[3] = -1;

        for (int x = 0; x < width; x++)
        {
          if (x <= 2) { worldToRegion[x] = 0; bufA[x] = 100f; valid[x] = 1; }
          else if (x <= 5) { worldToRegion[x] = 1; bufA[x] = 200f; valid[x] = 1; }
          else if (x == 6) { worldToRegion[x] = -1; bufA[x] = 0f; valid[x] = 0; }
          else { worldToRegion[x] = 2; bufA[x] = 500f; valid[x] = 1; }
        }

        var blurH = new BlurScalarHorizontalJob
        {
          WorldToRegionIndex = worldToRegion,
          RegionToRoomIndex = regionToRoom,
          InValues = bufA,
          ValidMask = valid,
          OutValues = bufB,
          MapWidth = width,
          SentinelRegionIndex = sentinelReg
        };
        blurH.Schedule(height, 1).Complete();

        // Open region seam (x=2 and x=3) MUST blend smoothly between 100 and 200
        Assert.That(bufB[2], Is.GreaterThan(120f).And.LessThan(180f), "Open region seam should blend smoothly");
        Assert.That(bufB[3], Is.GreaterThan(120f).And.LessThan(180f), "Open region seam should blend smoothly");
        Assert.That(bufB[3], Is.GreaterThan(bufB[2]), "Gradient across seam should remain monotonic");

        // Sealed room on other side of 1-tile wall (x=7..9) MUST remain untouched at 500 (zero bleed!)
        Assert.That(bufB[7], Is.EqualTo(500f).Within(0.001f), "Blur must not jump over 1-tile wall");
        Assert.That(bufB[8], Is.EqualTo(500f).Within(0.001f), "Blur must not jump over 1-tile wall");
        Assert.That(bufB[9], Is.EqualTo(500f).Within(0.001f), "Blur must not jump over 1-tile wall");

        // Cell adjacent to wall on left (x=5) MUST NOT receive any 500f bleed from x=7
        Assert.That(bufB[5], Is.LessThanOrEqualTo(200.001f), "Wall-adjacent cell must not bleed across 1-tile wall");
      }
      finally
      {
        worldToRegion.Dispose();
        regionToRoom.Dispose();
        bufA.Dispose();
        bufB.Dispose();
        valid.Dispose();
      }
    }

    [Test]
    public void BlurScalar_UniformInteriorFastPath_MatchesExpectedAcross2DGrid()
    {
      // 16x16 grid: left half reg 0 (room 0, value 100), right half reg 1 (room 0, value 200)
      const int width = 16;
      const int height = 16;
      const int sentinelReg = 2;
      int cellCount = width * height;

      var worldToRegion = new NativeArray<int>(cellCount, Allocator.TempJob);
      var regionToRoom = new NativeArray<int>(3, Allocator.TempJob);
      var bufA = new NativeArray<float>(cellCount, Allocator.TempJob);
      var bufB = new NativeArray<float>(cellCount, Allocator.TempJob);
      var valid = new NativeArray<byte>(cellCount, Allocator.TempJob);

      try
      {
        regionToRoom[0] = 0;
        regionToRoom[1] = 0;
        regionToRoom[2] = -1;

        for (int z = 0; z < height; z++)
        {
          for (int x = 0; x < width; x++)
          {
            int idx = z * width + x;
            bool left = x < 8;
            worldToRegion[idx] = left ? 0 : 1;
            bufA[idx] = left ? 100f : 200f;
            valid[idx] = 1;
          }
        }

        new BlurScalarHorizontalJob
        {
          WorldToRegionIndex = worldToRegion,
          RegionToRoomIndex = regionToRoom,
          InValues = bufA,
          ValidMask = valid,
          OutValues = bufB,
          MapWidth = width,
          SentinelRegionIndex = sentinelReg
        }.Schedule(height, 1).Complete();

        new BlurScalarVerticalJob
        {
          WorldToRegionIndex = worldToRegion,
          RegionToRoomIndex = regionToRoom,
          InValues = bufB,
          ValidMask = valid,
          OutValues = bufA,
          MapWidth = width,
          MapHeight = height,
          SentinelRegionIndex = sentinelReg
        }.Schedule(height, 1).Complete();

        // Deep interiors untouched by seam must remain exact
        Assert.That(bufA[8 * width + 2], Is.EqualTo(100f).Within(0.0001f));
        Assert.That(bufA[8 * width + 13], Is.EqualTo(200f).Within(0.0001f));
        // Seam cells must blend symmetrically around 150
        Assert.That(bufA[8 * width + 7], Is.GreaterThan(120f).And.LessThan(150f));
        Assert.That(bufA[8 * width + 8], Is.GreaterThan(150f).And.LessThan(180f));
        Assert.That(bufA[8 * width + 7] + bufA[8 * width + 8], Is.EqualTo(300f).Within(0.01f));
      }
      finally
      {
        worldToRegion.Dispose();
        regionToRoom.Dispose();
        bufA.Dispose();
        bufB.Dispose();
        valid.Dispose();
      }
    }

    [Test]
    public void DiffuseFlowField_SpreadsIntoRoomInterior_AndStopsAtWalls()
    {
      // 9x1 strip:
      // x = 0..4: room 0 (seed flux at x=0 pointing +X)
      // x = 5:    wall (-1)
      // x = 6..8: room 1 (sealed, zero flux)
      const int width = 9;
      const int height = 1;
      const int sentinelReg = 2;

      var worldToRegion = new NativeArray<int>(width, Allocator.TempJob);
      var regionToRoom = new NativeArray<int>(3, Allocator.TempJob);
      var velA = new NativeArray<float2>(width, Allocator.TempJob);
      var velB = new NativeArray<float2>(width, Allocator.TempJob);
      var colA = new NativeArray<float3>(width, Allocator.TempJob);
      var colB = new NativeArray<float3>(width, Allocator.TempJob);
      var wA = new NativeArray<float>(width, Allocator.TempJob);
      var wB = new NativeArray<float>(width, Allocator.TempJob);
      var bounds = new NativeArray<int4>(1, Allocator.TempJob);

      try
      {
        regionToRoom[0] = 0;
        regionToRoom[1] = 1;
        regionToRoom[2] = -1;
        bounds[0] = new int4(0, 0, width - 1, height - 1);

        for (int x = 0; x < width; x++)
        {
          if (x <= 4) worldToRegion[x] = 0;
          else if (x == 5) worldToRegion[x] = -1;
          else worldToRegion[x] = 1;
        }

        velA[0] = new float2(10000f, 0f);
        colA[0] = new float3(0f, 10000f, 0f);
        wA[0] = 10000f;

        for (int pass = 0; pass < 4; pass++)
        {
          bool aToB = (pass % 2) == 0;
          var job = new DiffuseFlowFieldJob
          {
            WorldToRegionIndex = worldToRegion,
            RegionToRoomIndex = regionToRoom,
            InVel = aToB ? velA : velB,
            InColorWeighted = aToB ? colA : colB,
            InWeight = aToB ? wA : wB,
            FlowBounds = bounds,
            OutVel = aToB ? velB : velA,
            OutColorWeighted = aToB ? colB : colA,
            OutWeight = aToB ? wB : wA,
            MapWidth = width,
            MapHeight = height,
            SentinelRegionIndex = sentinelReg
          };
          job.Schedule(height, 1).Complete();
        }

        // Interior cells x=1..4 in room 0 should now carry +X flow diffused from x=0
        Assert.That(velA[1].x, Is.GreaterThan(0f));
        Assert.That(velA[2].x, Is.GreaterThan(0f));
        Assert.That(velA[3].x, Is.GreaterThan(0f));
        Assert.That(velA[4].x, Is.GreaterThan(0f));

        // Wall and sealed room 1 must remain strictly zero
        Assert.That(velA[5].x, Is.EqualTo(0f));
        Assert.That(velA[6].x, Is.EqualTo(0f));
        Assert.That(velA[7].x, Is.EqualTo(0f));
      }
      finally
      {
        worldToRegion.Dispose();
        regionToRoom.Dispose();
        velA.Dispose();
        velB.Dispose();
        colA.Dispose();
        colB.Dispose();
        wA.Dispose();
        wB.Dispose();
        bounds.Dispose();
      }
    }

    [Test]
    public void DiffuseAndGatherFlowField_EmptyBounds_EarlyOutsCleanly()
    {
      const int width = 8;
      const int height = 8;
      int cellCount = width * height;

      var worldToRegion = new NativeArray<int>(cellCount, Allocator.TempJob);
      var regionToRoom = new NativeArray<int>(2, Allocator.TempJob);
      var velA = new NativeArray<float2>(cellCount, Allocator.TempJob);
      var velB = new NativeArray<float2>(cellCount, Allocator.TempJob);
      var colA = new NativeArray<float3>(cellCount, Allocator.TempJob);
      var colB = new NativeArray<float3>(cellCount, Allocator.TempJob);
      var wA = new NativeArray<float>(cellCount, Allocator.TempJob);
      var wB = new NativeArray<float>(cellCount, Allocator.TempJob);
      var bounds = new NativeArray<int4>(1, Allocator.TempJob);
      var outCells = new NativeList<SolarWeb.Pneuma.Data.FlowCellSample>(16, Allocator.TempJob);
      var outChevrons = new NativeList<SolarWeb.Pneuma.Data.FlowCellSample>(16, Allocator.TempJob);

      try
      {
        bounds[0] = new int4(0, 0, -1, -1); // Empty bounds

        new DiffuseFlowFieldJob
        {
          WorldToRegionIndex = worldToRegion,
          RegionToRoomIndex = regionToRoom,
          InVel = velA,
          InColorWeighted = colA,
          InWeight = wA,
          FlowBounds = bounds,
          OutVel = velB,
          OutColorWeighted = colB,
          OutWeight = wB,
          MapWidth = width,
          MapHeight = height,
          SentinelRegionIndex = 1
        }.Schedule(height, 1).Complete();

        new GatherFlowFieldSamplesJob
        {
          WorldToRegionIndex = worldToRegion,
          FlowVel = velA,
          FlowColorWeighted = colA,
          FlowWeight = wA,
          FlowBounds = bounds,
          OutFlowCells = outCells,
          OutFlowChevrons = outChevrons,
          MapWidth = width,
          MapHeight = height,
          MinCellFluxUMol = 1200f,
          MinChevronFluxUMol = 2200f
        }.Schedule().Complete();

        Assert.That(outCells.Length, Is.EqualTo(0));
        Assert.That(outChevrons.Length, Is.EqualTo(0));
      }
      finally
      {
        worldToRegion.Dispose();
        regionToRoom.Dispose();
        velA.Dispose();
        velB.Dispose();
        colA.Dispose();
        colB.Dispose();
        wA.Dispose();
        wB.Dispose();
        bounds.Dispose();
        outCells.Dispose();
        outChevrons.Dispose();
      }
    }

    [Test]
    public void ConsumeVisualsDataReady_ReturnsTrueOncePerFinalize()
    {
      using var manager = TestSimulationHelper.CreateTwoRegionSim(out _);
      var visuals = manager.Visuals;

      visuals.PressureVisualsRequested = true;
      visuals.FlowVisualsRequested = true;

      var handle = visuals.ScheduleVisualsJobs(default);
      handle.Complete();
      visuals.FinalizeVisuals();

      Assert.That(visuals.ConsumePressureDataReady(), Is.True, "First consume after FinalizeVisuals should succeed");
      Assert.That(visuals.ConsumePressureDataReady(), Is.False, "Second consume without new FinalizeVisuals must return false");

      Assert.That(visuals.ConsumeFlowFieldDataReady(), Is.True, "First flow-field consume after FinalizeVisuals should succeed");
      Assert.That(visuals.ConsumeFlowFieldDataReady(), Is.False, "Second flow-field consume without new FinalizeVisuals must return false");

      Assert.That(visuals.ConsumeFlowDataReady(), Is.True, "First flow-arrows consume after FinalizeVisuals should succeed");
      Assert.That(visuals.ConsumeFlowDataReady(), Is.False, "Second flow-arrows consume without new FinalizeVisuals must return false");
    }

    [Test]
    public void DiffuseFlowField_TenPassIsotropic_SpreadsAcross12TileRoomAndRespectsWalls()
    {
      // 18x5 strip:
      // x = 0..11, z = 0..4: room 0 (seed flux at (0, 2) pointing +X)
      // x = 12,    z = 0..4: wall (-1)
      // x = 13..17,z = 0..4: room 1 (sealed, zero flux)
      const int width = 18;
      const int height = 5;
      const int cellCount = width * height;
      const int sentinelReg = 2;
      const int passes = 10;

      var worldToRegion = new NativeArray<int>(cellCount, Allocator.TempJob);
      var regionToRoom = new NativeArray<int>(3, Allocator.TempJob);
      var velA = new NativeArray<float2>(cellCount, Allocator.TempJob);
      var velB = new NativeArray<float2>(cellCount, Allocator.TempJob);
      var colA = new NativeArray<float3>(cellCount, Allocator.TempJob);
      var colB = new NativeArray<float3>(cellCount, Allocator.TempJob);
      var wA = new NativeArray<float>(cellCount, Allocator.TempJob);
      var wB = new NativeArray<float>(cellCount, Allocator.TempJob);
      var bounds = new NativeArray<int4>(1, Allocator.TempJob);

      try
      {
        regionToRoom[0] = 0;
        regionToRoom[1] = 1;
        regionToRoom[2] = -1;
        bounds[0] = new int4(0, 0, width - 1, height - 1);

        for (int z = 0; z < height; z++)
        {
          for (int x = 0; x < width; x++)
          {
            int idx = z * width + x;
            if (x <= 11) worldToRegion[idx] = 0;
            else if (x == 12) worldToRegion[idx] = -1;
            else worldToRegion[idx] = 1;
          }
        }

        int seed = 2 * width + 0;
        velA[seed] = new float2(100000f, 0f);
        colA[seed] = new float3(0f, 100000f, 0f);
        wA[seed] = 100000f;

        for (int pass = 0; pass < passes; pass++)
        {
          bool aToB = (pass % 2) == 0;
          new DiffuseFlowFieldJob
          {
            WorldToRegionIndex = worldToRegion,
            RegionToRoomIndex = regionToRoom,
            InVel = aToB ? velA : velB,
            InColorWeighted = aToB ? colA : colB,
            InWeight = aToB ? wA : wB,
            FlowBounds = bounds,
            OutVel = aToB ? velB : velA,
            OutColorWeighted = aToB ? colB : colA,
            OutWeight = aToB ? wB : wA,
            MapWidth = width,
            MapHeight = height,
            SentinelRegionIndex = sentinelReg
          }.Schedule(height, 1).Complete();
        }

        // Far side of the 12-tile room (x=10) and off-axis diagonal cell (x=5, z=0) must carry diffused +X flow
        Assert.That(velA[2 * width + 10].x, Is.GreaterThan(0f), "10-pass diffusion should reach across a 12-tile room");
        Assert.That(velA[0 * width + 5].x, Is.GreaterThan(0f), "Isotropic diffusion should spread off-axis into corners");

        // Wall and sealed room 1 must remain strictly zero
        Assert.That(velA[2 * width + 12].x, Is.EqualTo(0f));
        Assert.That(velA[2 * width + 13].x, Is.EqualTo(0f));
        Assert.That(velA[2 * width + 17].x, Is.EqualTo(0f));
      }
      finally
      {
        worldToRegion.Dispose();
        regionToRoom.Dispose();
        velA.Dispose();
        velB.Dispose();
        colA.Dispose();
        colB.Dispose();
        wA.Dispose();
        wB.Dispose();
        bounds.Dispose();
      }
    }

    [Test]
    public void SplatFlowField_NormalizesWideSeamPerCellAndUsesDiffusionPadding()
    {
      // Two static faces in a 30x30 map:
      // Face 0: 1 cell wide, net flux = 10000 -> expected per-cell flux = 10000
      // Face 1: 10 cells wide, net flux = 100000 -> expected per-cell flux = 10000 (true per-cell)
      const int width = 30;
      const int height = 30;
      const int cellCount = width * height;
      const int diffusionPad = 10;

      var faceRegionA = new NativeArray<int>(2, Allocator.TempJob);
      var faceRegionB = new NativeArray<int>(2, Allocator.TempJob);
      var faceType = new NativeArray<byte>(2, Allocator.TempJob);
      var facePerm = new NativeArray<float>(2, Allocator.TempJob);
      var faceFlux = new NativeArray<float>(2, Allocator.TempJob);
      var faceOffsets = new NativeArray<int>(2, Allocator.TempJob);
      var faceCounts = new NativeArray<int>(2, Allocator.TempJob);
      var faceSimA = new NativeArray<int>(11, Allocator.TempJob);
      var faceSimB = new NativeArray<int>(11, Allocator.TempJob);
      var faceDir = new NativeArray<int3>(2, Allocator.TempJob);
      var simToWorld = new NativeArray<int>(cellCount, Allocator.TempJob);
      var gasColors = new NativeArray<float3>(1, Allocator.TempJob);

      var dynEmptyInt = new NativeArray<int>(0, Allocator.TempJob);
      var dynEmptyByte = new NativeArray<byte>(0, Allocator.TempJob);
      var dynEmptyFloat = new NativeArray<float>(0, Allocator.TempJob);
      var cellFaceDir = new NativeArray<int3>(0, Allocator.TempJob);
      var cellFaceA = new NativeArray<int>(0, Allocator.TempJob);
      var cellFaceB = new NativeArray<int>(0, Allocator.TempJob);

      var regVols = new NativeArray<float>(2, Allocator.TempJob);
      var fanVel = new NativeArray<float2>(0, Allocator.TempJob);
      var worldToReg = new NativeArray<int>(0, Allocator.TempJob);
      var regPress = new NativeArray<float>(0, Allocator.TempJob);

      var outVel = new NativeArray<float2>(cellCount, Allocator.TempJob);
      var outCol = new NativeArray<float3>(cellCount, Allocator.TempJob);
      var outW = new NativeArray<float>(cellCount, Allocator.TempJob);
      var scratchVel = new NativeArray<float2>(cellCount, Allocator.TempJob);
      var scratchCol = new NativeArray<float3>(cellCount, Allocator.TempJob);
      var scratchW = new NativeArray<float>(cellCount, Allocator.TempJob);
      var bounds = new NativeArray<int4>(1, Allocator.TempJob);

      try
      {
        for (int i = 0; i < cellCount; i++) simToWorld[i] = i;
        gasColors[0] = new float3(0.2f, 0.8f, 1.0f);
        regVols[0] = 50f;
        regVols[1] = 50f;
        bounds[0] = new int4(0, 0, -1, -1);

        faceRegionA[0] = 0; faceRegionB[0] = 1; faceType[0] = 0; facePerm[0] = 1f; faceFlux[0] = 10000f;
        faceOffsets[0] = 0; faceCounts[0] = 1; faceDir[0] = new int3(1, 0, 0);
        faceSimA[0] = 15 * width + 15;
        faceSimB[0] = 15 * width + 16;

        faceRegionA[1] = 0; faceRegionB[1] = 1; faceType[1] = 0; facePerm[1] = 1f; faceFlux[1] = 100000f;
        faceOffsets[1] = 1; faceCounts[1] = 10; faceDir[1] = new int3(1, 0, 0);
        for (int k = 0; k < 10; k++)
        {
          faceSimA[1 + k] = (10 + k) * width + 22;
          faceSimB[1 + k] = (10 + k) * width + 23;
        }

        new SplatFlowFieldJob
        {
          FaceRegionA = faceRegionA,
          FaceRegionB = faceRegionB,
          FaceType = faceType,
          FaceGasPermeability = facePerm,
          FaceGasFlux = faceFlux,
          RegionFaceToCellOffsets = faceOffsets,
          RegionFaceToCellCounts = faceCounts,
          RegionFaceToCellSimA = faceSimA,
          RegionFaceToCellSimB = faceSimB,
          FaceDirection = faceDir,
          SimToWorldIndex = simToWorld,
          GasOverlayColor = gasColors,

          DynFaceRegionA = dynEmptyInt,
          DynFaceRegionB = dynEmptyInt,
          DynFaceType = dynEmptyByte,
          DynFaceGasPermeability = dynEmptyFloat,
          DynFaceGasFlux = dynEmptyFloat,
          DynFaceSourceEdge = dynEmptyInt,
          CellFaceDirection = cellFaceDir,
          CellFaceCellA = cellFaceA,
          CellFaceCellB = cellFaceB,

          RegionVolumes = regVols,
          CellFanVelocity = fanVel,
          WorldToRegionIndex = worldToReg,
          RegionPressureKpa = regPress,

          OutVel = outVel,
          OutColorWeighted = outCol,
          OutWeight = outW,
          ScratchVel = scratchVel,
          ScratchColorWeighted = scratchCol,
          ScratchWeight = scratchW,
          FlowBounds = bounds,

          FaceStride = 2,
          GasCount = 1,
          MapWidth = width,
          MapHeight = height,
          SentinelRegionIndex = 99,
          SentinelCellVolume = 2.5f,
          SentinelCellIndex = -1,
          VisibilityThresholdUMol = 5000f,
          MinPermeabilityThreshold = 0.0001f,
          DiffusionPadding = diffusionPad
        }.Schedule().Complete();

        Assert.That(outVel[15 * width + 15].x, Is.EqualTo(10000f).Within(0.01f), "1-cell face should splat full flux per cell");
        Assert.That(outVel[14 * width + 22].x, Is.EqualTo(10000f).Within(0.01f), "10-cell face should splat true per-cell flux (net / count)");
        Assert.That(bounds[0].x, Is.EqualTo(15 - diffusionPad), "FlowBounds minX should use DiffusionPadding");
        Assert.That(bounds[0].y, Is.EqualTo(10 - diffusionPad), "FlowBounds minZ should use DiffusionPadding");
      }
      finally
      {
        faceRegionA.Dispose(); faceRegionB.Dispose(); faceType.Dispose(); facePerm.Dispose(); faceFlux.Dispose();
        faceOffsets.Dispose(); faceCounts.Dispose(); faceSimA.Dispose(); faceSimB.Dispose(); faceDir.Dispose();
        simToWorld.Dispose(); gasColors.Dispose();
        dynEmptyInt.Dispose(); dynEmptyByte.Dispose(); dynEmptyFloat.Dispose();
        cellFaceDir.Dispose(); cellFaceA.Dispose(); cellFaceB.Dispose();
        regVols.Dispose(); fanVel.Dispose(); worldToReg.Dispose(); regPress.Dispose();
        outVel.Dispose(); outCol.Dispose(); outW.Dispose();
        scratchVel.Dispose(); scratchCol.Dispose(); scratchW.Dispose();
        bounds.Dispose();
      }
    }
  }
}
