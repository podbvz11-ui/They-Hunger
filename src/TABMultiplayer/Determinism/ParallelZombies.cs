using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Behaviours;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Determinism
{
    /// <summary>
    /// Zombies on all cores, with the same result on every PC (user, 2026-12-01; research in docs/parallel-zombies.md).
    ///
    /// The logic loop no longer updates zombies in its own pass: it only collects them (FastEntityUpdate). Right after
    /// the pass, before the end-of-update handlers, this runs:
    ///  - phase A, in parallel: each zombie first checks whether it is "active" (has an enemy or a target, is dying,
    ///    burning or jumping). Active zombies are left for phase B. The quiet ones update now. A quiet zombie only changes
    ///    itself: everything that reaches outside it (a hit, damage, work queued for a later frame, an effect, a sound,
    ///    physics, the activity map, the swarm flag, a move between grid cells) is caught and put in its own buffer.
    ///    Random numbers and new IDs come from its own generators, seeded from (game seed, tick, zombie ID), so it does not
    ///    matter which core runs it, or when.
    ///  - phase B, one by one in list order: an active zombie updates with the game's own code; a quiet one gets its
    ///    buffer replayed.
    /// Non-zombies update one by one before, as before. The order differs from the old one-by-one order, but it is the
    /// same on every PC. Old recordings (replays) of a game therefore no longer match.
    /// </summary>
    internal static class ParallelZombies
    {
        public static bool Enabled;
        private static int _workers;
        private static int _seed;

        /// <summary>
        /// The zombies of this tick, in list order. Speed (2026-12-03): a List&lt;DXEntity&gt; store checks the element type,
        /// which reads each zombie's type from memory (a cache miss each: ~3.5 ms per tick for ~50,000 zombies). A field of a
        /// struct has no such check.
        /// </summary>
        private sealed class EntityRefs
        {
            private struct Ref { public DXEntity E; }
            private Ref[] _a = new Ref[32768];
            private int _n;
            public int Count => _n;
            public DXEntity this[int i] => _a[i].E;
            public void Add(DXEntity e)
            {
                if (_n == _a.Length) Array.Resize(ref _a, _n * 2);
                _a[_n++].E = e;
            }
            public void Clear() { Array.Clear(_a, 0, _n); _n = 0; }
            public void Trim(int count) { if (_n > count) { Array.Clear(_a, count, _n - count); _n = count; } }
        }

        private static readonly EntityRefs Collected = new EntityRefs();
        private static List<Action>[] _buffers = new List<Action>[0];
        private static bool[] _active = new bool[0];

        private static readonly Func<DXEntity, bool> FreeingToPool =
            AccessTools.MethodDelegate<Func<DXEntity, bool>>(AccessTools.PropertyGetter(typeof(DXEntity), "FreeingToPool"));

        private static readonly Action<DXEntity> Isolated =
            AccessTools.MethodDelegate<Action<DXEntity>>(AccessTools.Method(typeof(DXGame), "UpdateEntityIsolated"));

        // statistics (logged every 300 ticks)
        private static int _gcLog0, _gcLog1, _gcLog2;
        private static long _quiet, _activeCount, _deferred, _ids, _phaseATicks, _phaseBTicks, _ticks, _faults, _paths, _pathsFailed, _pathTicks;
        private static int _slowPathLogs;
        private static readonly Dictionary<string, long> DeferredKinds = new Dictionary<string, long>();

        private sealed class Ctx
        {
            public DXEntity Entity;
            public ulong Id;
            public int Index;
            public int Epoch;
            public List<Action> Buffer;
            public readonly DXRandom Behaviour = new DXRandom(1), Global = new DXRandom(2), Scene = new DXRandom(3);
            public int SeededBehaviour = -1, SeededGlobal = -1, SeededScene = -1;
            public uint IdCounter;
        }

        [ThreadStatic] private static Ctx _ctx;      // set while this thread runs a zombie in phase A
        [ThreadStatic] private static Ctx _threadCtx; // this worker's reusable context

        public static bool InPhaseA => _ctx != null;

        public static void Reset(bool enabled, int seed, int workers)
        {
            Enabled = enabled;
            _seed = seed;
            _workers = workers > 0 ? workers : Math.Max(1, Math.Min(15, Environment.ProcessorCount - 1));
            Collected.Clear();
            // The far-zombie map is a static that survives a level load: a game started (or reloaded) within 30 ticks of the
            // last map's tick number kept the old level's map for up to 30 ticks (determinism rule: reset at every game start).
            _occupiedTick = long.MinValue;
            _occupied = new bool[0];
            _blocksW = _blocksH = 0;
            HiddenStateProbe.Reset();
            _quiet = _activeCount = _deferred = _ids = _phaseATicks = _phaseBTicks = _ticks = _faults = 0;
            lock (DeferredKinds) DeferredKinds.Clear();
            if (enabled) Log.Info("ParallelZombies: on, " + _workers + " worker(s)");
        }

        /// <summary>
        /// Work on all cores where every index only touches its own item (results the same whatever runs where).
        /// The game's own parallel helpers run inline on the workers.
        /// </summary>
        public static void For(int n, Action<int> body)
        {
            int chunk = 512;
            int chunks = (n + chunk - 1) / chunk;
            Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = _workers }, c =>
            {
                SequentialPhysics.EnterNested();
                try
                {
                    int end = Math.Min(n, (c + 1) * chunk);
                    for (int i = c * chunk; i < end; i++) body(i);
                }
                finally { SequentialPhysics.LeaveNested(); }
            });
        }

        /// <summary>The logic loop, per entity: a zombie is collected for the zombie phase instead of updated now.</summary>
        /// <summary>FastEntityUpdate's parallel pass: a zombie it already recognised (RunQuiet checks Disposed / FreeingToPool itself).</summary>
        public static void CollectKnownZombie(DXEntity zombie) => Collected.Add(zombie);
        public static int CollectedCount => Collected.Count;
        public static void TrimCollected(int count) => Collected.Trim(count);

        public static bool Collect(DXEntity entity)
        {
            if (!Enabled || !DXGame.IsIADeterministic || !(entity is Zombie)) return false;
            Collected.Add(entity);
            return true;
        }

        /// <summary>Inserted into the logic task right after the entity pass.</summary>
        public static void RunPhase()
        {
            FastEntityUpdate.EndPass(); // profiler
            if (Collected.Count == 0) return;
            int n = Collected.Count;
            try
            {
                if (_buffers.Length < n)
                {
                    int size = Math.Max(n, _buffers.Length * 2);
                    var b = new List<Action>[size];
                    Array.Copy(_buffers, b, _buffers.Length);
                    _buffers = b;
                    _active = new bool[size];
                }
                Settlements.SwarmTargets.Warm(); // a per-tick cache: fill it before many threads read it
                if (PerformanceMode) UpdateOccupied(DeterministicClock.Ticks);

                long t0 = Stopwatch.GetTimestamp();
                long allocA = Profiler.Allocated;
                long tick = DeterministicClock.Ticks;
                int chunk = 32;
                int chunks = (n + chunk - 1) / chunk;
                Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = _workers }, c =>
                {
                    Ctx ctx = _threadCtx ?? (_threadCtx = new Ctx());
                    SequentialPhysics.EnterNested(); // the game's own parallel helpers run inline on a worker
                    try
                    {
                        int end = Math.Min(n, (c + 1) * chunk);
                        for (int i = c * chunk; i < end; i++) RunQuiet(ctx, i, tick);
                    }
                    finally { SequentialPhysics.LeaveNested(); }
                });
                long t1 = Stopwatch.GetTimestamp();
                Profiler.AddAlloc("zombie phase A (drawing allocates next to it)", allocA);

                // phase B: in list order, on this (the logic) thread
                for (int i = 0; i < n; i++)
                {
                    DXEntity e = Collected[i];
                    if (_active[i])
                    {
                        _activeCount++;
                        if (!e.Disposed && !FreeingToPool(e)) Isolated(e);
                    }
                    else
                    {
                        List<Action> buffer = _buffers[i];
                        if (buffer == null || buffer.Count == 0) continue;
                        foreach (Action a in buffer)
                        {
                            try { a(); }
                            catch (Exception ex) { _faults++; if (_faults < 20) Log.Error("ParallelZombies: a deferred action of #" + e.ID + " failed", ex); }
                        }
                        buffer.Clear();
                    }
                }
                if (_probeDraws != null) LogProbeDraws(tick);
                _probeDraws = SimRandom.ProbeFrom > 0 && SimRandom.InProbeWindow((int)tick + 1, 100) ? new System.Collections.Concurrent.ConcurrentQueue<KeyValuePair<ulong, int>>() : null;
                _phaseATicks += t1 - t0;
                if (Profiler.Enabled) { Profiler.Add("zombies:phase A (parallel)", t1 - t0); Profiler.Add("zombies:phase B (active + deferred)", Stopwatch.GetTimestamp() - t1); }
                _phaseBTicks += Stopwatch.GetTimestamp() - t1;
                PhysicsSleep.StepBodiless(); // far zombies without a body walk here (test switch TestFarZombiesNoBody)
                _ticks++;
                if (_ticks % 300 == 0) LogStats();
            }
            finally
            {
                Collected.Clear();
            }
        }

        private static void RunQuiet(Ctx ctx, int i, long tick)
        {
            DXEntity e = Collected[i];
            _active[i] = false;
            if (e == null || e.Disposed || FreeingToPool(e)) return;
            // Performance mode: a zombie far from every colony thinks on every 2nd tick only (see UpdateOccupied). Checked
            // first: the cheap test spares the resting ones the active check too (2026-12-02: that check was most of the cost).
            if (PerformanceMode && ((DXGame.Current.IAIterationInt + e.HashCode) & FarEveryMask) != 0 && IsFar(e)) { Interlocked.Increment(ref _skipped); return; }
            if (HiddenStateProbe.Wanted) HiddenStateProbe.MarkRun(e, tick);
            if (IsActive(e)) { _active[i] = true; return; }
            Interlocked.Increment(ref _quiet);
            List<Action> buffer = _buffers[i] ?? (_buffers[i] = new List<Action>(2));
            ctx.Entity = e;
            ctx.Id = e.ID;
            ctx.Index = i;
            ctx.Epoch = unchecked(ctx.Epoch + 1);
            ctx.Buffer = buffer;
            ctx.IdCounter = 0;
            DXBehaviour<BData>._GlobalRandom = ctx.Behaviour;
            _tick = tick;
            _ctx = ctx;
            try { Isolated(e); }
            catch (Exception ex) { Interlocked.Increment(ref _faults); Log.Error("ParallelZombies: zombie #" + e.ID + " failed in the parallel phase", ex); }
            finally { _ctx = null; ctx.Entity = null; ctx.Buffer = null; }
        }

        // ---------------- performance mode (user, 2026-12-02: host's lobby option, off by default) ----------------

        /// <summary>
        /// On: a quiet zombie (not active, see IsActive) more than <see cref="NearCells"/> cells from every unit and building of
        /// the players runs its update only on ticks where (tick + its hash) is even, so half of them per tick. A reaction comes
        /// at most one tick (33 ms) later; checks the game makes every N ticks keep their moments (even N) or come half as often
        /// (odd N), only for such zombies. Everything is decided from the simulation, so the same on every PC.
        /// </summary>
        public static bool PerformanceMode;

        /// <summary>How often a far quiet zombie thinks (ini TestFarZombieEvery: 4 = every 4th tick, the default since 2026-12-03 by the
        /// user's choice; 2 = every 2nd). Reactions far from the players come up to 1/10 s later.</summary>
        public static int FarEveryMask = 3;
        private const int NearCells = 32, Block = 8;
        private static bool[] _occupied = new bool[0];
        private static int _blocksW, _blocksH;
        private static long _occupiedTick = long.MinValue, _skipped;

        /// <summary>Every 30 ticks: the 8x8-cell blocks within NearCells of a player's unit or building.</summary>
        private static void UpdateOccupied(long tick)
        {
            if (tick >= _occupiedTick && tick < _occupiedTick + 30 && _occupied.Length > 0) return;
            List<DXEntity>[,] grid = DeterministicClock.EntitiesAtCell();
            if (grid == null) return;
            _blocksW = (grid.GetLength(0) + Block - 1) / Block;
            _blocksH = (grid.GetLength(1) + Block - 1) / Block;
            if (_occupied.Length != _blocksW * _blocksH) _occupied = new bool[_blocksW * _blocksH];
            else Array.Clear(_occupied, 0, _occupied.Length);
            int r = (NearCells + Block - 1) / Block;
            foreach (DXEntity e in DXGame.Current.Entities)
            {
                if (!(e is ZXEntity z) || z.Disposed || z._Team != ZXTeamType.Player) continue;
                int bx = z.Cell.X / Block, by = z.Cell.Y / Block;
                for (int x = Math.Max(0, bx - r); x <= Math.Min(_blocksW - 1, bx + r); x++)
                for (int y = Math.Max(0, by - r); y <= Math.Min(_blocksH - 1, by + r); y++)
                    _occupied[x * _blocksH + y] = true;
            }
            _occupiedTick = tick;
        }

        internal static bool IsFar(DXEntity e)
        {
            int bx = e.Cell.X / Block, by = e.Cell.Y / Block;
            if (bx < 0 || by < 0 || bx >= _blocksW || by >= _blocksH) return false;
            return !_occupied[bx * _blocksH + by];
        }

        [ThreadStatic] private static long _tick;

        /// <summary>
        /// Active zombies update one by one in phase B with the game's own code: they can hit, die or burn. Reads only the
        /// zombie's own state, which nothing changes during phase A (damage from others is deferred).
        /// </summary>

        /// <summary>Test (ini TestCheckCachedComponents): log once when a cached component field differs from GetComponent.</summary>
        public static bool CheckCachedComponents;
        private static int _cachedMismatches;
        private static void CheckCached(ZXEntity z, CInflamable f, CMovable m, CEntityWatcher w, CBehaviour b)
        {
            if (f != z.GetComponent<CInflamable>() || m != z.GetComponent<CMovable>() || w != z.GetComponent<CEntityWatcher>() || b != z.GetComponent<CBehaviour>())
                if (Interlocked.Increment(ref _cachedMismatches) <= 5) Log.Error("ParallelZombies: cached component differs from GetComponent on " + z.Template?.Name + " #" + z.ID);
        }
        private static bool IsActive(DXEntity e)
        {
            if (!(e is ZXEntity z)) return true;
            CLife life = z.get_CLife();
            if (life != null && (!life.IsAlive || life._LifeOffset != 0 || life._FutureDamage != 0)) return true;
            // Speed (2026-12-03, sampled: ~5% of phase A was these lookups): the entity's cached component fields, not GetComponent<T>.
            CInflamable fire = z.get_CInflamable();
            if (fire != null && fire.IsBurning) return true;
            CMovable movable = z.get_CMovable();
            if (movable != null && movable.IsJumping) return true;
            CEntityWatcher watcher = z.get_CEntityWatcher();
            if (watcher != null && watcher._NearestEntityEnemy != null) return true;
            CBehaviour behaviour = z.get_CBehaviour();
            if (CheckCachedComponents) CheckCached(z, fire, movable, watcher, behaviour);
            BData data = behaviour?._Behaviour?.Data;
            if (data != null && (data.TargetEntityRef.HasValue || data._ReservedTarget.HasValue || data.ActionTarget.EntityRef.HasValue)) return true;
            return false;
        }

        // ---------------- own random numbers and IDs per zombie ----------------

        private static int SeedFor(int stream)
        {
            unchecked
            {
                ulong h = 1469598103934665603UL;
                void Mix(ulong v) { h ^= v; h *= 1099511628211UL; h ^= h >> 29; }
                Mix((ulong)_seed);
                Mix((ulong)_tick);
                Mix(_ctx.Id);
                Mix((ulong)stream);
                return (int)(h ^ (h >> 32));
            }
        }

        public static DXRandom GlobalRandom() => _ctx.Global;
        public static DXRandom SceneRandom() => _ctx.Scene;

        /// <summary>Before every draw (DXRandom.genrand_uint32): a zombie's generator starts fresh for this zombie and tick.</summary>

        private static void LogProbeDraws(long tick)
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var v in _probeDraws) { string key = v.Key.ToString("D20") + "/" + "?bgs"[v.Value]; counts[key] = counts.TryGetValue(key, out int k) ? k + 1 : 1; }
            var sb = new System.Text.StringBuilder("ZombieDraws tick " + tick + ":");
            foreach (var kv in counts) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
            Log.Info(sb.ToString());
        }
        /// <summary>Diagnostic (probe window, ProbeFromTick): every zombie draw of phase A, logged per tick in ID order.</summary>
        private static System.Collections.Concurrent.ConcurrentQueue<KeyValuePair<ulong, int>> _probeDraws;

        public static void BeforeDraw(DXRandom r)
        {
            Ctx c = _ctx;
            if (c == null) return;
            if (_probeDraws != null) _probeDraws.Enqueue(new KeyValuePair<ulong, int>(c.Id, ReferenceEquals(r, c.Behaviour) ? 1 : ReferenceEquals(r, c.Global) ? 2 : 3));
            if (ReferenceEquals(r, c.Behaviour)) { if (c.SeededBehaviour != c.Epoch) { c.SeededBehaviour = c.Epoch; r.Initialize(SeedFor(1)); } }
            else if (ReferenceEquals(r, c.Global)) { if (c.SeededGlobal != c.Epoch) { c.SeededGlobal = c.Epoch; r.Initialize(SeedFor(2)); } }
            else if (ReferenceEquals(r, c.Scene)) { if (c.SeededScene != c.Epoch) { c.SeededScene = c.Epoch; r.Initialize(SeedFor(3)); } }
        }

        public static bool IsZombieGenerator(DXRandom r)
        {
            Ctx c = _ctx;
            return c != null && (ReferenceEquals(r, c.Behaviour) || ReferenceEquals(r, c.Global) || ReferenceEquals(r, c.Scene));
        }

        /// <summary>A new entity ID in phase A: from (seed, tick, zombie ID, how many it took).</summary>
        public static ulong NextId()
        {
            Ctx c = _ctx;
            Interlocked.Increment(ref _ids);
            unchecked
            {
                ulong h = 0x9E3779B97F4A7C15UL ^ (ulong)_seed;
                foreach (ulong v in new[] { (ulong)_tick, c.Id, ++c.IdCounter })
                {
                    h ^= v + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
                    h *= 0xBF58476D1CE4E5B9UL;
                    h ^= h >> 31;
                }
                return h == 0 ? 1 : h;
            }
        }

        // ---------------- deferring what reaches outside the zombie ----------------

        /// <summary>In phase A: put the call in the zombie's buffer (replayed in phase B, in list order) and skip it now.</summary>
        public static bool Defer(Action a, string kind)
        {
            Ctx c = _ctx;
            if (c == null) return true;
            c.Buffer.Add(a);
            Interlocked.Increment(ref _deferred);
            lock (DeferredKinds) DeferredKinds[kind] = (DeferredKinds.TryGetValue(kind, out long k) ? k : 0) + 1;
            return false;
        }

        /// <summary>
        /// Hot setters and body calls (speed, 2026-12-02): the generic patch below takes object[] __args and the original
        /// method, so Harmony built an array, boxed the arguments and looked the method up on every call, also outside
        /// phase A where nothing is deferred (512 nightmare: tens of thousands per tick from positions and physics, and
        /// slow on many threads at once). One plain prefix per method instead; they allocate only when they defer.
        /// </summary>
        internal static readonly HashSet<string> TypedBodyMethods = new HashSet<string>
        {
            "set_LastPositionComputed", "set_PositionComputed", "set_Velocity", "set_PhysicPosition", "set_PhysicVelocity",
            "set_PhysicForce", "TeleportTo", "ApplyImpulseAtWorldPoint", "ApplyForceAtWorldPoint",
            // 2026-12-03 (StackSampler heap mode): every body create/delete (sleep churn, ~120 per tick on 512 nightmare)
            // went through the generic patch with these; its reflection objects were a third of the remaining garbage.
            "set_Handle", "set_PrivateUserData", "set_UserData", "set_GameEntity", "set_PhysicMass", "set_CategoryMask",
            "set_CollisionMask", "set_Shape", "set_BodyType", "set_PhysicSize", "set_PhysicAngle",
        };

        /// <summary>Replays a (possibly private) setter later; only called when deferring, so the normal path allocates nothing.</summary>
        private static bool DeferSet(MethodInfo setter, object instance, object value) =>
            Defer(() => setter.Invoke(instance, new[] { value }), "DXPhysicBody." + setter.Name);

        private static MethodInfo BodySetter(string property) => AccessTools.PropertySetter(typeof(DXPhysicBody), property);

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.Handle), MethodType.Setter)]
        private static class DeferBodyHandlePatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.Handle));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, IntPtr value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), "PrivateUserData", MethodType.Setter)]
        private static class DeferBodyPrivateUserDataPatch
        {
            private static readonly MethodInfo S = BodySetter("PrivateUserData");
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, object value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.UserData), MethodType.Setter)]
        private static class DeferBodyUserDataPatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.UserData));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, object value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.GameEntity), MethodType.Setter)]
        private static class DeferBodyGameEntityPatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.GameEntity));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, DXEntity value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicMass), MethodType.Setter)]
        private static class DeferBodyPhysicMassPatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.PhysicMass));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, float value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.CategoryMask), MethodType.Setter)]
        private static class DeferBodyCategoryMaskPatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.CategoryMask));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, uint value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.CollisionMask), MethodType.Setter)]
        private static class DeferBodyCollisionMaskPatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.CollisionMask));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, uint value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.Shape), MethodType.Setter)]
        private static class DeferBodyShapePatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.Shape));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, DXPhysicalShape value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.BodyType), MethodType.Setter)]
        private static class DeferBodyBodyTypePatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.BodyType));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, DXBodyType value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicSize), MethodType.Setter)]
        private static class DeferBodyPhysicSizePatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.PhysicSize));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, SizeF value) => _ctx == null || DeferSet(S, __instance, value);
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicAngle), MethodType.Setter)]
        private static class DeferBodyPhysicAnglePatch
        {
            private static readonly MethodInfo S = BodySetter(nameof(DXPhysicBody.PhysicAngle));
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, float value) => _ctx == null || DeferSet(S, __instance, value);
        }

        /// <summary>DXPhysicWorld.Invoke (queues work on the physics world): typed for the same reason.</summary>
        [HarmonyPatch(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Invoke))]
        private static class DeferPhysicWorldInvokePatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(Action action) => _ctx == null || Later(action);
            private static bool Later(Action action) => Defer(() => DXPhysicWorld.Invoke(action), "DXPhysicWorld.Invoke");
        }

        [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.Position), MethodType.Setter)]
        private static class DeferPositionPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXEntity __instance, PointF value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXEntity __instance, PointF value) => Defer(() => __instance.Position = value, "DXEntity.set_Position");
        }

        [HarmonyPatch(typeof(DXEntity), nameof(DXEntity.Cell), MethodType.Setter)]
        private static class DeferCellPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXEntity __instance, Point value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXEntity __instance, Point value) => Defer(() => __instance.Cell = value, "DXEntity.set_Cell");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.LastPositionComputed), MethodType.Setter)]
        private static class DeferBodyLastPositionComputedPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF value) => Defer(() => __instance.LastPositionComputed = value, "DXPhysicBody.set_LastPositionComputed");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PositionComputed), MethodType.Setter)]
        private static class DeferBodyPositionComputedPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF value) => Defer(() => __instance.PositionComputed = value, "DXPhysicBody.set_PositionComputed");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.Velocity), MethodType.Setter)]
        private static class DeferBodyVelocityPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF value) => Defer(() => __instance.Velocity = value, "DXPhysicBody.set_Velocity");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicPosition), MethodType.Setter)]
        private static class DeferBodyPhysicPositionPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF value) => Defer(() => __instance.PhysicPosition = value, "DXPhysicBody.set_PhysicPosition");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicVelocity), MethodType.Setter)]
        private static class DeferBodyPhysicVelocityPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF value) => Defer(() => __instance.PhysicVelocity = value, "DXPhysicBody.set_PhysicVelocity");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.PhysicForce), MethodType.Setter)]
        private static class DeferBodyPhysicForcePatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF value) => _ctx == null || Later(__instance, value);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF value) => Defer(() => __instance.PhysicForce = value, "DXPhysicBody.set_PhysicForce");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.TeleportTo))]
        private static class DeferBodyTeleportPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF pos) => _ctx == null || Later(__instance, pos);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF pos) => Defer(() => __instance.TeleportTo(pos), "DXPhysicBody.TeleportTo");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.ApplyImpulseAtWorldPoint))]
        private static class DeferBodyImpulsePatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF impulse, PointF worldPoint) =>
                _ctx == null || Later(__instance, impulse, worldPoint);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF impulse, PointF worldPoint) => Defer(() => __instance.ApplyImpulseAtWorldPoint(impulse, worldPoint), "DXPhysicBody.ApplyImpulseAtWorldPoint");
        }

        [HarmonyPatch(typeof(DXPhysicBody), nameof(DXPhysicBody.ApplyForceAtWorldPoint))]
        private static class DeferBodyForcePatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(DXPhysicBody __instance, PointF Force, PointF worldPoint) =>
                _ctx == null || Later(__instance, Force, worldPoint);
            // In its own method: a lambda over parameters allocates its closure where the method starts, on every call.
            private static bool Later(DXPhysicBody __instance, PointF Force, PointF worldPoint) => Defer(() => __instance.ApplyForceAtWorldPoint(Force, worldPoint), "DXPhysicBody.ApplyForceAtWorldPoint");
        }

        /// <summary>Generic: a void method, replayed with the same arguments through reflection (rare calls only).</summary>
        [HarmonyPatch]
        private static class DeferVoidPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                var list = new List<MethodBase>
                {
                    AccessTools.Method(typeof(DXGame), nameof(DXGame.InvokeOnStartFrame)),
                    AccessTools.Method(typeof(DXGame), nameof(DXGame.InvokeOnFinishFrame)),
                    AccessTools.Method(typeof(DXGame), nameof(DXGame.InvokeOnSafeLogicAndDrawing)),
                    AccessTools.Method(typeof(ZX.Commands.ZXCommand), nameof(ZX.Commands.ZXCommand.PerformAttackEffectOnTarget)),
                    AccessTools.Method(typeof(ZXLevelState), nameof(ZXLevelState.AddActivity)),
                    AccessTools.Method(typeof(BData), nameof(BData.ReserveFutureDamage)),
                    AccessTools.Method(typeof(BData), nameof(BData.RePointFutureDamage)),
                    AccessTools.Method(typeof(BData), nameof(BData.ConsumeFutureDamage)),
                    AccessTools.Method(typeof(BData), nameof(BData.SettleFutureDamage)),
                    AccessTools.PropertySetter(typeof(Unit), nameof(Unit.AttackCommandCenter)),
                };
                // Effects (they draw random numbers and IDs, and add objects) and sounds.
                foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(VisualEffects)))
                    if (m.IsStatic && m.ReturnType == typeof(void) && Plain(m)) list.Add(m);
                foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(ZX.Systems.SysSoundSystem)))
                    if (m.IsPublic && m.ReturnType == typeof(void) && Plain(m)) list.Add(m);
                // Physics bodies: native, not made for many threads.
                foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(DXPhysicBody)))
                    if (!m.IsStatic && m.ReturnType == typeof(void) && Plain(m) && !IsTyped(m)) list.Add(m);
                return list.Where(m => m != null).Distinct();
            }

            // Bodies' calls with one or two PointF arguments, or one Point, have typed patches above.
            private static bool IsTyped(MethodInfo m) => TypedBodyMethods.Contains(m.Name);

            internal static bool Plain(MethodInfo m) =>
                !m.IsAbstract && !m.IsGenericMethodDefinition && !m.ContainsGenericParameters && m.GetMethodBody() != null
                && m.GetParameters().All(p => !p.ParameterType.IsByRef);

            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(object __instance, object[] __args, MethodBase __originalMethod)
            {
                if (_ctx == null) return true;
                return Later(__instance, (object[])__args.Clone(), __originalMethod);
            }

            // In its own method: the closure would otherwise be allocated where Prefix starts, on every call.
            private static bool Later(object instance, object[] args, MethodBase method) =>
                Defer(() => method.Invoke(instance, args), method.DeclaringType.Name + "." + method.Name);
        }

        /// <summary>Damage (returns whether it killed): deferred, and "not killed" for now.</summary>
        [HarmonyPatch(typeof(CLife), nameof(CLife.AddDamage))]
        private static class AddDamagePatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(CLife __instance, int damage, bool applyArmour, ZXDamageType type, ref bool __result)
            {
                if (_ctx == null) return true;
                __result = false;
                return Later(__instance, damage, applyArmour, type);
            }

            private static bool Later(CLife life, int damage, bool applyArmour, ZXDamageType type) => Defer(() => life.AddDamage(damage, applyArmour, type), "CLife.AddDamage");
        }

        // ---------------- one pathfinder per worker ----------------

        private static readonly AccessTools.FieldRef<Dictionary<int, uint[,]>> Grids =
            AccessTools.StaticFieldRefAccess<Dictionary<int, uint[,]>>(AccessTools.Field(typeof(DXWorldGrid), "Grids"));

        [ThreadStatic] private static Dictionary<int, KeyValuePair<uint[,], Algorithms.PathFinderFast>> _pathFinders;

        /// <summary>The game's synchronous path search always uses the first shared pathfinder: in phase A each worker uses its own.</summary>
        [HarmonyPatch(typeof(DXWorldGrid), nameof(DXWorldGrid.FindPath),
            new[] { typeof(int), typeof(System.Drawing.Point), typeof(System.Drawing.Point), typeof(uint), typeof(bool), typeof(int?) })]
        private static class FindPathPatch
        {
            [HarmonyPrefix, HarmonyPriority(Priority.First)]
            private static bool Prefix(int cellSize, System.Drawing.Point p1, System.Drawing.Point p2, uint mask, bool nearPath, int? maxNodes, ref List<System.Drawing.Point> __result, bool __runOriginal)
            {
                if (!__runOriginal) return false; // FlowFields already answered
                if (_ctx == null) return true;
                uint[,] grid = Grids()?[cellSize];
                if (grid == null) return true;
                var cache = _pathFinders ?? (_pathFinders = new Dictionary<int, KeyValuePair<uint[,], Algorithms.PathFinderFast>>());
                if (!cache.TryGetValue(cellSize, out var entry) || !ReferenceEquals(entry.Key, grid))
                    cache[cellSize] = entry = new KeyValuePair<uint[,], Algorithms.PathFinderFast>(grid, DXWorldGrid.CreatePathFinder(grid));
                long t0 = Stopwatch.GetTimestamp();
                __result = DXWorldGrid.FindPath(cellSize, entry.Value, p1, p2, mask, nearPath); // the game's own call does not pass maxNodes either
                long dt = Stopwatch.GetTimestamp() - t0;
                Interlocked.Add(ref _pathTicks, dt);
                if (Profiler.Enabled && dt * 1000 / Stopwatch.Frequency >= 3 && Interlocked.Increment(ref _slowPathLogs) <= 40)
                    Log.Info("ParallelZombies: slow path search " + (dt * 1000.0 / Stopwatch.Frequency).ToString("0.0") + " ms at tick " + DeterministicClock.Ticks + ": "
                             + _ctx.Entity?.GetType().Name + " #" + _ctx.Id + " " + p1 + " -> " + p2 + " (cell size " + cellSize + ", mask " + mask + ", target "
                             + ((grid[p2.X, p2.Y] & mask) != 0 ? "blocked" : "free") + ", nearPath " + nearPath + "): "
                             + (__result == null ? "none" : __result.Count + " point(s), ends " + __result[__result.Count - 1]));
                Interlocked.Increment(ref _paths);
                if (__result == null) Interlocked.Increment(ref _pathsFailed);
                return false;
            }
        }

        private static void LogStats()
        {
            double ms(long t) => t * 1000.0 / Stopwatch.Frequency / Math.Max(1, _ticks);
            string kinds;
            lock (DeferredKinds) kinds = string.Join(", ", DeferredKinds.OrderByDescending(k => k.Value).Take(12).Select(k => k.Key + " " + k.Value));
            Log.Info("ParallelZombies at tick " + DeterministicClock.Ticks + ": per tick " + (_quiet / _ticks) + " quiet (parallel) + "
                     + (_activeCount / _ticks) + " active zombies; phase A " + ms(_phaseATicks).ToString("0.00") + " ms, phase B "
                     + ms(_phaseBTicks).ToString("0.00") + " ms; deferred " + _deferred + " (" + kinds + "); paths " + (_paths / Math.Max(1, _ticks))
                     + "/tick (" + _pathsFailed + " failed, " + ms(_pathTicks).ToString("0.0") + " ms/tick summed over workers); own IDs " + _ids
                     + "; faults " + _faults + (PerformanceMode ? "; performance mode: " + (_skipped / Math.Max(1, _ticks)) + " far idle zombies rested per tick" : ""));
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            Log.Info("GC since the last line: gen0 " + (g0 - _gcLog0) + ", gen1 " + (g1 - _gcLog1) + ", gen2 " + (g2 - _gcLog2) + " in " + _ticks + " ticks");
            _gcLog0 = g0; _gcLog1 = g1; _gcLog2 = g2;
            _skipped = 0;
            _quiet = _activeCount = _phaseATicks = _phaseBTicks = _ticks = _paths = _pathsFailed = _pathTicks = 0;
        }
    }
}
