using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Characterisation tests for how RimWorld 1.7's Unity compatibility layer actually schedules each
  /// job interface Pneuma uses.
  ///
  /// These assert observed behaviour, not desired behaviour. The point is that the compat layer's
  /// scheduling is invisible from Pneuma's source — a job that looks parallel may not be — and that
  /// is exactly the sort of thing that changes silently under a game update. If one of these fails
  /// after an update, the behaviour changed; read the message and re-decide, do not "fix" the test.
  ///
  /// Measured results on an 8-logical-core machine: IJobParallelFor and Pneuma's ScheduleBatch each
  /// run on 8 threads, IJobParallelForDefer on 7.
  ///
  /// The 8 is Waylith's `ProcessorCount - 1` workers plus the scheduling thread, which participates
  /// via `WaitForCompletion(allowStealing: true)`. The deferred path's 7 is the worker pool without
  /// the scheduling thread, consistent with it resolving the deferred length first and then fanning
  /// out — you cannot pre-split a range whose length is not known until the dependency completes.
  ///
  /// This test exists because reading the IL alone got it wrong. `IJobParallelForDeferExtensions`
  /// calls the single-action `UnityJobScheduling.Schedule`, which reads like "deferred jobs are
  /// serial" — it is not, because the action it schedules fans out once it knows the count. All
  /// three interfaces are genuinely parallel. Measure the scheduler; do not infer it.
  /// </summary>
  [TestFixture]
  public class SchedulerBehaviourTests
  {
    private const int Elements = 4096;
    private const int BatchSize = 32;

    /// <summary>
    /// Enough per-index work that a parallel scheduler has a reason to hand chunks to more than one
    /// worker. With a trivial body one thread can drain the whole range before any other claims a
    /// chunk, which would make a working parallel path look serial.
    /// </summary>
    private const int SpinPerIndex = 2000;

    private static int Spin(int seed)
    {
      int acc = seed;
      for (int k = 0; k < SpinPerIndex; k++) acc = acc * 1664525 + 1013904223;
      return acc;
    }

    private struct ThreadProbeParallelFor : IJobParallelFor
    {
      public NativeArray<int> ThreadIds;
      public NativeArray<int> Sink;

      public void Execute(int i)
      {
        ThreadIds[i] = Environment.CurrentManagedThreadId;
        Sink[i] = Spin(i);
      }
    }

    private struct ThreadProbeDefer : IJobParallelForDefer
    {
      public NativeArray<int> ThreadIds;
      public NativeArray<int> Sink;

      public void Execute(int i)
      {
        ThreadIds[i] = Environment.CurrentManagedThreadId;
        Sink[i] = Spin(i);
      }
    }

    private struct ThreadProbeBatch : SolarWeb.Pneuma.Scheduling.IJobParallelForBatch
    {
      public NativeArray<int> ThreadIds;
      public NativeArray<int> Sink;

      public void Execute(int startIndex, int count)
      {
        int id = Environment.CurrentManagedThreadId;
        for (int i = startIndex; i < startIndex + count; i++)
        {
          ThreadIds[i] = id;
          Sink[i] = Spin(i);
        }
      }
    }

    private static int DistinctThreads(NativeArray<int> ids)
    {
      var seen = new HashSet<int>();
      for (int i = 0; i < ids.Length; i++) seen.Add(ids[i]);
      return seen.Count;
    }

    [Test]
    public void ParallelFor_RunsOnMultipleThreads()
    {
      var ids = new NativeArray<int>(Elements, Allocator.Persistent);
      var sink = new NativeArray<int>(Elements, Allocator.Persistent);
      try
      {
        new ThreadProbeParallelFor { ThreadIds = ids, Sink = sink }
            .Schedule(Elements, BatchSize).Complete();

        int threads = DistinctThreads(ids);
        TestContext.WriteLine($"IJobParallelFor distinct threads = {threads} " +
                              $"(ProcessorCount = {Environment.ProcessorCount})");

        // The control. If this is 1 the whole parallel path is dead, not just the deferred one, and
        // every conclusion drawn from the other tests here is suspect.
        Assert.That(threads, Is.GreaterThan(1),
            "IJobParallelFor ran on a single thread. The compat layer's parallel scheduling is not " +
            "working at all, which invalidates the deferred-vs-parallel comparison below.");
      }
      finally { ids.Dispose(); sink.Dispose(); }
    }

    [Test]
    public void ScheduleBatch_RunsOnMultipleThreads()
    {
      var ids = new NativeArray<int>(Elements, Allocator.Persistent);
      var sink = new NativeArray<int>(Elements, Allocator.Persistent);
      try
      {
        new ThreadProbeBatch { ThreadIds = ids, Sink = sink }
            .ScheduleBatch(Elements, BatchSize).Complete();

        int threads = DistinctThreads(ids);
        TestContext.WriteLine($"IJobParallelForBatch (Pneuma ScheduleBatch) distinct threads = {threads}");

        // Pneuma's own ScheduleBatch wraps the job in BatchJobAdapter<T> and goes out through
        // IJobParallelFor, so this should behave like the control above. Pneuma's three hottest jobs
        // take this path.
        Assert.That(threads, Is.GreaterThan(1),
            "Pneuma's ScheduleBatch ran on a single thread. Its three hottest jobs " +
            "(ComputeRegionGasDiffusion, SyncAndPrecomputeRegions, ApplyConservativeRegionFlux) " +
            "all use this path.");
      }
      finally { ids.Dispose(); sink.Dispose(); }
    }

    [Test]
    public void ParallelForDefer_ThreadCount_IsCharacterised()
    {
      var ids = new NativeArray<int>(Elements, Allocator.Persistent);
      var sink = new NativeArray<int>(Elements, Allocator.Persistent);
      var length = new NativeList<int>(Elements, Allocator.Persistent);
      try
      {
        for (int i = 0; i < Elements; i++) length.Add(i);

        new ThreadProbeDefer { ThreadIds = ids, Sink = sink }
            .Schedule(length, BatchSize).Complete();

        int threads = DistinctThreads(ids);
        TestContext.WriteLine($"IJobParallelForDefer distinct threads = {threads}");

        // Every index must still have been visited, whatever the thread count.
        for (int i = 0; i < Elements; i++)
          Assert.That(ids[i], Is.Not.Zero, $"index {i} was never executed");

        // Deferred jobs ARE parallel, despite the single-action Schedule call in the shim's IL.
        // Asserting "more than one" rather than an exact count: the number tracks
        // Environment.ProcessorCount and whether the scheduling thread steals, both machine-specific.
        Assert.That(threads, Is.GreaterThan(1),
            $"IJobParallelForDefer ran on {threads} thread(s). It has always been parallel here. " +
            "If this drops to 1, the 13 IJobParallelForDefer jobs — including ApplyRegionThermalFlux, " +
            "ApplyRegionAdvectiveThermal and the phase-transition and combustion jobs — have lost " +
            "their parallelism, and routing them through WaylithJobRuntime.ScheduleForDeferred " +
            "becomes worth doing.");
      }
      finally { ids.Dispose(); sink.Dispose(); length.Dispose(); }
    }
  }
}
