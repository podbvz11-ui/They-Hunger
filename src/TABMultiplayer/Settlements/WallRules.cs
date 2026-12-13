using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's wall repairs (user 2026-12-13): with "repair" kept pressed the entrance never broke, and a wall that did
    /// break was built again on the spot at once. In a They Hunger game:
    ///  - every <see cref="HealEveryTicks"/> ticks (10 s at normal speed) every wall and gate gets its full life back;
    ///  - players cannot repair walls and gates (Repair.IsVisibleFor and IsEnabledFor: no button, no order, not in
    ///    "repair all");
    ///  - the cells of a wall or gate that zombies destroyed take no building for <see cref="BlockTicks"/> ticks (30 s); the
    ///    build cursor says how many seconds are left, as it says that the resources are short.
    /// A wall the player demolishes or replaces (a stone wall on a wooden one) does not block its cells: those go through the
    /// Destroy command, not through the life reaching zero.
    ///
    /// Simulation: the heal runs in the logic tick on every PC (Founding.OnTickEnd), a destroyed wall is noted where the game
    /// processes the death (CLife.Entity_EventOnUpdate, maybe on several threads: a locked set whose content does not
    /// depend on the order), and the build order checks the cells in Build.PerformBuild on every PC. The cursor only reads.
    /// </summary>
    internal static class WallRules
    {
        /// <summary>Walls and gates get their full life back this often (300 ticks = 10 s at 30 ticks a second).</summary>
        public const int HealEveryTicks = 300;
        /// <summary>A destroyed wall's cells take no building for this long (900 ticks = 30 s).</summary>
        public const int BlockTicks = 900;
        public const int TicksPerSecond = 30;

        private static readonly object Gate = new object();
        /// <summary>Cell → the first tick a building may stand there again.</summary>
        private static readonly Dictionary<Point, long> Blocked = new Dictionary<Point, long>();

        /// <summary>Test: walls healed and builds refused so far.</summary>
        internal static long Healed, Refused;

        /// <summary>Every game start (BuildingLevels.ClearLevels).</summary>
        public static void Clear()
        {
            lock (Gate) Blocked.Clear();
            Healed = 0;
            Refused = 0;
            _testHalf = null;
            _testGone = null;
            _testHealChecked = false;
        }

        /// <summary>Founding.OnTickEnd (a They Hunger game, logic tick, every PC).</summary>
        public static void OnTickEnd(long tick)
        {
            lock (Gate)
            {
                if (Blocked.Count > 0)
                    foreach (Point p in Blocked.Where(k => k.Value <= tick).Select(k => k.Key).ToList()) Blocked.Remove(p);
            }
            if (tick <= 0 || tick % HealEveryTicks != 0) return;
            int n = 0;
            foreach (Structure s in DXGame.Current.EntitiesOfType<Structure>())
            {
                if (s == null || s.Disposed || !WallLevels.IsWall(s) || s.IsBeingBuilt) continue;
                CLife life = s.get_CLife();
                ZXEntityDefaultParams p = s.get_Params();
                if (life == null || p == null || !life.IsAlive || life.DeathProccessed || life.Life >= p.Life) continue;
                life.Life = p.Life;
                n++;
            }
            if (n > 0)
            {
                Healed += n;
                if (TestLogs > 0) { TestLogs--; Log.Info("WallRules: " + n + " wall(s) and gate(s) got their full life back at tick " + tick); }
            }
        }

        /// <summary>Test: this many heals are still logged.</summary>
        internal static int TestLogs;

        /// <summary>How many ticks are left before <paramref name="area"/> takes a building again (0: free now).</summary>
        public static long TicksLeft(Rectangle area, long now)
        {
            lock (Gate)
            {
                if (Blocked.Count == 0) return 0;
                long left = 0;
                for (int x = area.Left; x < area.Right; x++)
                    for (int y = area.Top; y < area.Bottom; y++)
                        if (Blocked.TryGetValue(new Point(x, y), out long until) && until - now > left) left = until - now;
                return left;
            }
        }

        public static int SecondsLeft(long ticks) => (int)((ticks + TicksPerSecond - 1) / TicksPerSecond);

        public static string Text(long ticks) => "벽이 부서진 자리입니다. " + SecondsLeft(ticks) + "초 동안 설치할 수 없습니다.";

        private static void Note(DXEntity wall, long tick)
        {
            Rectangle area = wall.CellArea;
            lock (Gate)
                for (int x = area.Left; x < area.Right; x++)
                    for (int y = area.Top; y < area.Bottom; y++)
                    {
                        var p = new Point(x, y);
                        if (!Blocked.TryGetValue(p, out long until) || until < tick + BlockTicks) Blocked[p] = tick + BlockTicks;
                    }
            Log.Info("WallRules: " + wall.GetType().Name + " #" + wall.ID + " at " + area + " was destroyed at tick " + tick + "; nothing is built there for " + BlockTicks / TicksPerSecond + " s");
        }

        /// <summary>A wall or gate whose life reached zero (the game processes the death here).</summary>
        [HarmonyPatch(typeof(CLife), nameof(CLife.Entity_EventOnUpdate))]
        private static class DeathPatch
        {
            [HarmonyPrefix]
            private static void Prefix(CLife __instance, out bool __state)
            {
                __state = !__instance.DeathProccessed && WallLevels.IsWall(__instance.Entity) && Founding.Enabled;
            }

            [HarmonyPostfix]
            private static void Postfix(CLife __instance, bool __state)
            {
                if (!__state || !__instance.DeathProccessed || __instance.Entity == null) return;
                try { Note(__instance.Entity, DeterministicClock.Ticks); }
                catch (Exception ex) { Log.Error("WallRules: could not note a destroyed wall", ex); }
            }
        }

        // ---------------- test (TestWallRulesAtTick, logic tick, every PC) ----------------

        private static Structure _testHalf, _testGone;
        private static Rectangle _testGoneArea;
        private static Type _testGoneType;
        private static bool _testHealChecked;

        private static void Check(bool ok, string what) => Log.Info("WallRules test: " + (ok ? "PASS " : "FAIL ") + what);

        /// <summary>
        /// Settlement 1's walls: one at half life, one destroyed as zombies would. Then: no repair button or order for the
        /// first, its full life back at the next heal, the second's cells refuse the cursor (with the seconds) and a build
        /// order, and take one again once the block is over.
        /// </summary>
        public static void Test(long tick)
        {
            int at = DeterminismTest.CurrentConfig?.TestWallRulesAtTick ?? 0;
            if (at <= 0 || tick < at) return;
            long t = tick - at;
            try
            {
                if (t == 0)
                {
                    List<Structure> walls = DXGame.Current.EntitiesOfType<Structure>()
                        .Where(s => s != null && !s.Disposed && WallLevels.IsWall(s) && !s.IsBeingBuilt && BuildingLevels.OwnerOf(s) == 1 && s.get_CLife()?.IsAlive == true)
                        .OrderBy(s => s.ID).ToList();
                    if (walls.Count < 2) { Check(false, "settlement 1 has " + walls.Count + " finished wall(s), the test needs 2"); return; }
                    _testHalf = walls[0];
                    _testGone = walls[1];
                    _testGoneArea = _testGone.CellArea;
                    _testGoneType = _testGone.GetType();
                    CLife half = _testHalf.get_CLife();
                    half.Life = _testHalf.get_Params().Life / 2;
                    Repair repair = ZXCommand.Get<Repair>();
                    bool visible = repair.IsVisibleFor(_testHalf), enabled = repair.IsEnabledFor(_testHalf);
                    Check(!visible && !enabled, "no repair for a damaged " + _testHalf.GetType().Name + " #" + _testHalf.ID + " (life " + half.Life + " / " + _testHalf.get_Params().Life
                          + "): button " + (visible ? "shown" : "hidden") + ", order " + (enabled ? "allowed" : "refused: " + repair.MessageReasonNotEnabled));
                    _testGone.get_CLife().AddDamage(1000000000, false, default(ZXDamageType));
                    Log.Info("WallRules test: " + _testGoneType.Name + " #" + _testGone.ID + " at " + _testGoneArea + " takes a deadly blow at tick " + tick);
                    TestLogs = 3;
                    return;
                }
                if (_testHalf == null) return;
                if (!_testHealChecked && tick % HealEveryTicks == 0)
                {
                    _testHealChecked = true;
                    CLife half = _testHalf.get_CLife();
                    Check(!_testHalf.Disposed && half.Life == _testHalf.get_Params().Life, "the heal at tick " + tick + " gave " + _testHalf.GetType().Name + " #" + _testHalf.ID
                          + " its full life: " + half.Life + " / " + _testHalf.get_Params().Life + " (" + (tick - at) + " ticks after the damage)");
                }
                if (t == 15 || t == BlockTicks + 15)
                {
                    bool blockedNow = t == 15;
                    long left = TicksLeft(_testGoneArea, tick);
                    Check(blockedNow ? left > BlockTicks - 30 && left <= BlockTicks : left == 0, "the broken wall's cells " + _testGoneArea + ": " + (left > 0 ? SecondsLeft(left) + " s left" : "free")
                          + " at tick " + tick + (blockedNow ? ", the wall " + (_testGone.Disposed || !_testGone.InScene ? "is gone" : "still stands (death processed: " + _testGone.get_CLife()?.DeathProccessed + ")") : ""));
                    ZXEntity proto = Build.For(_testGoneType)?.Entity;
                    if (proto != null)
                    {
                        proto.Cell = _testGone.Cell;
                        ZXEntity.MessageForCannotBuildInCurrentCell = null;
                        bool cursor = proto.CanBeBuiltAtCell(_testGone.Cell.X, _testGone.Cell.Y);
                        string why = ZXEntity.MessageForCannotBuildInCurrentCell;
                        ZXEntity.MessageForCannotBuildInCurrentCell = null;
                        if (blockedNow) Check(!cursor && why != null && why.Contains("초 동안 설치할 수 없습니다"), "the cursor refuses a " + _testGoneType.Name + " there: " + (cursor ? "allowed" : "\"" + why + "\""));
                        else Check(why == null || !why.Contains("설치할 수 없습니다"), "the cursor no longer names the broken wall: " + (cursor ? "allowed" : "\"" + why + "\""));
                    }
                    CommandCenter cc = DXGame.Current.EntitiesOfType<CommandCenter>().Where(c => !c.Disposed && BuildingLevels.OwnerOf(c) == 1).OrderBy(c => c.ID).FirstOrDefault();
                    if (cc == null) { Check(false, "no Command Center of settlement 1"); return; }
                    long refusedBefore = Refused;
                    var target = new ZXCommandTarget();
                    target.set_CellArea(_testGoneArea);
                    int back = Settlements.Active ? Settlements.Swap(1) : 0;
                    ZXEntity built;
                    try { built = Build.PerformBuild(cc, target, _testGoneType, false, false, null); }
                    finally { if (Settlements.Active) Settlements.Swap(back); }
                    if (blockedNow) Check(built == null && Refused == refusedBefore + 1, "a build order there is refused (" + (built == null ? "nothing built" : "BUILT " + built.GetType().Name) + ")");
                    else Check(built != null && Refused == refusedBefore, "a build order there goes through after " + BlockTicks / TicksPerSecond + " s (" + (built == null ? "nothing built" : built.GetType().Name + " #" + built.ID) + ")");
                }
            }
            catch (Exception ex) { Log.Error("WallRules test failed", ex); }
        }

        // ---------------- no repairs of walls ----------------

        private static bool NoRepair(ZXEntity e) => WallLevels.IsWall(e) && Founding.Enabled;

        [HarmonyPatch(typeof(Repair), nameof(Repair.IsVisibleFor))]
        private static class RepairButtonPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity entity, ref bool __result)
            {
                if (__result && NoRepair(entity)) __result = false;
            }
        }

        /// <summary>Also the order (every PC) and "repair all" (ZXSystem_GameLevel.GetStructuresToRepairAvailable).</summary>
        [HarmonyPatch(typeof(Repair), nameof(Repair.IsEnabledFor))]
        private static class RepairOrderPatch
        {
            [HarmonyPostfix]
            private static void Postfix(Repair __instance, ZXEntity entity, ref bool __result)
            {
                if (!__result || !NoRepair(entity)) return;
                __result = false;
                __instance.MessageReasonNotEnabled = "벽과 성문은 " + HealEveryTicks / TicksPerSecond + "초마다 저절로 수리됩니다.";
            }
        }

        /// <summary>The repair-all button's count (UI): damaged walls and gates are not buildings to repair any more.</summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), "GetStructuresToRepairButtonState")]
        private static class RepairAllCountPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ref int count)
            {
                if (count <= 0 || !Founding.Enabled) return;
                int walls = 0;
                foreach (Structure s in DXGame.Current.EntitiesOfType<Structure>())
                    if (s != null && WallLevels.IsWall(s) && s.Team == ZXTeamType.Player && s.get_CLife() != null && s.get_CLife().IsDamaged
                        && s.get_Params().CanBeRepaired && !s.IsBeingBuilt && !s.IsBeingRepaired) walls++;
                count = Math.Max(0, count - walls);
            }
        }

        // ---------------- no building where a wall broke ----------------

        /// <summary>The build cursor (UI only): red, with the seconds left, where a wall broke.</summary>
        [HarmonyPatch(typeof(Structure), nameof(Structure.CanBeBuiltAtCell))]
        private static class CursorPatch
        {
            [HarmonyPostfix]
            private static void Postfix(Structure __instance, ref bool __result)
            {
                if (!__result || !Founding.Enabled) return;
                long left = TicksLeft(__instance.CellArea, DeterministicClock.Ticks);
                if (left <= 0) return;
                __result = false;
                ZXEntity.MessageForCannotBuildInCurrentCell = Text(left);
            }
        }

        /// <summary>The build order (every PC): refused and refunded where a wall broke, as an occupied cell.</summary>
        [HarmonyPatch(typeof(Build), nameof(Build.PerformBuild))]
        private static class OrderPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(ZXCommandTarget target, Type type, ref ZXEntity __result, bool __runOriginal)
            {
                if (!__runOriginal) return false; // another prefix refused already
                if (type == null || type == typeof(TheGreatTelescope) || !Founding.Enabled) return true;
                long now = DeterministicClock.Ticks;
                Rectangle area = target.get_CellArea();
                ZXEntity proto = Build.For(type)?.Entity;
                if (proto != null && proto.CellSize.Width * proto.CellSize.Height != area.Width * area.Height)
                    area = new Rectangle(area.X, area.Y, proto.CellSize.Width, proto.CellSize.Height); // as PerformBuild places it
                long left = TicksLeft(area, now);
                if (left <= 0) return true;
                Refused++;
                BuildRefund.MarkRefused(); // the order paid already: refunded when its Execute ends
                Log.Info("WallRules: refused a " + type.Name + " at " + area + ": a wall broke there, " + SecondsLeft(left) + " s left (tick " + now + ")");
                bool own = !Settlements.Active || Settlements.Context <= 0 || Settlements.Context == Founding.SettlementOf(Net.Lockstep.LocalPlayer);
                if (own)
                {
                    try { ZX.Systems.SysSoundSystem.Current.PlayInvalidSound(); } catch { }
                    try { ZXSystem_GameLevel.get_Current()?.ShowMessage(Text(left), Color.Orange, 4000); } catch { }
                }
                __result = null;
                return false;
            }
        }
    }
}
