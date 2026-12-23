using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SolarWeb.Pneuma.Scheduling
{
  /// <summary>
  /// Compiles Pneuma's methods on a background thread, so the first step after a save loads does not
  /// stop to compile them all on the main thread. This only changes when the code is compiled: hot
  /// methods still move to profile-guided code later as usual. A host can pass its own methods along;
  /// ones marked AggressiveOptimization come out fully optimized.
  /// </summary>
  public static class JitWarmup
  {
    private static int started;

    /// <summary>Starts the warm-up once per process; later calls do nothing.</summary>
    public static Thread? Start(params MethodBase[] hostMethods)
    {
      if (Interlocked.Exchange(ref started, 1) != 0) return null;
      var thread = new Thread(() =>
      {
        foreach (var method in hostMethods) TryCompile(method);
        CompileAll();
      }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Pneuma JIT warm-up" };
      thread.Start();
      return thread;
    }

    /// <summary>Compiles every non-generic method in the assembly. Returns how many were compiled.</summary>
    public static int CompileAll()
    {
      int compiled = 0;
      const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
      Type[] types;
      try { types = typeof(JitWarmup).Assembly.GetTypes(); }
      catch (ReflectionTypeLoadException e) { types = Array.FindAll(e.Types, t => t != null)!; }

      foreach (var type in types)
      {
        if (type.ContainsGenericParameters || type.IsInterface) continue;
        foreach (var method in type.GetMethods(Declared))
        {
          if (method.IsAbstract || method.ContainsGenericParameters) continue;
          if (TryCompile(method)) compiled++;
        }
      }
      return compiled;
    }

    private static bool TryCompile(MethodBase method)
    {
      // A method that cannot be compiled ahead of time is compiled on first call, as it would be anyway.
      try { RuntimeHelpers.PrepareMethod(method.MethodHandle); return true; }
      catch (Exception) { return false; }
    }
  }
}
