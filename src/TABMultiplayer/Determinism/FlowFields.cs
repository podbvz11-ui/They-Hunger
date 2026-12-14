using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using DXVision;
using HarmonyLib;

namespace TABMultiplayer.Determinism
{
    /// <summary>
    /// Wave path speed (to-do, found 2026-12-01). In multiplayer every path search is synchronous (lockstep), and the
    /// game's A* is in effect a full Dijkstra: its heuristic counts cells while a step costs 100 (141 diagonal). A swarm
    /// heads for a Command Center, whose own cell is blocked, so each zombie's search runs through the whole reachable
    /// map, fails, and runs again towards the nearest reachable cell (nearPath): ~28 ms per zombie, ~20 per tick in a wave.
    ///
    /// Here, a search whose target cell is blocked uses a distance field instead: once per (grid, mask, target) per tick,
    /// a Dijkstra from the free cells nearest the target (the game's own heuristic) with the game's own moves (8
    /// directions, 100/141, no corner cutting), grown only as far as the searches of that tick need (Settle; They Hunger,
    /// 2026-12-12: zombies at the walls ask for the wall next to them, and whole-map fields cost 55-70 ms per tick).
    /// Every zombie of the wave then walks it downhill. A zombie in a region that
    /// cannot reach those cells (e.g. a walled base) gets a field of its region towards its cell nearest the target, as
    /// the game's nearPath does: it goes to the wall. The answer has the game's format (turning points, then the end).
    /// Only the grid decides (no timing, no thread order): the same on every PC.
    /// </summary>
    internal static class FlowFields
    {
        private const int Inf = int.MaxValue;
        private const int SeedRadius = 48;
        private static readonly int[,] Dir = { { 0, -1 }, { 1, 0 }, { 0, 1 }, { -1, 0 }, { 1, -1 }, { 1, 1 }, { -1, 1 }, { -1, -1 } };

        private static readonly AccessTools.FieldRef<Dictionary<int, uint[,]>> Grids =
            AccessTools.StaticFieldRefAccess<Dictionary<int, uint[,]>>(AccessTools.Field(typeof(DXWorldGrid), "Grids"));

        private sealed class Target
        {
            public uint[,] Grid;
            public uint Mask;
            public Point End;
            public int W, H;
            public int[] Dist;          // the main field (from the free cells nearest the target), settled as far as asked
            public MinHeap Heap;        // the main field's frontier: it grows only as far as a search needs (Settle)
            public int[] Region;        // region id of cells reached by a region field (0 = none yet)
            public readonly List<int[]> RegionFields = new List<int[]>();
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<(uint[,], uint, int, int), Target> Fields = new Dictionary<(uint[,], uint, int, int), Target>();
        private static readonly Stack<int[]> Pool = new Stack<int[]>(); // under Gate

        private static int[] Take(int n, int fill)
        {
            int[] a = null;
            lock (Gate) if (Pool.Count > 0 && Pool.Peek().Length == n) a = Pool.Pop();
            if (a == null) a = new int[n];
            for (int i = 0; i < n; i++) a[i] = fill;
            return a;
        }

        private static long _tick = -1;
        private static long _paths, _built, _regions, _fallbacks, _buildTicks, _logBucket, _settled;

        public static bool Enabled = true;

        [HarmonyPatch(typeof(DXWorldGrid), nameof(DXWorldGrid.FindPath),
            new[] { typeof(int), typeof(Point), typeof(Point), typeof(uint), typeof(bool), typeof(int?) })]
        private static class FindPathPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First + 100)] // before ParallelZombies' per-worker pathfinder
            private static bool Prefix(int cellSize, Point p1, Point p2, uint mask, bool nearPath, int? maxNodes, ref List<Point> __result)
            {
                if (!Enabled || !DeterministicClock.Enabled || maxNodes.HasValue) return true;
                try
                {
                    uint[,] grid = Grids()?[cellSize];
                    if (grid == null) return true;
                    int w = grid.GetLength(0), h = grid.GetLength(1);
                    if (p2.X < 0 || p2.Y < 0 || p2.X >= w || p2.Y >= h || p1.X < 0 || p1.Y < 0 || p1.X >= w || p1.Y >= h) return true;
                    // Which searches: a blocked target (the expensive kind), or a target that many asked for in the previous
                    // tick (a wave's gathering cell). Both only depend on the simulation: the same on every PC.
                    bool blocked = (grid[p2.X, p2.Y] & mask) != 0;
                    if (!Popular(grid, mask, p2) && !blocked) return true;
                    List<Point> path = Path(grid, mask, p1, p2, nearPath);
                    if (path == null) { Interlocked.Increment(ref _fallbacks); return true; }
                    Interlocked.Increment(ref _paths);
                    __result = path;
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Error("FlowFields: failed, the game's search is used", ex);
                    Enabled = false;
                    return true;
                }
            }
        }

        private const int PopularFrom = 3;
        /// <summary>
        /// The window of earlier ticks the requests are counted over. One tick was too short (2026-12-14, the user's day-71
        /// save): a wave's zombies asked for their gathering cell 0-4 times a tick, so it was seldom "popular", and each of
        /// the game's searches for it (90 cells, a free target: in effect a Dijkstra) took 5-20 ms on one worker while the
        /// others waited (phase A 6-18 ms per tick).
        /// </summary>
        private const int PopularWindow = 60;
        private static Dictionary<(uint[,], uint, int, int), int> _asked = new Dictionary<(uint[,], uint, int, int), int>();
        /// <summary>Requests per target over the last PopularWindow finished ticks, and those ticks' own counts (oldest first).</summary>
        private static readonly Dictionary<(uint[,], uint, int, int), int> AskedRecently = new Dictionary<(uint[,], uint, int, int), int>();
        private static readonly Queue<(long Tick, Dictionary<(uint[,], uint, int, int), int> Counts)> AskedHistory = new Queue<(long, Dictionary<(uint[,], uint, int, int), int>)>();
        private static readonly Stack<Dictionary<(uint[,], uint, int, int), int>> SparePerTick = new Stack<Dictionary<(uint[,], uint, int, int), int>>();
        private static long _askTick = -1;

        /// <summary>
        /// Counts this request; true when this target was asked for at least PopularFrom times in the PopularWindow ticks
        /// before this one. Only finished ticks count, and a tick's requests are the same on every PC whatever the thread
        /// order (the totals do not depend on it): the same answer everywhere.
        /// </summary>
        private static bool Popular(uint[,] grid, uint mask, Point p2)
        {
            long tick = DeterministicClock.Ticks;
            var key = (grid, mask, p2.X, p2.Y);
            lock (Gate)
            {
                if (tick != _askTick)
                {
                    if (tick < _askTick) ClearAsked(); // a new game or a reload
                    else if (_asked.Count > 0)
                    {
                        foreach (var kv in _asked) AskedRecently[kv.Key] = (AskedRecently.TryGetValue(kv.Key, out int r) ? r : 0) + kv.Value;
                        AskedHistory.Enqueue((_askTick, _asked));
                        _asked = SparePerTick.Count > 0 ? SparePerTick.Pop() : new Dictionary<(uint[,], uint, int, int), int>();
                    }
                    while (AskedHistory.Count > 0 && AskedHistory.Peek().Tick < tick - PopularWindow)
                    {
                        var old = AskedHistory.Dequeue().Counts;
                        foreach (var kv in old)
                        {
                            int left = AskedRecently[kv.Key] - kv.Value;
                            if (left > 0) AskedRecently[kv.Key] = left; else AskedRecently.Remove(kv.Key);
                        }
                        old.Clear();
                        if (SparePerTick.Count < 8) SparePerTick.Push(old);
                    }
                    _askTick = tick;
                }
                _asked[key] = (_asked.TryGetValue(key, out int n) ? n : 0) + 1;
                return AskedRecently.TryGetValue(key, out int before) && before >= PopularFrom;
            }
        }

        private static void ClearAsked()
        {
            _asked.Clear();
            AskedRecently.Clear();
            AskedHistory.Clear();
        }

        /// <summary>Every game start (and reload): nothing of an earlier game may decide what this one's searches get.</summary>
        public static void Reset()
        {
            lock (Gate)
            {
                ClearAsked();
                _askTick = -1;
                Fields.Clear();
                _tick = -1;
            }
        }

        private static List<Point> Path(uint[,] grid, uint mask, Point p1, Point p2, bool nearPath)
        {
            Target t = Get(grid, mask, p2);
            lock (t)
            {
                if (Settle(t, p1) != Inf) return Walk(t, t.Dist, p1);
            }
            // Not reachable from the cells next to the target: without nearPath the game finds nothing either.
            if (!nearPath) return null;
            int[] dist = RegionField(t, p1);
            if (dist == null) return null;
            lock (t) return Walk(t, dist, p1);
        }

        /// <summary>
        /// Grows the main field until p1's cost is final; returns it (Inf: p1 cannot reach the seeds).
        /// A wave's zombies mostly ask for the wall or building next to them, so the field stays small; before, every
        /// field ran over the whole map (~27 ms on They Hunger's map, 2-3 new targets per tick at the walls).
        /// The answer is the one the whole field gives: Dijkstra settles cells in cost order (ties by cell), so a settled
        /// cell's cost is final. A cell not settled yet costs at least the frontier, which is at least p1's cost once
        /// the loop ends, so it can never be the best step of the walk from p1 or from any cell on it (those cost less).
        /// How far a field has grown depends only on which searches came, not on their order: the same on every PC.
        /// Under lock (t).
        /// </summary>
        private static int Settle(Target t, Point p1)
        {
            MinHeap heap = t.Heap;
            int[] dist = t.Dist;
            int best = Best(t, dist, p1), pops = 0;
            long t0 = Stopwatch.GetTimestamp();
            while (heap.Count > 0 && heap.PeekKey() < best)
            {
                heap.Pop(out int d0, out int u);
                if (d0 != dist[u]) continue;
                Relax(t, dist, heap, u, d0, null, 0);
                pops++;
                // Only a cell within two steps of p1 changes p1's cost or a neighbour's.
                int ux = u % t.W, uy = u / t.W;
                if (Math.Abs(ux - p1.X) <= 2 && Math.Abs(uy - p1.Y) <= 2) best = Best(t, dist, p1);
            }
            if (pops > 0)
            {
                Interlocked.Add(ref _settled, pops);
                Interlocked.Add(ref _buildTicks, Stopwatch.GetTimestamp() - t0);
            }
            return best;
        }

        /// <summary>One settled cell u: the cells that step onto it get their cost through it.</summary>
        private static void Relax(Target t, int[] dist, MinHeap heap, int u, int d0, int[] region, int regionId)
        {
            int ux = u % t.W, uy = u / t.W;
            for (int d = 0; d < 8; d++)
            {
                // The walker steps from v to u: the same rule backwards (the corner cells are the same two cells).
                int vx = ux - Dir[d, 0], vy = uy - Dir[d, 1];
                if (!Free(t, vx, vy)) continue;
                if (d >= 4 && (!Free(t, ux, vy) || !Free(t, vx, uy))) continue;
                int v = vy * t.W + vx;
                if (region != null && region[v] != regionId) continue;
                int nd = d0 + (d >= 4 ? 141 : 100);
                if (nd < dist[v]) { dist[v] = nd; heap.Push(nd, v); }
            }
        }

        private static Target Get(uint[,] grid, uint mask, Point end)
        {
            long tick = DeterministicClock.Ticks;
            Target t;
            lock (Gate)
            {
                if (tick != _tick)
                {
                    // The grid may have changed: one set of fields per tick (their arrays are reused).
                    foreach (Target old in Fields.Values)
                    {
                        if (old.Dist != null) Pool.Push(old.Dist);
                        foreach (int[] f in old.RegionFields) Pool.Push(f);
                        if (old.Region != null) Pool.Push(old.Region);
                    }
                    while (Pool.Count > 16) Pool.Pop();
                    Fields.Clear();
                    _tick = tick;
                    if (tick / 300 != _logBucket)
                    {
                        _logBucket = tick / 300;
                        if (_paths + _fallbacks > 0)
                            Log.Info("FlowFields at tick " + tick + ": " + _paths + " path(s) from " + _built + " field(s) (" + _settled + " cells settled) and " + _regions + " region field(s) in "
                                     + (_buildTicks * 1000.0 / Stopwatch.Frequency).ToString("0") + " ms; " + _fallbacks + " left to the game's search (last 300 ticks)");
                        _paths = _built = _regions = _fallbacks = _buildTicks = _settled = 0;
                    }
                }
                var key = (grid, mask, end.X, end.Y);
                if (!Fields.TryGetValue(key, out t)) Fields[key] = t = new Target { Grid = grid, Mask = mask, End = end, W = grid.GetLength(0), H = grid.GetLength(1) };
            }
            lock (t)
            {
                if (t.Dist == null)
                {
                    // Only the seeds: Settle grows the field as far as the searches need.
                    long t0 = Stopwatch.GetTimestamp();
                    t.Dist = Take(t.W * t.H, Inf);
                    t.Heap = new MinHeap(4096);
                    foreach (int s in NearestFree(t)) { t.Dist[s] = 0; t.Heap.Push(0, s); }
                    Interlocked.Add(ref _buildTicks, Stopwatch.GetTimestamp() - t0);
                    Interlocked.Increment(ref _built);
                }
            }
            return t;
        }

        private static bool Free(Target t, int x, int y) => x >= 0 && y >= 0 && x < t.W && y < t.H && (t.Grid[x, y] & t.Mask) == 0;

        /// <summary>The game's heuristic ("Fast"): the larger axis distance plus half the smaller.</summary>
        private static int H(int x, int y, Point e)
        {
            int dx = Math.Abs(x - e.X), dy = Math.Abs(y - e.Y);
            return dx > dy ? dx + (dy >> 1) : dy + (dx >> 1);
        }

        private static List<int> NearestFree(Target t)
        {
            var seeds = new List<int>();
            int best = Inf;
            for (int y = Math.Max(0, t.End.Y - SeedRadius); y <= Math.Min(t.H - 1, t.End.Y + SeedRadius); y++)
                for (int x = Math.Max(0, t.End.X - SeedRadius); x <= Math.Min(t.W - 1, t.End.X + SeedRadius); x++)
                {
                    if (!Free(t, x, y)) continue;
                    int h = H(x, y, t.End);
                    if (h < best) { best = h; seeds.Clear(); }
                    if (h == best) seeds.Add(y * t.W + x);
                }
            return seeds;
        }

        /// <summary>Can one step go from (x,y) in direction d? The game's rule: the new cell free, and no corner cutting.</summary>
        private static bool CanStep(Target t, int x, int y, int d, out int nx, out int ny)
        {
            nx = x + Dir[d, 0]; ny = y + Dir[d, 1];
            if (!Free(t, nx, ny)) return false;
            if (d >= 4 && (!Free(t, nx, y) || !Free(t, x, ny))) return false;
            return true;
        }

        /// <summary>Multi-source Dijkstra (reverse: the cost of reaching a seed). Only cells of <paramref name="regionId"/> when given.</summary>
        private static int[] Dijkstra(Target t, List<int> seeds, int[] region, int regionId)
        {
            int n = t.W * t.H;
            int[] dist = Take(n, Inf);
            var heap = new MinHeap(4096);
            foreach (int s in seeds) { dist[s] = 0; heap.Push(0, s); }
            while (heap.Count > 0)
            {
                heap.Pop(out int d0, out int u);
                if (d0 != dist[u]) continue;
                Relax(t, dist, heap, u, d0, region, regionId);
            }
            return dist;
        }

        /// <summary>The cost to the field's seeds from p1 (p1 itself may be blocked: the game does not check the start cell).</summary>
        private static int Best(Target t, int[] dist, Point p1)
        {
            int best = Free(t, p1.X, p1.Y) ? dist[p1.Y * t.W + p1.X] : Inf;
            for (int d = 0; d < 8; d++)
            {
                if (!CanStep(t, p1.X, p1.Y, d, out int nx, out int ny)) continue;
                int v = dist[ny * t.W + nx];
                if (v != Inf) best = Math.Min(best, v + (d >= 4 ? 141 : 100));
            }
            return best;
        }

        /// <summary>A region that cannot reach the target's free cells: its field towards its own cell nearest the target.</summary>
        private static int[] RegionField(Target t, Point p1)
        {
            lock (t)
            {
                if (t.Region == null) t.Region = Take(t.W * t.H, 0);
                // Already labelled from an earlier zombie of this region?
                for (int d = -1; d < 8; d++)
                {
                    int x = d < 0 ? p1.X : p1.X + Dir[d, 0], y = d < 0 ? p1.Y : p1.Y + Dir[d, 1];
                    if (d >= 0 && !CanStep(t, p1.X, p1.Y, d, out x, out y)) continue;
                    if (d < 0 && !Free(t, x, y)) continue;
                    int id = t.Region[y * t.W + x];
                    if (id > 0) return Best(t, t.RegionFields[id - 1], p1) == Inf ? null : t.RegionFields[id - 1];
                }
                // Label p1's region (flood fill with the game's moves) and find its cells nearest the target.
                int regionId = t.RegionFields.Count + 1;
                var stack = new Stack<int>();
                for (int d = -1; d < 8; d++)
                {
                    int x, y;
                    if (d < 0) { x = p1.X; y = p1.Y; if (!Free(t, x, y)) continue; }
                    else if (!CanStep(t, p1.X, p1.Y, d, out x, out y)) continue;
                    int c = y * t.W + x;
                    if (t.Region[c] == 0) { t.Region[c] = regionId; stack.Push(c); }
                }
                if (stack.Count == 0) return null;
                var seeds = new List<int>();
                int best = Inf;
                while (stack.Count > 0)
                {
                    int c = stack.Pop();
                    int cx = c % t.W, cy = c / t.W;
                    int h = H(cx, cy, t.End);
                    if (h < best) { best = h; seeds.Clear(); }
                    if (h == best) seeds.Add(c);
                    for (int d = 0; d < 8; d++)
                    {
                        if (!CanStep(t, cx, cy, d, out int nx, out int ny)) continue;
                        int v = ny * t.W + nx;
                        if (t.Region[v] != 0) continue;
                        t.Region[v] = regionId;
                        stack.Push(v);
                    }
                }
                seeds.Sort(); // the same seeds in the same order on every PC
                long t0 = Stopwatch.GetTimestamp();
                int[] field = Dijkstra(t, seeds, t.Region, regionId);
                Interlocked.Add(ref _buildTicks, Stopwatch.GetTimestamp() - t0);
                Interlocked.Increment(ref _regions);
                t.RegionFields.Add(field);
                return field;
            }
        }

        /// <summary>Downhill from p1 to a seed; the game's format: the turning points, then the last cell.</summary>
        private static List<Point> Walk(Target t, int[] dist, Point p1)
        {
            var cells = new List<Point> { p1 };
            int x = p1.X, y = p1.Y;
            int here = Free(t, x, y) ? dist[y * t.W + x] : Inf;
            for (int guard = t.W * t.H; guard > 0 && here != 0; guard--)
            {
                int bestD = -1, bestV = Inf, bx = 0, by = 0;
                for (int d = 0; d < 8; d++)
                {
                    if (!CanStep(t, x, y, d, out int nx, out int ny)) continue;
                    int v = dist[ny * t.W + nx];
                    if (v == Inf) continue;
                    int total = v + (d >= 4 ? 141 : 100);
                    if (total < bestV) { bestV = total; bestD = d; bx = nx; by = ny; }
                }
                if (bestD < 0 || (here != Inf && dist[by * t.W + bx] >= here)) break;
                x = bx; y = by;
                here = dist[y * t.W + x];
                cells.Add(new Point(x, y));
            }
            if (here != 0) return null;
            var result = new List<Point>();
            if (cells.Count == 1) { result.Add(p1); return result; }
            for (int i = 1; i < cells.Count - 1; i++)
            {
                Point a = cells[i - 1], b = cells[i], c = cells[i + 1];
                if (b.X - a.X != c.X - b.X || b.Y - a.Y != c.Y - b.Y) result.Add(b);
            }
            result.Add(cells[cells.Count - 1]);
            return result;
        }

        /// <summary>Binary heap of (distance, cell), ties by cell: the same order everywhere.</summary>
        private sealed class MinHeap
        {
            private long[] _items;
            public int Count;
            public MinHeap(int capacity) { _items = new long[capacity]; }
            public int PeekKey() => (int)(_items[0] >> 32);
            public void Push(int d, int cell)
            {
                if (Count == _items.Length) Array.Resize(ref _items, Count * 2);
                long item = ((long)d << 32) | (uint)cell;
                int i = Count++;
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (_items[parent] <= item) break;
                    _items[i] = _items[parent];
                    i = parent;
                }
                _items[i] = item;
            }
            public void Pop(out int d, out int cell)
            {
                long top = _items[0];
                d = (int)(top >> 32); cell = (int)(uint)top;
                long last = _items[--Count];
                int i = 0;
                while (true)
                {
                    int l = 2 * i + 1;
                    if (l >= Count) break;
                    int r = l + 1;
                    int m = r < Count && _items[r] < _items[l] ? r : l;
                    if (_items[m] >= last) break;
                    _items[i] = _items[m];
                    i = m;
                }
                if (Count > 0) _items[i] = last;
            }
        }
    }
}
