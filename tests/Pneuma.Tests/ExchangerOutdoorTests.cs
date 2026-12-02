using NUnit.Framework;
using SolarWeb.Pneuma.Jobs.GasExchange;
using Unity.Collections;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// An exchanger standing outdoors (in the sentinel region) inhales from the ambient atmosphere,
  /// which is an unlimited reservoir of the gases it contains and of nothing else.
  /// </summary>
  [TestFixture]
  public class ExchangerOutdoorTests
  {
    private const int O2 = 0, CO2 = 1, GasCount = 2;
    private const int Room = 0, Sentinel = 1, Stride = 2;

    /// <summary>Runs one tick for two outdoor exchangers inhaling O2 and CO2, sorted by gas.</summary>
    private static (long o2Flux, long co2Flux) InhaleOutdoors(long ambientO2, long ambientCO2)
    {
      using var batchRegions = new NativeArray<int>(new[] { Sentinel }, Allocator.Temp);
      using var batchStarts = new NativeArray<int>(new[] { 0 }, Allocator.Temp);
      using var batchCounts = new NativeArray<int>(new[] { 2 }, Allocator.Temp);
      using var gasIds = new NativeArray<int>(new[] { O2, CO2 }, Allocator.Temp);
      using var active = new NativeArray<bool>(new[] { true, true }, Allocator.Temp);
      using var desired = new NativeArray<long>(new[] { -8000L, -8000L }, Allocator.Temp);
      using var maxInternal = new NativeArray<long>(new[] { 1_000_000L, 1_000_000L }, Allocator.Temp);
      using var pressure = new NativeArray<float>(new[] { 101f, 140f }, Allocator.Temp);
      using var internalUMol = new NativeArray<long>(2, Allocator.Temp);
      using var flux = new NativeArray<long>(2, Allocator.Temp);
      var cells = new long[GasCount * Stride];
      cells[O2 * Stride + Sentinel] = ambientO2;
      cells[CO2 * Stride + Sentinel] = ambientCO2;
      using var regionUMoles = new NativeArray<long>(cells, Allocator.Temp);

      var job = new UnifiedExchangerProcessor
      {
        BatchRegionIndices = batchRegions,
        BatchStartIndices = batchStarts,
        BatchCounts = batchCounts,
        GasIds = gasIds,
        IsActive = active,
        DesiredFluxUMol = desired,
        MaxInternalMicromoles = maxInternal,
        RegionPressureKpa = pressure,
        InternalMicromoles = internalUMol,
        ActualFluxResultsUMol = flux,
        RegionUMoles = regionUMoles,
        GasCount = GasCount,
        RegionStride = Stride,
        SentinelRegionIndex = Sentinel,
        TimeStep = 1f,
      };
      job.Execute(0);

      Assert.That(regionUMoles[O2 * Stride + Sentinel], Is.EqualTo(ambientO2), "The outdoors is never drawn down.");
      return (flux[0], flux[1]);
    }

    [Test]
    public void Outdoors_InhalesOnlyGasesTheAmbientAirContains()
    {
      // Ketha-like air: CO2, no oxygen.
      var (o2, co2) = InhaleOutdoors(ambientO2: 0, ambientCO2: 20_000_000);
      Assert.That(o2, Is.EqualTo(0), "No O2 can be drawn from oxygen-free air (a generator must starve).");
      Assert.That(co2, Is.EqualTo(-8000), "CO2 present outdoors is drawn in full.");
    }

    [Test]
    public void Outdoors_IsAnUnlimitedReservoirOfWhatItHas()
    {
      var (o2, _) = InhaleOutdoors(ambientO2: 1, ambientCO2: 0);
      Assert.That(o2, Is.EqualTo(-8000), "Even a trace of a gas outdoors is an unlimited source of it.");
    }
  }
}
