using System;
using System.Linq;
using Microsoft.Diagnostics.Runtime;

// Usage: StackDump <pid | dump file> [maxFramesPerThread]
// Attaches to a live process (suspending it briefly) and prints each managed thread's stack and any lock it waits on.
int maxFrames = args.Length > 1 ? int.Parse(args[1]) : 40;
DataTarget target;
if (System.IO.File.Exists(args[0])) target = DataTarget.LoadDump(args[0]);
else
{
int pid = int.Parse(args[0]);
try { target = DataTarget.AttachToProcess(pid, suspend: true); }
catch (Exception ex)
{
    Console.WriteLine("attach failed (" + ex.Message + "), using a process snapshot instead");
    target = DataTarget.CreateSnapshotAndAttach(pid);
}
}
using var _ = target;
foreach (ClrInfo clr in target.ClrVersions)
{
    using ClrRuntime runtime = clr.CreateRuntime();
    Console.WriteLine($"CLR {clr.Version}, {runtime.Threads.Length} threads, heap walkable (no GC running) {runtime.Heap.CanWalkHeap}");
    // Monitors (lock statements): who holds which, and how many wait.
    try
    {
        foreach (SyncBlock sb in runtime.Heap.EnumerateSyncBlocks())
        {
            if (!sb.IsMonitorHeld && sb.WaitingThreadCount == 0) continue;
            ClrThread owner = runtime.Threads.FirstOrDefault(x => x.Address == sb.HoldingThreadAddress);
            Console.WriteLine($"lock {runtime.Heap.GetObjectType(sb.Object)?.Name} 0x{sb.Object:x}: held by managed thread {owner?.ManagedThreadId.ToString() ?? "-"} (recursion {sb.RecursionCount}), {sb.WaitingThreadCount} waiting");
        }
    }
    catch (Exception ex) { Console.WriteLine("sync blocks: " + ex.Message); }
    foreach (ClrThread t in runtime.Threads)
    {
        if (!t.IsAlive) continue;
        var frames = t.EnumerateStackTrace().Take(maxFrames).ToList();
        if (frames.Count == 0 && t.State == 0) continue;
        Console.WriteLine();
        Console.WriteLine($"=== Thread managed={t.ManagedThreadId} os={t.OSThreadId} gc={t.GCMode} {(t.IsFinalizer ? "finalizer" : "")} state={t.State} locks={t.LockCount}");
        foreach (var lockObj in t.EnumerateStackRoots().Take(0)) { }
        foreach (ClrStackFrame f in frames)
        {
            string name = f.Method != null ? $"{f.Method.Type?.Name}.{f.Method.Name}" : $"[{f.Kind}] {f.FrameName}";
            Console.WriteLine("   " + name);
        }
        if (args.Contains("--native")) NativeScan(target, t);
    }
}

// Heuristic native stack (no symbols): every stack slot from the stack pointer upward that points into a loaded
// module, as module+offset. Shows which native DLLs a thread is in, e.g. one stuck in its unload code at exit.
static void NativeScan(DataTarget target, ClrThread t)
{
    var modules = target.EnumerateModules().Where(m => m.ImageSize > 0).OrderBy(m => m.ImageBase).ToArray();
    byte[] ctx = new byte[0x4d0]; // x64 CONTEXT
    if (!target.DataReader.GetThreadContext(t.OSThreadId, 0x10001F, ctx)) { Console.WriteLine("   (no thread context)"); return; }
    ulong rsp = BitConverter.ToUInt64(ctx, 0x98), rip = BitConverter.ToUInt64(ctx, 0xF8);
    string Where(ulong a)
    {
        var m = modules.FirstOrDefault(x => a >= x.ImageBase && a < x.ImageBase + (ulong)x.ImageSize);
        return m == null ? null : System.IO.Path.GetFileName(m.FileName) + "+0x" + (a - m.ImageBase).ToString("x");
    }
    Console.WriteLine("   --- native scan from rsp=0x" + rsp.ToString("x") + ", rip=" + (Where(rip) ?? "0x" + rip.ToString("x")));
    ulong end = t.StackBase != 0 && t.StackBase > rsp ? Math.Min(t.StackBase, rsp + 0x20000) : rsp + 0x8000;
    byte[] buf = new byte[8];
    int shown = 0;
    for (ulong p = rsp; p < end && shown < 80; p += 8)
    {
        if (target.DataReader.Read(p, buf) != 8) break;
        string w = Where(BitConverter.ToUInt64(buf, 0));
        if (w == null) continue;
        Console.WriteLine("   " + w);
        shown++;
    }
}
