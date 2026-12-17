using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Jobs.UI;
using Unity.Collections;

namespace SolarWeb.Pneuma.Tests
{
  [TestFixture]
  public class PrepareThermalVFXTests
  {
    [Test]
    public void Execute_SkipsVirtualAndEmptyRegions_EmitsOnlyForGasFilledRoomRegions()
    {
      using var tempK = new NativeArray<float>(new[] { 198f, 198f, 198f, 400f }, Allocator.Temp);
      using var totalUMoles = new NativeArray<long>(new[] { 0L, 50_000_000L, 50_000_000L, 50_000_000L }, Allocator.Temp);
      using var roomIds = new NativeArray<int>(new[] { 1, -1, 2, 3 }, Allocator.Temp);
      using var active = new NativeArray<int>(new[] { 0, 1, 2, 3 }, Allocator.Temp);
      using var minX = new NativeArray<int>(new[] { 0, 10, 20, 30 }, Allocator.Temp);
      using var maxX = new NativeArray<int>(new[] { 1, 11, 21, 31 }, Allocator.Temp);
      using var minZ = new NativeArray<int>(new[] { 0, 10, 20, 30 }, Allocator.Temp);
      using var maxZ = new NativeArray<int>(new[] { 1, 11, 21, 31 }, Allocator.Temp);
      using var outPoints = new NativeList<ThermalPointData>(Allocator.Temp);

      var job = new PrepareThermalVFXJob
      {
        TemperatureK = tempK,
        TotalUMoles = totalUMoles,
        RegionToRoomID = roomIds,
        ActiveRegionIndices = active,
        RegionMinX = minX,
        RegionMaxX = maxX,
        RegionMinZ = minZ,
        RegionMaxZ = maxZ,
        OutThermalPoints = outPoints,
        ActiveRegionCount = 4,
        MinGasUMoles = 1_000_000L
      };

      job.Execute();

      Assert.That(outPoints.Length, Is.EqualTo(2));
      Assert.That(outPoints[0].Temperature, Is.EqualTo(198f));
      Assert.That(outPoints[0].Position.x, Is.EqualTo(21f).Within(0.01f));
      Assert.That(outPoints[1].Temperature, Is.EqualTo(400f));
      Assert.That(outPoints[1].Position.x, Is.EqualTo(31f).Within(0.01f));
    }

    [Test]
    public void PhaseChangeVFX_SkipsVirtualRegions_EmitsOnlyForRoomRegions()
    {
      // Region 0 is virtual (tank, RoomID = -1); Region 1 is a real room (RoomID = 2).
      // Both condense 10 mol of liquid, but only the real room should emit rain/condensation VFX.
      using var active = new NativeArray<int>(new[] { 0, 1 }, Allocator.Temp);
      using var roomIds = new NativeArray<int>(new[] { -1, 2 }, Allocator.Temp);
      using var solid = new NativeArray<long>(2, Allocator.Temp);
      using var prevSolid = new NativeArray<long>(2, Allocator.Temp);
      using var liquid = new NativeArray<long>(new[] { 10_000_000L, 10_000_000L }, Allocator.Temp);
      using var prevLiquid = new NativeArray<long>(2, Allocator.Temp);
      using var colors = new NativeArray<Unity.Mathematics.float3>(new[] { new Unity.Mathematics.float3(0.5f, 0.7f, 1f) }, Allocator.Temp);
      using var minX = new NativeArray<int>(new[] { 5, 20 }, Allocator.Temp);
      using var maxX = new NativeArray<int>(new[] { 5, 22 }, Allocator.Temp);
      using var minZ = new NativeArray<int>(new[] { 5, 20 }, Allocator.Temp);
      using var maxZ = new NativeArray<int>(new[] { 5, 22 }, Allocator.Temp);
      using var outPoints = new NativeList<PhaseChangePointData>(Allocator.Temp);

      var job = new PreparePhaseChangeVFXJob
      {
        ActiveRegionIndices = active,
        RegionToRoomID = roomIds,
        SolidUMoles = solid,
        PreviousSolidUMoles = prevSolid,
        LiquidUMoles = liquid,
        PreviousLiquidUMoles = prevLiquid,
        GasOverlayColor = colors,
        RegionMinX = minX,
        RegionMaxX = maxX,
        RegionMinZ = minZ,
        RegionMaxZ = maxZ,
        OutPhaseChangePoints = outPoints,
        ActiveRegionCount = 2,
        GasCount = 1,
        RegionStride = 2,
        VisibilityThresholdMoles = 0.5f
      };

      job.Execute();

      Assert.That(outPoints.Length, Is.EqualTo(1));
      Assert.That(outPoints[0].Position.x, Is.EqualTo(21.5f).Within(0.01f));
    }
  }
}
