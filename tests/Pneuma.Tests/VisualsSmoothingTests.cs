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
        blurH.Schedule(width * height, 16).Complete();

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

      try
      {
        regionToRoom[0] = 0;
        regionToRoom[1] = 1;
        regionToRoom[2] = -1;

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
            OutVel = aToB ? velB : velA,
            OutColorWeighted = aToB ? colB : colA,
            OutWeight = aToB ? wB : wA,
            MapWidth = width,
            MapHeight = height,
            SentinelRegionIndex = sentinelReg
          };
          job.Schedule(width, 16).Complete();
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
      }
    }
  }
}
