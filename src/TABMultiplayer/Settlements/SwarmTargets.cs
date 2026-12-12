using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Behaviours;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Swarms are spread evenly over all settlements (user, 2026-12-01). Zombies head for "the" Command Center: their
    /// behaviour nodes read ZXLevelState.DefaultCellInfectedDestiny (the first Command Center's cell) and
    /// ZXSystem_GameLevel.CurrentCommandCenter. In a settlement game those reads in the zombie behaviour code are
    /// replaced (transpiler; the getters themselves are too small to patch reliably, the JIT inlines them) by ours: the
    /// zombie being updated gets a fixed target among the standing settlements, from a hash of its ID, so every
    /// settlement gets about the same share of every wave. When a settlement falls its zombies go to the others.
    /// </summary>
    internal static class SwarmTargets
    {
        /// <summary>
        /// A settlement game, or a They Hunger game alone: there the game's own target is the map's middle (the editor's
        /// Command Center stood there; now the zombie base), so its waves would stay at the base.
        /// </summary>
        private static bool On => Settlements.Active || Founding.Enabled;

        private static long _cacheTick = -1;
        private static List<CommandCenter> _standing = new List<CommandCenter>();

        /// <summary>Fill the per-tick cache before zombies read it on many threads (ParallelZombies).</summary>
        internal static void Warm()
        {
            if (On) Standing();
        }

        /// <summary>One standing Command Center per settlement, in settlement order (rebuilt once per tick).</summary>
        private static List<CommandCenter> Standing()
        {
            long tick = Determinism.DeterministicClock.Ticks;
            if (tick == _cacheTick) return _standing;
            _cacheTick = tick;
            var bySettlement = new SortedDictionary<int, CommandCenter>();
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(CommandCenter)))
            {
                if (!(e is CommandCenter cc) || cc.Disposed || cc.Infected) continue;
                CLife life = cc.get_CLife();
                if (life == null || !life.IsAlive) continue;
                int s = Settlements.Active ? Settlements.OwnerOf(cc) : cc.Team == ZXTeamType.Player ? 1 : 0;
                if (s <= 0 || Defeat.HasFallen(s)) continue;
                if (!bySettlement.TryGetValue(s, out CommandCenter have) || cc.ID < have.ID) bySettlement[s] = cc;
            }
            _standing = bySettlement.Values.ToList();
            RankBosses();
            return _standing;
        }

        /// <summary>They Hunger: the living giants and mutants in ID order (rebuilt with the standing list, read on many threads).</summary>
        private static volatile Dictionary<ulong, int> _bossRank = new Dictionary<ulong, int>();

        /// <summary>
        /// A boss wave brings one giant (and later one mutant) per standing settlement from the middle, so "the nearest
        /// Command Center" would send them all to the same player. In a They Hunger game the k-th living boss (by ID) goes
        /// to the k-th standing settlement instead: a pure function of the simulation state, the same on every PC.
        /// </summary>
        private static void RankBosses()
        {
            if (!Founding.Enabled) { if (_bossRank.Count > 0) _bossRank = new Dictionary<ulong, int>(); return; }
            var rank = new Dictionary<ulong, int>();
            int k = 0;
            foreach (ulong id in DXGame.Current.EntitiesOfType(typeof(ZombieGiant)).Concat(DXGame.Current.EntitiesOfType(typeof(ZombieMutant)))
                         .Where(e => e != null && !e.Disposed).Select(e => e.ID).OrderBy(id => id))
                rank[id] = k++;
            _bossRank = rank;
        }

        internal static CommandCenter TargetFor(DXEntity zombie)
        {
            if (!On || zombie == null || !(zombie is Zombie)) return null;
            return Pick(zombie, Standing());
        }

        /// <summary>
        /// Display only (SwarmSkulls): the standing list the simulation used last, never rebuilt from here (a rebuild
        /// outside the tick could hand the tick a list it would not have built itself).
        /// </summary>
        internal static List<CommandCenter> LastStanding => _standing;

        /// <summary>The target of a zombie among <paramref name="list"/> (the simulation's rule, also used for display).</summary>
        internal static CommandCenter Pick(DXEntity zombie, List<CommandCenter> list)
        {
            if (list.Count < 2) return list.FirstOrDefault();
            if (zombie is ZombieGiant || zombie is ZombieMutant)
            {
                if (_bossRank.TryGetValue(zombie.ID, out int rank)) return list[rank % list.Count];
                // Placed per settlement (ExtraCommandCenters): they roam around and go for the nearest standing one.
                CommandCenter best = null;
                long bestD = long.MaxValue;
                foreach (CommandCenter cc in list)
                {
                    long dx = cc.CellX - zombie.CellX, dy = cc.CellY - zombie.CellY, d = dx * dx + dy * dy;
                    if (d < bestD) { bestD = d; best = cc; }
                }
                return best;
            }
            ulong h = zombie.ID * 0x9E3779B97F4A7C15UL;
            h ^= h >> 29;
            return list[(int)(h % (ulong)list.Count)];
        }

        public static Point Destiny(ZXLevelState state)
        {
            CommandCenter cc = TargetFor(Settlements.Updating);
            return cc != null ? cc.Cell : state.DefaultCellInfectedDestiny;
        }

        public static CommandCenter CommandCenterOf(ZXSystem_GameLevel level)
        {
            CommandCenter cc = TargetFor(Settlements.Updating) ?? OwnCommandCenter(Settlements.Updating);
            return cc ?? level.CurrentCommandCenter;
        }

        /// <summary>A settlement's own entity (colonists going home, units returning): its own standing Command Center.</summary>
        internal static CommandCenter OwnCommandCenter(DXEntity e)
        {
            if (!Settlements.Active || e == null || e is Zombie) return null;
            int s = Settlements.OwnerOf(e);
            if (s <= 0) return null;
            return Standing().FirstOrDefault(c => Settlements.OwnerOf(c) == s);
        }

        /// <summary>
        /// Waves scale with the settlements (phase D): a swarm heading for the Command Center is spread over the standing
        /// settlements (TargetFor), so it grows by their number: every settlement meets a full wave. They Hunger (also one
        /// player) multiplies it by the lobby's wave size, HungerRules.WavePercent, rounded. Simulation, the same
        /// on every PC (the level event runs in the logic tick).
        /// </summary>
        [HarmonyPatch(typeof(ZX.Components.CUnitGenerator), nameof(ZX.Components.CUnitGenerator.AddGenerationRequest))]
        private static class WaveScalePatch
        {
            [HarmonyPrefix]
            private static void Prefix(ZX.Components.CUnitGenerator.GenerationRequest request)
            {
                if (request == null || !request.AttackCommandCenter || request.Count <= 0) return;
                bool hunger = Founding.Enabled;
                if (!Settlements.Active && !hunger) return;
                int n = Settlements.Active ? Math.Max(1, Standing().Count) : 1;
                // They Hunger: the lobby's wave size (user 2026-12-11), its part above x1 growing over the early days (2026-12-12)
                int pct = hunger ? HungerRules.WaveAt(ZXLevelState.get_Current()?.ColonyDays ?? 0, HungerRules.WavePercent, HungerRules.FinalDay) : 100;
                if (n == 1 && pct == 100) return;
                int before = request.Count;
                request.Count = (int)Math.Max(1, ((long)before * n * pct + 50) / 100);
                if (_waveLogs++ < 10) Log.Info("SwarmTargets: wave group " + before + " x " + n + " settlements x " + pct + "% = " + request.Count + " at tick " + Determinism.DeterministicClock.Ticks);
            }
        }

        private static int _waveLogs;

        private static readonly Dictionary<int, int> NextWork = new Dictionary<int, int>();

        /// <summary>New session game (every PC): the colonists' round-robin starts again.</summary>
        public static void Reset() { NextWork.Clear(); _cacheTick = -1; _standing = new List<CommandCenter>(); _bossRank = new Dictionary<ulong, int>(); _waveLogs = 0; SwarmSkulls.Reset(); }

        /// <summary>Colonists walk between the own settlement's buildings (looks; the same on every PC).</summary>
        [HarmonyPatch(typeof(ZX.Systems.SysColonists), nameof(ZX.Systems.SysColonists.GetNextWorkingBuilding))]
        private static class ColonistWorkPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZX.Systems.SysColonists __instance, ref Building __result)
            {
                DXEntity who = Settlements.Updating;
                if (!Settlements.Active || who == null) return;
                int s = Settlements.OwnerOf(who);
                if (s <= 0 || (__result != null && Settlements.OwnerOf(__result) == s)) return;
                List<Building> own;
                __instance._LockWorkingBuildings.Enter();
                try { own = __instance._WorkingBuildings.Where(b => b != null && !b.Disposed && Settlements.OwnerOf(b) == s).ToList(); }
                finally { __instance._LockWorkingBuildings.Exit(); }
                if (own.Count == 0) { __result = OwnCommandCenter(who) ?? __result; return; }
                int i = (NextWork.TryGetValue(s, out int n) ? n : -1) + 1;
                NextWork[s] = i % own.Count;
                __result = own[i % own.Count];
            }
        }

        [HarmonyPatch]
        private static class BehaviourPatch
        {
            private static readonly MethodInfo DestinyGetter = AccessTools.PropertyGetter(typeof(ZXLevelState), nameof(ZXLevelState.DefaultCellInfectedDestiny));
            private static readonly MethodInfo CommandCenterGetter = AccessTools.PropertyGetter(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.CurrentCommandCenter));

            private static IEnumerable<MethodBase> TargetMethods()
            {
                var types = new List<Type> { typeof(ZXBehaviour), typeof(Zombie) };
                types.AddRange(typeof(ZXBehaviour).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
                types.AddRange(typeof(Zombie).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));
                foreach (Type t in types)
                    foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (m.IsAbstract || m.GetMethodBody() == null || m.IsGenericMethodDefinition) continue;
                        List<KeyValuePair<OpCode, object>> code;
                        try { code = PatchProcessor.ReadMethodBody(m).ToList(); } catch { continue; }
                        if (code.Any(i => Equals(i.Value, DestinyGetter) || Equals(i.Value, CommandCenterGetter))) yield return m;
                    }
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
            {
                MethodInfo destiny = AccessTools.Method(typeof(SwarmTargets), nameof(Destiny));
                MethodInfo commandCenter = AccessTools.Method(typeof(SwarmTargets), nameof(CommandCenterOf));
                int n = 0;
                foreach (CodeInstruction ins in instructions)
                {
                    if (ins.Calls(DestinyGetter)) { ins.opcode = OpCodes.Call; ins.operand = destiny; n++; }
                    else if (ins.Calls(CommandCenterGetter)) { ins.opcode = OpCodes.Call; ins.operand = commandCenter; n++; }
                    yield return ins;
                }
                Log.Info("SwarmTargets: " + n + " target read(s) replaced in " + original.DeclaringType?.Name + "." + original.Name);
            }
        }
    }
}
