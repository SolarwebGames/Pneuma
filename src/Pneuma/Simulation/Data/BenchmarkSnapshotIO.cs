using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace SolarWeb.Pneuma.Simulation.Data
{
  /// <summary>
  /// Binary snapshot serializer for capturing a live <see cref="AtmosphereManager"/> (definitions,
  /// environment, topology, and all grid buffers) and replaying it headlessly in <c>PneumaBench</c>.
  /// </summary>
  public static unsafe class BenchmarkSnapshotIO
  {
    private const uint Magic = 0x504E534E; // "PNSN"
    private const int Version = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
      IncludeFields = true,
      // Gas definitions use +/-Infinity for "no limit" properties.
      NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static void Export(AtmosphereManager manager, string filePath)
    {
      if (manager == null) throw new ArgumentNullException(nameof(manager));
      var grid = manager.State ?? throw new InvalidOperationException("AtmosphereManager.State is null.");

      string? dir = Path.GetDirectoryName(filePath);
      if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

      using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
      using var w = new BinaryWriter(fs);

      w.Write(Magic);
      w.Write(Version);

      // 1. Definitions & Environment (JSON)
      var atoms = manager.AtomicRegistry.AllDefinitions.OrderBy(a => a.AtomicNumber).ToArray();
      var gases = manager.GasRegistry.AllGases ?? Array.Empty<GasDefinition>();
      var envDto = new AmbientDto
      {
        Name = grid.AmbientEnvironment.Name,
        TemperatureK = grid.AmbientEnvironment.TemperatureK,
        TotalPressureKpa = grid.AmbientEnvironment.TotalPressureKpa,
        GasProportions = grid.AmbientEnvironment.GasProportions
      };

      w.Write(JsonSerializer.Serialize(atoms, JsonOptions));
      w.Write(JsonSerializer.Serialize(gases, JsonOptions));
      w.Write(JsonSerializer.Serialize(envDto, JsonOptions));

      // 2. Grid dimensions & allocation parameters
      w.Write(grid.MapWidth);
      w.Write(grid.MapHeight);
      w.Write(grid.WorldCellCount);
      w.Write(grid.SimCellCount);
      w.Write(grid.SimRegionCount);
      w.Write(grid.DynamicRegionPoolStart);
      w.Write(grid.DynRegionCount);
      w.Write(grid.DynRegionHighWater);
      w.Write(grid.SentinelRegionIndex);
      w.Write(grid.GasCount);
      w.Write(grid.Stride);
      w.Write(grid.RegionStride);

      w.Write(grid.GridLookups.CellFaceCellA.Length);
      w.Write(grid.GridLookups.CellFaceIndices.Length);
      w.Write(grid.RegionFaceBuffer.TotalFaceCount);
      w.Write(grid.RegionFaceBuffer.FaceStride);
      w.Write(grid.RegionFaceBuffer.RegionFaceToCellSimA.IsCreated ? grid.RegionFaceBuffer.RegionFaceToCellSimA.Length : 0);
      w.Write(grid.TopologyBuffer.FaceLinkDirection.IsCreated ? grid.TopologyBuffer.FaceLinkDirection.Length : 0);
      int stoichiometryAtomCount = (grid.GasCount > 0 && grid.GasStoichiometry.AtomicWeights.IsCreated)
        ? grid.GasStoichiometry.AtomicWeights.Length / grid.GasCount
        : manager.AtomicRegistry.TotalAtomCount;
      w.Write(stoichiometryAtomCount);
      w.Write(grid.PlantMetabolismRegistry.InputCounts.IsCreated ? grid.PlantMetabolismRegistry.InputCounts.Length : 0);
      w.Write(grid.DynamicFaces.RegionA.IsCreated ? Math.Max(64, grid.DynamicFaces.RegionA.Capacity) : 64);

      w.Write(grid.GasLiquidMolarVolume.Length);
      foreach (float v in grid.GasLiquidMolarVolume) w.Write(v);

      // 3. Buffer NativeArrays and NativeLists
      foreach (var (_, buf) in GetBuffers(grid))
        WriteBufferFields(w, buf);
    }

    public static AtmosphereManager Import(string filePath)
    {
      using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
      using var r = new BinaryReader(fs);

      uint magic = r.ReadUInt32();
      if (magic != Magic)
        throw new InvalidDataException($"Invalid snapshot magic 0x{magic:X8} in '{filePath}'.");
      int version = r.ReadInt32();
      if (version != Version)
        throw new InvalidDataException($"Unsupported snapshot version {version} in '{filePath}'.");

      var atoms = JsonSerializer.Deserialize<List<AtomDefinition>>(r.ReadString(), JsonOptions) ?? new();
      var gases = JsonSerializer.Deserialize<List<GasDefinition>>(r.ReadString(), JsonOptions) ?? new();
      var envDto = JsonSerializer.Deserialize<AmbientDto>(r.ReadString(), JsonOptions) ?? new();

      var grid = new AtmosphereGrid
      {
        MapWidth = r.ReadInt32(),
        MapHeight = r.ReadInt32(),
        WorldCellCount = r.ReadInt32(),
        SimCellCount = r.ReadInt32(),
        SimRegionCount = r.ReadInt32(),
        DynamicRegionPoolStart = r.ReadInt32(),
        DynRegionCount = r.ReadInt32(),
        DynRegionHighWater = r.ReadInt32(),
        SentinelRegionIndex = r.ReadInt32(),
        GasCount = r.ReadInt32(),
        Stride = r.ReadInt32(),
        RegionStride = r.ReadInt32()
      };

      int cellFaceCount = r.ReadInt32();
      int cellAdjSlots = r.ReadInt32();
      int regionFaceCount = r.ReadInt32();
      int regionFaceStride = r.ReadInt32();
      int totalCellPairCount = r.ReadInt32();
      int linkCount = r.ReadInt32();
      int totalAtomCount = r.ReadInt32();
      int plantProfileCount = r.ReadInt32();
      int dynFacesCap = r.ReadInt32();

      int molarVolLen = r.ReadInt32();
      grid.GasLiquidMolarVolume = new float[molarVolLen];
      for (int i = 0; i < molarVolLen; i++) grid.GasLiquidMolarVolume[i] = r.ReadSingle();
      // The format predates solid volumes: take the liquid's, as an undeclared species does.
      grid.GasSolidMolarVolume = (float[])grid.GasLiquidMolarVolume.Clone();

      grid.AmbientEnvironment = new ExternalEnvironment
      {
        Name = envDto.Name,
        TemperatureK = envDto.TemperatureK,
        TotalPressureKpa = envDto.TotalPressureKpa,
        GasProportions = envDto.GasProportions ?? new()
      };

      // Allocate buffers identically to AtmosphereGridBuilder.AllocateGridArrays
      grid.GridLookups.Initialize(grid.WorldCellCount, grid.Stride, cellFaceCount, cellAdjSlots);
      grid.WorldPhysicsBuffer.Initialize(grid.WorldCellCount);
      grid.TopologyBuffer.Initialize(grid.WorldCellCount, grid.Stride, regionFaceStride, linkCount);
      grid.RegionPhysicsBuffer.Initialize(grid.GasCount, grid.RegionStride);
      grid.RegionGasComposition.Initialize(grid.RegionStride, grid.GasCount);
      grid.RegionFaceBuffer.Initialize(regionFaceCount, regionFaceStride, grid.GasCount, grid.RegionStride, totalCellPairCount);
      grid.RegionStates.Initialize(grid.RegionStride, grid.Stride);
      grid.LiquidComposition.Initialize(grid.GasCount, grid.RegionStride);
      grid.SolidComposition.Initialize(grid.GasCount, grid.RegionStride);
      grid.GasStoichiometry.Initialize(grid.GasCount, totalAtomCount);
      grid.PlantMetabolismRegistry.Initialize(plantProfileCount);
      grid.RegionPlantPopulation.Initialize(grid.RegionStride, plantProfileCount);
      grid.RegionPlantStates.Initialize(grid.RegionStride, plantProfileCount);
      grid.DynamicRegions.Initialize(AtmosphereGrid.MaxDynRegions, grid.WorldCellCount, grid.RegionStride);
      grid.DynamicFaces.Initialize(dynFacesCap, grid.GasCount);
      grid.Events.Initialize(grid.RegionStride, regionFaceCount);

      foreach (var (_, buf) in GetBuffers(grid))
        ReadBufferFields(r, buf);

      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);
      grid.AmbientEnvironment.Bake(manager.GasRegistry);
      return manager;
    }

    /// <summary>
    /// Every native buffer field of the grid as raw bytes with its element type, in snapshot order.
    /// Used by PneumaBench --replay-diff to compare two replayed states array by array.
    /// </summary>
    public static List<(string Name, Type ElementType, byte[] Bytes)> EnumerateFieldBytes(AtmosphereGrid grid)
    {
      var result = new List<(string Name, Type ElementType, byte[] Bytes)>();
      foreach (var (bufName, buf) in GetBuffers(grid))
      {
        foreach (var f in buf.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
          if (!f.FieldType.IsGenericType) continue;
          var def = f.FieldType.GetGenericTypeDefinition();
          if (def != typeof(NativeArray<>) && def != typeof(NativeList<>)) continue;
          var val = f.GetValue(buf)!;
          var elemType = f.FieldType.GetGenericArguments()[0];
          bool isCreated = (bool)f.FieldType.GetProperty("IsCreated")!.GetValue(val)!;
          int len = isCreated ? (int)f.FieldType.GetProperty("Length")!.GetValue(val)! : 0;
          int bytes = len * GetElementSize(elemType);
          var copy = new byte[bytes];
          if (bytes > 0)
          {
            void* ptr = def == typeof(NativeArray<>) ? GetArrayPtr(f.FieldType, val) : GetListPtr(f.FieldType, val);
            new ReadOnlySpan<byte>(ptr, bytes).CopyTo(copy);
          }
          result.Add((bufName + "." + f.Name, elemType, copy));
        }
      }
      return result;
    }

    private static (string Name, object Buffer)[] GetBuffers(AtmosphereGrid grid) => new (string, object)[]
    {
      (nameof(grid.GridLookups), grid.GridLookups),
      (nameof(grid.WorldPhysicsBuffer), grid.WorldPhysicsBuffer),
      (nameof(grid.TopologyBuffer), grid.TopologyBuffer),
      (nameof(grid.RegionPhysicsBuffer), grid.RegionPhysicsBuffer),
      (nameof(grid.RegionGasComposition), grid.RegionGasComposition),
      (nameof(grid.RegionFaceBuffer), grid.RegionFaceBuffer),
      (nameof(grid.RegionStates), grid.RegionStates),
      (nameof(grid.LiquidComposition), grid.LiquidComposition),
      (nameof(grid.SolidComposition), grid.SolidComposition),
      (nameof(grid.GasStoichiometry), grid.GasStoichiometry),
      (nameof(grid.PlantMetabolismRegistry), grid.PlantMetabolismRegistry),
      (nameof(grid.RegionPlantPopulation), grid.RegionPlantPopulation),
      (nameof(grid.RegionPlantStates), grid.RegionPlantStates),
      (nameof(grid.DynamicRegions), grid.DynamicRegions),
      (nameof(grid.DynamicFaces), grid.DynamicFaces),
      (nameof(grid.Events), grid.Events),
    };

    private static void WriteBufferFields(BinaryWriter w, object buffer)
    {
      var fields = buffer.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance);
      var nativeFields = new List<FieldInfo>();
      foreach (var f in fields)
      {
        if (!f.FieldType.IsGenericType) continue;
        var def = f.FieldType.GetGenericTypeDefinition();
        if (def == typeof(NativeArray<>) || def == typeof(NativeList<>))
          nativeFields.Add(f);
      }

      w.Write(nativeFields.Count);
      foreach (var f in nativeFields)
      {
        w.Write(f.Name);
        var val = f.GetValue(buffer)!;
        var def = f.FieldType.GetGenericTypeDefinition();
        var elemType = f.FieldType.GetGenericArguments()[0];

        if (def == typeof(NativeArray<>))
        {
          bool isCreated = (bool)f.FieldType.GetProperty(nameof(NativeArray<int>.IsCreated))!.GetValue(val)!;
          int len = isCreated ? (int)f.FieldType.GetProperty(nameof(NativeArray<int>.Length))!.GetValue(val)! : 0;
          w.Write((byte)1);
          w.Write(len);
          if (len > 0) WriteRaw(w, GetArrayPtr(f.FieldType, val), len * GetElementSize(elemType));
        }
        else
        {
          bool isCreated = (bool)f.FieldType.GetProperty(nameof(NativeList<int>.IsCreated))!.GetValue(val)!;
          int len = isCreated ? (int)f.FieldType.GetProperty(nameof(NativeList<int>.Length))!.GetValue(val)! : 0;
          w.Write((byte)2);
          w.Write(len);
          if (len > 0) WriteRaw(w, GetListPtr(f.FieldType, val), len * GetElementSize(elemType));
        }
      }
    }

    private static void ReadBufferFields(BinaryReader r, object buffer)
    {
      var type = buffer.GetType();
      int count = r.ReadInt32();
      for (int i = 0; i < count; i++)
      {
        string name = r.ReadString();
        byte kind = r.ReadByte();
        int len = r.ReadInt32();

        var f = type.GetField(name, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidDataException($"Field '{name}' not found on {type.Name}.");
        var elemType = f.FieldType.GetGenericArguments()[0];
        int elemSize = GetElementSize(elemType);
        int byteLen = len * elemSize;

        var val = f.GetValue(buffer)!;
        if (kind == 1)
        {
          if (len > 0)
          {
            bool created = (bool)f.FieldType.GetProperty(nameof(NativeArray<int>.IsCreated))!.GetValue(val)!;
            int curLen = created ? (int)f.FieldType.GetProperty(nameof(NativeArray<int>.Length))!.GetValue(val)! : 0;
            if (curLen != len)
            {
              // Arrays sized outside Initialize (e.g. masks built lazily from registries) are
              // reallocated to the recorded length rather than rejected.
              if (created) ((IDisposable)val).Dispose();
              val = Activator.CreateInstance(f.FieldType, len, Allocator.Persistent, NativeArrayOptions.UninitializedMemory)!;
              f.SetValue(buffer, val);
            }
            ReadRaw(r, GetArrayPtr(f.FieldType, val), byteLen);
          }
        }
        else
        {
          f.FieldType.GetMethod(nameof(NativeList<int>.Resize), new[] { typeof(int), typeof(NativeArrayOptions) })!
            .Invoke(val, new object[] { len, NativeArrayOptions.UninitializedMemory });
          f.SetValue(buffer, val);
          if (len > 0)
            ReadRaw(r, GetListPtr(f.FieldType, val), byteLen);
        }
      }
    }

    private static int GetElementSize(Type elemType)
      => elemType == typeof(bool) ? 1 : Marshal.SizeOf(elemType);

    private static void* GetArrayPtr(Type nativeArrayType, object boxed)
    {
      var method = typeof(NativeArrayUnsafeUtility).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .First(m => m.Name == nameof(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr)
                 && m.IsGenericMethodDefinition
                 && m.GetParameters().Length == 1
                 && m.GetParameters()[0].ParameterType.IsGenericType
                 && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(NativeArray<>))
        .MakeGenericMethod(nativeArrayType.GetGenericArguments()[0]);
      return Pointer.Unbox(method.Invoke(null, new[] { boxed })!);
    }

    private static void* GetListPtr(Type nativeListType, object boxed)
    {
      var method = typeof(NativeListUnsafeUtility).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .First(m => m.Name == nameof(NativeListUnsafeUtility.GetUnsafePtr)
                 && m.IsGenericMethodDefinition
                 && m.GetParameters().Length == 1
                 && m.GetParameters()[0].ParameterType.IsGenericType
                 && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(NativeList<>))
        .MakeGenericMethod(nativeListType.GetGenericArguments()[0]);
      return Pointer.Unbox(method.Invoke(null, new[] { boxed })!);
    }

    private static void WriteRaw(BinaryWriter w, void* ptr, int byteCount)
    {
      var span = new ReadOnlySpan<byte>(ptr, byteCount);
      w.Write(span);
    }

    private static void ReadRaw(BinaryReader r, void* ptr, int byteCount)
    {
      var span = new Span<byte>(ptr, byteCount);
      int read = 0;
      while (read < byteCount)
      {
        int n = r.BaseStream.Read(span.Slice(read));
        if (n == 0) throw new EndOfStreamException("Unexpected end of snapshot file.");
        read += n;
      }
    }

    private sealed class AmbientDto
    {
      public string Name = string.Empty;
      public float TemperatureK;
      public float TotalPressureKpa;
      public List<ExternalEnvironment.GasProportion>? GasProportions;
    }
  }
}
