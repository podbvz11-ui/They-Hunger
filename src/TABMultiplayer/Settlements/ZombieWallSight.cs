using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Entities;
using ZX.GameSystems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger (user, 2026-12-10): a zombie that attacks from a distance (the Venom's spit) cannot hit anything on
    /// the other side of the map's rock walls; it has to come in through an entrance. Built walls (wood, stone, ...)
    /// stop nobody's shots, as in the game.
    ///
    /// The game asks ZXEntity.IsEntityVisibleAndInAttackRange before every attack. Its sight line already stops at
    /// almost every rock cell (they are "opaque"; a test map: 35532 of 35580), but it samples one point per cell and
    /// lets a line pass between two diagonal rock cells, so a Venom next to a thin or diagonal stretch of wall could still
    /// spit through it (a test, 2026-12-10: in range, game sight open, refused 465 times). For a zombie with a reach of
    /// more than 2 cells this also needs a line without rock, sampled every quarter cell. The rock
    /// cells come from the map (they never change), copied once per level on the main thread: the zombie updates run in
    /// parallel and only read it. The same answer on every PC.
    /// </summary>
    internal static class ZombieWallSight
    {
        private static bool[,] _rock;
        private static DXLevel _rockLevel;
        public static int Blocked; // attacks refused (logs, tests); counted without a lock, only roughly

        public static void Reset() { _rock = null; _rockLevel = null; Blocked = 0; }

        /// <summary>The map's rock cells (also for tests).</summary>
        public static bool[,] RockCells(DXLevel level, ZXMapDrawer drawer)
        {
            int n = level.NCells;
            var rock = new bool[n, n];
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    rock[x, y] = drawer.LayerObjects[x, y] == ZXMapLayerObjectType.Mountain;
            return rock;
        }

        /// <summary>Main thread, frame start: the rock cells of the current They Hunger level.</summary>
        public static void Prepare()
        {
            DXLevel level = DXLevel.Current;
            if (level == null || ReferenceEquals(level, _rockLevel)) return;
            ZXMapDrawer drawer = (level.Extension as ZXLevelExtension)?.MapDrawer;
            if (drawer == null) return;
            int n = level.NCells, count = 0;
            var rock = new bool[n, n];
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    if (drawer.LayerObjects[x, y] == ZXMapLayerObjectType.Mountain) { rock[x, y] = true; count++; }
            _rockLevel = level;
            if (Determinism.DeterminismTest.CurrentConfig?.TestNoWallSight == true) { Log.Info("ZombieWallSight: off (TestNoWallSight)"); return; }
            _rock = rock;
            int opaque = 0, geo = 0;
            uint[,] grid = DXWorldGrid.Grid;
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    if (rock[x, y]) { if ((grid[x, y] & 2u) != 0) opaque++; if ((grid[x, y] & 1u) != 0) geo++; }
            Log.Info("ZombieWallSight: rock cells already opaque in the game: " + opaque + ", geography: " + geo);
            Log.Info("ZombieWallSight: " + count + " rock cells block zombie spit");
        }

        /// <summary>No rock cell on the straight line between the two points (both ends excluded).</summary>
        public static bool ClearOfRock(PointF from, PointF to) => ClearOfRock(_rock, from, to);

        public static bool ClearOfRock(bool[,] rock, PointF from, PointF to)
        {
            if (rock == null) return true;
            float dx = to.X - from.X, dy = to.Y - from.Y;
            float length = Math.Max(Math.Abs(dx), Math.Abs(dy));
            int steps = (int)Math.Ceiling(length / 0.25f);
            if (steps <= 1) return true;
            int n0 = rock.GetLength(0), n1 = rock.GetLength(1);
            int startX = (int)from.X, startY = (int)from.Y, endX = (int)to.X, endY = (int)to.Y;
            for (int i = 1; i < steps; i++)
            {
                float t = (float)i / steps;
                int x = (int)(from.X + dx * t), y = (int)(from.Y + dy * t);
                if ((x == startX && y == startY) || (x == endX && y == endY)) continue;
                if (x >= 0 && y >= 0 && x < n0 && y < n1 && rock[x, y]) return false;
            }
            return true;
        }

        /// <summary>ZXEntity.IsEntityVisibleAndInAttackRange plus, for a ranged zombie, a line without rock.</summary>
        public static bool VisibleAndInRange(ZXEntity self, DXEntity entity)
        {
            if (!self.IsEntityVisibleAndInAttackRange(entity)) return false;
            if (_rock == null || !(self is Zombie)) return true;
            if (self.CurrentAttackRange + self.RangeBonus <= 2f) return true; // claws: next to the target
            if (ClearOfRock(self.Position, entity.Position)) return true;
            Blocked++;
            return false;
        }

        /// <summary>
        /// Startup: IsEntityVisibleAndInAttackRange is so short that the JIT inlines it into its callers, where a Harmony
        /// patch on it never runs (a test, 2026-12-10, refused 0 spits). Its callers, the behaviour-tree checks, call
        /// VisibleAndInRange instead.
        /// </summary>
        public static void PatchCallers(Harmony harmony)
        {
            MethodInfo original = AccessTools.Method(typeof(ZXEntity), nameof(ZXEntity.IsEntityVisibleAndInAttackRange));
            var callers = new List<MethodBase>();
            var types = new Stack<Type>();
            types.Push(typeof(ZX.Behaviours.ZXBehaviour));
            while (types.Count > 0)
            {
                Type t = types.Pop();
                foreach (Type nested in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) types.Push(nested);
                if (t.IsGenericTypeDefinition) continue;
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (m.IsAbstract || m.IsGenericMethodDefinition || m.GetMethodBody() == null) continue;
                    try
                    {
                        if (PatchProcessor.ReadMethodBody(m).Any(i => Equals(i.Value, original))) callers.Add(m);
                    }
                    catch (Exception) { }
                }
            }
            var transpiler = new HarmonyMethod(AccessTools.Method(typeof(ZombieWallSight), nameof(Transpiler)));
            foreach (MethodBase m in callers)
            {
                try { harmony.Patch(m, transpiler: transpiler); }
                catch (Exception ex) { Log.Error("ZombieWallSight: patching " + m.DeclaringType?.Name + "." + m.Name + " failed", ex); }
            }
            Log.Info("ZombieWallSight: " + callers.Count + " zombie attack check(s) patched");
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo original = AccessTools.Method(typeof(ZXEntity), nameof(ZXEntity.IsEntityVisibleAndInAttackRange));
            MethodInfo replacement = AccessTools.Method(typeof(ZombieWallSight), nameof(VisibleAndInRange));
            foreach (CodeInstruction i in instructions)
            {
                if ((i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && Equals(i.operand, original))
                    yield return new CodeInstruction(OpCodes.Call, replacement).MoveLabelsFrom(i).MoveBlocksFrom(i);
                else
                    yield return i;
            }
        }
    }
}
