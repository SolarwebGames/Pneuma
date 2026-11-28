using System;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Scheduling
{
  /// <summary>
  /// Shared scheduling mode flag synced from <c>AtmosphereManager.SequentialMode</c> at the start
  /// of each tick. When true, <see cref="JobParallelForBatchExtensions"/>' <c>ScheduleOrRun*</c>
  /// helpers execute directly on the calling thread instead of dispatching through
  /// <c>WaylithJobRuntime</c>, eliminating runner rental, lock, and thread-wakeup overhead.
  /// </summary>
  public static class JobScheduling
  {
    public static bool SequentialMode = true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ComputeAdaptiveBatchSize(int itemCount, int minBatchSize)
    {
      int targetChunks = Environment.ProcessorCount * 2;
      int adaptive = (itemCount + targetChunks - 1) / targetChunks;
      return Math.Max(minBatchSize, adaptive);
    }
  }
  /// <summary>
  /// A job executed over contiguous ranges rather than single indices.
  ///
  /// RimWorld 1.7's Unity compatibility layer provides <c>IJob</c>, <c>IJobFor</c>,
  /// <c>IJobParallelFor</c> and <c>IJobParallelForDefer</c>, but not <c>IJobParallelForBatch</c> —
  /// vanilla does not use it either. Pneuma does, in its three hottest jobs
  /// (<c>ComputeRegionGasDiffusion</c>, <c>ApplyConservativeRegionFlux</c>,
  /// <c>SyncAndPrecomputeRegions</c>), which process a whole range per call so they can hoist row
  /// pointers and reuse stack scratch across the range.
  /// </summary>
  public interface IJobParallelForBatch
  {
    void Execute(int startIndex, int count);
  }

  /// <summary>
  /// Presents an <see cref="IJobParallelForBatch"/> to the host scheduler as a per-index job, where
  /// each "index" is one batch.
  ///
  /// This is what preserves the batch-size contract. Every one of Pneuma's batch jobs does
  /// <c>stackalloc</c> sized by its own <c>MaxBatch</c> constant and indexes that scratch with
  /// <c>i - startIndex</c>, so being handed a <c>count</c> larger than the requested batch would
  /// overrun the stack silently. Deriving <c>start</c> from the batch index makes
  /// <c>count &lt;= batchSize</c> true by construction rather than by the scheduler's good behaviour.
  /// </summary>
  internal struct BatchJobAdapter<T> : IJobParallelFor where T : struct, IJobParallelForBatch
  {
    public T Inner;
    public int TotalLength;
    public int BatchSize;

    public void Execute(int batchIndex)
    {
      int start = batchIndex * BatchSize;
      int count = Math.Min(BatchSize, TotalLength - start);
      if (count > 0) Inner.Execute(start, count);
    }
  }

  public static class JobParallelForBatchExtensions
  {
    /// <summary>
    /// Schedules <paramref name="job"/> over <paramref name="arrayLength"/> elements in batches of
    /// <paramref name="indicesPerJobCount"/>. Signature mirrors Unity's so the existing call sites
    /// are unchanged.
    ///
    /// The host scheduler is given one work item per batch (inner loop count 1); batching is already
    /// expressed by the adapter, so asking it to group batches further would break the contract
    /// above.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JobHandle ScheduleBatch<T>(this T job, int arrayLength, int indicesPerJobCount,
                                             JobHandle dependsOn = default)
        where T : struct, IJobParallelForBatch
    {
      if (arrayLength <= 0) return dependsOn;
      if (indicesPerJobCount <= 0)
        throw new ArgumentOutOfRangeException(nameof(indicesPerJobCount), indicesPerJobCount,
            "Batch size must be positive; it sizes the job's stack scratch.");

      int batchCount = (arrayLength + indicesPerJobCount - 1) / indicesPerJobCount;

      return new BatchJobAdapter<T>
      {
        Inner = job,
        TotalLength = arrayLength,
        BatchSize = indicesPerJobCount
      }.Schedule(batchCount, 1, dependsOn);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RunBatch<T>(this T job, int arrayLength, int indicesPerJobCount)
        where T : struct, IJobParallelForBatch
    {
      if (arrayLength <= 0) return;
      if (indicesPerJobCount <= 0)
        throw new ArgumentOutOfRangeException(nameof(indicesPerJobCount), indicesPerJobCount,
            "Batch size must be positive; it sizes the job's stack scratch.");

      for (int start = 0; start < arrayLength; start += indicesPerJobCount)
      {
        int count = Math.Min(indicesPerJobCount, arrayLength - start);
        job.Execute(start, count);
      }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JobHandle ScheduleOrRunBatch<T>(this T job, int arrayLength, int indicesPerJobCount,
                                                  JobHandle dependsOn = default)
        where T : struct, IJobParallelForBatch
    {
      if (JobScheduling.SequentialMode)
      {
        dependsOn.Complete();
        job.RunBatch(arrayLength, indicesPerJobCount);
        return default;
      }
      return job.ScheduleBatch(arrayLength, indicesPerJobCount, dependsOn);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JobHandle ScheduleOrRun<T>(this T job, JobHandle dependsOn = default)
        where T : struct, IJob
    {
      if (JobScheduling.SequentialMode)
      {
        dependsOn.Complete();
        job.Run();
        return default;
      }
      return job.Schedule(dependsOn);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JobHandle ScheduleOrRun<T>(this T job, int arrayLength, int minBatchSize,
                                             JobHandle dependsOn = default)
        where T : struct, IJobParallelFor
    {
      if (JobScheduling.SequentialMode)
      {
        dependsOn.Complete();
        if (arrayLength > 0) job.Run(arrayLength);
        return default;
      }
      if (arrayLength <= 0) return dependsOn;
      return job.Schedule(arrayLength, JobScheduling.ComputeAdaptiveBatchSize(arrayLength, minBatchSize), dependsOn);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JobHandle ScheduleOrRun<T, TElement>(this T job, NativeList<TElement> list, int minBatchSize,
                                                       JobHandle dependsOn = default)
        where T : struct, IJobParallelForDefer
        where TElement : unmanaged
    {
      if (JobScheduling.SequentialMode)
      {
        dependsOn.Complete();
        int len = list.Length;
        for (int i = 0; i < len; i++) job.Execute(i);
        return default;
      }
      return job.Schedule(list, minBatchSize, dependsOn);
    }
  }
}
