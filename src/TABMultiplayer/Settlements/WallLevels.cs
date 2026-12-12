using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection.Emit;
using System.Text;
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
    /// They Hunger's wall strength, zombie toughness and repair rules (user 2026-12-11), only in a They Hunger game:
    ///
    ///  - Wall strengthening: every settlement has one wall level (from 1, or HungerRules.WallStartLevel in a room with big waves; no limit), raised on its Command Center
    ///    ("벽 강화"). Level L makes its walls and gates (wooden and stone) take damage / (1 + <see cref="WallStep"/> × (L − 1)),
    ///    the same as that much more life without touching the shared parameter objects (a save keeps nothing extra
    ///    but the level), and repairs them that much faster. L → L + 1 costs <see cref="WallCost"/> × L.
    ///  - Zombie toughness: every <see cref="ToughEveryDays"/> days every zombie gets a step harder (damage divided by
    ///    HungerRules.ToughAt, the steps growing towards the final day): zombies get both more (the waves' growth) and
    ///    harder (this) with the days.
    ///  - Zombie attack (user 2026-12-13): +1 % every 12 hours from day 15 (HungerRules.ZombieAttackAt). The entrance
    ///    holds only so many attackers, so bigger waves alone could not break strengthened walls kept repaired.
    ///  - Repairs with zombies near: the game refuses to start a repair with enemies within 4 cells
    ///    (Structure.HasNearEnemies); here they start anyway (RepairNearEnemiesPatch).
    ///
    /// Simulation: the level changes only by a lockstep order (the building level order on a Command Center); the
    /// factors read only simulation state (the level, the game day), the same on every PC at the same tick.
    /// </summary>
    internal static class WallLevels
    {
        /// <summary>Each wall level adds this much of the level-1 strength (and repair speed).</summary>
        public const double WallStep = 0.4; // 0.5 before 2026-12-11 evening (user: "모든 업그레이드의 배율을 조금 낮춰도")
        /// <summary>The price of level L → L + 1 is this × L.</summary>
        public static readonly ZXResourcesCost WallCost = new ZXResourcesCost { Gold = 200, Wood = 40, Stone = 40 };
        /// <summary>Zombies get a step harder every this many days (user 2026-12-11 evening: 2, before a little a day from day 5) ...</summary>
        public const int ToughEveryDays = 2;
        /// <summary>... by about this many percent a day at first (a lobby choice, HungerRules; 3 by default).</summary>
        public static int ToughPerDay => HungerRules.ToughPerDay;

        private static readonly Dictionary<int, int> Levels = new Dictionary<int, int>();
        private static readonly object Gate = new object();
        /// <summary>Read on many threads (damage): replaced whole, never changed in place. Index = settlement, 0 = never strengthened.</summary>
        private static volatile int[] _levels = new int[0];

        public static void Clear()
        {
            lock (Gate) { Levels.Clear(); Publish(); }
            TestZombieAttack = -1;
            TestZombieLogs = 0;
        }

        /// <summary>
        /// The level every settlement's walls start at (HungerRules.WallStartLevel: a bigger wave size starts higher). Only
        /// in a They Hunger game; the lobby's values are the same on every PC from the game start.
        /// </summary>
        public static int StartLevel => Founding.Enabled ? HungerRules.WallStartLevel(HungerRules.WavePercent) : 1;

        /// <summary>The settlement's level: what it bought, at least the start level (an older save below it is raised).</summary>
        public static int LevelOf(int settlement)
        {
            lock (Gate) return Math.Max(StartLevel, Levels.TryGetValue(settlement, out int l) ? l : 1);
        }

        public static int Percent(int level) => (int)Math.Min(int.MaxValue, Math.Round(100 * (1 + WallStep * (Math.Max(1, level) - 1))));

        private static void Publish()
        {
            int max = Levels.Count == 0 ? 0 : Levels.Keys.Max();
            var p = new int[max + 1];
            for (int s = 0; s <= max; s++) p[s] = Levels.TryGetValue(s, out int l) ? l : 0;
            _levels = p;
        }

        /// <summary>A wall (wooden or stone) or a gate (wooden or stone) that players build.</summary>
        public static bool IsWall(DXEntity e) => e is Wall || e is GateWood || e is GateStone;

        private static int OwnerOf(DXEntity e) => Settlements.Active ? Settlements.OwnerOf(e) : 1;

        /// <summary>A wall's strength in percent of the game's (100 = level 1, not a wall, or not a They Hunger game).</summary>
        public static int WallPercent(DXEntity e)
        {
            if (!IsWall(e)) return 100;
            int s = OwnerOf(e);
            if (s <= 0) return 100;
            int[] p = _levels;
            return Percent(Math.Max(StartLevel, s < p.Length ? p[s] : 1));
        }

        /// <summary>Every zombie's toughness in percent (100 before day <see cref="ToughEveryDays"/>).</summary>
        public static int ZombiePercent()
        {
            int day = ZXLevelState.get_Current()?.ColonyDays ?? 0;
            return HungerRules.ToughNow(day, ToughPerDay, HungerRules.FinalDay); // the hard part comes in over the early days (2026-12-12)
        }

        public static ZXResourcesCost Cost(int level) => new ZXResourcesCost
        {
            Gold = Times(WallCost.Gold, level),
            Wood = Times(WallCost.Wood, level),
            Stone = Times(WallCost.Stone, level),
            Iron = Times(WallCost.Iron, level),
        };

        private static int Times(int v, int level) => (int)Math.Min(int.MaxValue, (long)v * Math.Max(1, level));

        /// <summary>The building level order on a Command Center (every PC, frame start, the settlement's own context).</summary>
        public static void Apply(int s, int seenLevel, Func<ZXResourcesCost, bool> pay, Action<string, System.Drawing.Color> tell)
        {
            int level = LevelOf(s);
            if (level != seenLevel) { Log.Info("WallLevels: settlement " + s + "'s walls are at level " + level + " already (order for " + seenLevel + ")"); return; }
            ZXResourcesCost cost = Cost(level);
            if (!pay(cost)) return;
            lock (Gate) { Levels[s] = level + 1; Publish(); }
            Log.Info("WallLevels: settlement " + s + "'s walls level " + level + " -> " + (level + 1) + " at tick " + DeterministicClock.Ticks
                     + ": strength and repair " + Percent(level + 1) + "%");
            tell("벽 강화 " + (level + 1) + "단계: 벽·성문 내구도와 수리 속도 " + Percent(level + 1) + "%", System.Drawing.Color.YellowGreen);
        }

        // ---------------- sidecar ("wlevel <settlement> <level>") ----------------

        public static void WriteSidecar(StringBuilder sb)
        {
            lock (Gate)
                foreach (var kv in Levels.OrderBy(k => k.Key))
                    if (kv.Value > 1) sb.Append("wlevel ").Append(kv.Key.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(kv.Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

        public static void ReadSidecarLine(string[] f)
        {
            if (f.Length != 3) return;
            if (!int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) || s <= 0) return;
            if (!int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int level)) return;
            lock (Gate) { Levels[s] = Math.Max(1, level); Publish(); }
        }

        public static int Count { get { lock (Gate) return Levels.Count; } }

        // ---------------- the rules ----------------

        // ---------------- zombie attack (user 2026-12-13) ----------------

        /// <summary>Test: the zombies' extra attack in percent in place of the day's (-1: the day's). Every PC, logic tick.</summary>
        internal static int TestZombieAttack = -1;
        /// <summary>Test: this many zombie blows are still logged (with what the target really lost: AppliedPatch).</summary>
        internal static int TestZombieLogs;
        /// <summary>Test: the target of the blow being logged (the damage it really takes is logged too).</summary>
        [ThreadStatic] internal static ulong _testBlowTarget;

        /// <summary>The zombies' extra attack now, in percent (HungerRules.ZombieAttackAt: +1 % every 12 hours from day 15).</summary>
        public static int ZombieAttackBonus()
        {
            if (!Founding.Enabled) return 0;
            if (TestZombieAttack >= 0) return TestZombieAttack;
            return HungerRules.ZombieAttackAt(ZXLevelState.get_Current()?.ColonyHours ?? 0);
        }

        /// <summary>
        /// A zombie's blow (melee, spit, explosion: everything goes through PerformAttackEffectOnTarget) carries the day's
        /// extra attack. Damage is a whole number and a weak zombie's is small, so the fraction is rounded up by chance: a
        /// hash of the attacker, the target and the tick (the same on every PC), so +1 % gives +1 % on average.
        /// </summary>
        [HarmonyPatch(typeof(ZXCommand), nameof(ZXCommand.PerformAttackEffectOnTarget))]
        private static class ZombieAttackPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ZXEntity actor, ZXEntity zxEntity, ref int damage)
            {
                if (damage <= 0 || !(actor is Zombie) || !Founding.Enabled) return;
                int bonus = ZombieAttackBonus();
                if (bonus <= 0) return;
                int was = damage;
                damage = Scale(damage, bonus, actor.ID, zxEntity?.ID ?? 0, DeterministicClock.Ticks);
                if (TestZombieLogs > 0 && System.Threading.Interlocked.Decrement(ref TestZombieLogs) >= 0)
                {
                    _testBlowTarget = zxEntity?.ID ?? 0;
                    Log.Info("WallLevels test: zombie attack " + actor.Template?.Name + " #" + actor.ID + " on " + zxEntity?.Template?.Name + " #" + (zxEntity?.ID ?? 0)
                             + " (+" + bonus + "%): damage " + was + " -> " + damage);
                }
            }

            [HarmonyPostfix]
            private static void Postfix() => _testBlowTarget = 0;
        }

        public static int Scale(int damage, int bonus, ulong actor, ulong target, long tick)
        {
            long scaled = (long)damage * (100 + bonus);
            long whole = scaled / 100;
            int rest = (int)(scaled % 100);
            if (rest > 0)
            {
                ulong h = 1469598103934665603UL;
                foreach (ulong v in new[] { actor, target, (ulong)tick }) { h ^= v; h *= 1099511628211UL; h ^= h >> 29; }
                if ((int)(h % 100) < rest) whole++;
            }
            return (int)Math.Min(int.MaxValue, whole);
        }

        /// <summary>Damage to a strengthened wall and to a zombie: divided by its strength (at least 1 when there was any).</summary>
        [HarmonyPatch(typeof(CLife), "ComputeAppliedDamage")]
        private static class DamagePatch
        {
            [HarmonyPostfix]
            private static void Postfix(CLife __instance, ref int __result)
            {
                if (__result <= 0 || !Founding.Enabled) return;
                int pct = LifePercentOf(__instance.Entity);
                int was = __result;
                if (pct > 100) __result = (int)Math.Max(1, ((long)__result * 100 + pct / 2) / pct);
                if (_testBlowTarget != 0 && __instance.Entity?.ID == _testBlowTarget)
                    Log.Info("WallLevels test: ... the target takes " + __result + (pct > 100 ? " (" + was + " after armour, its strength " + pct + "%)" : " (after armour)") + ", life " + __instance.Life);
            }
        }

        /// <summary>An entity's toughness in percent: damage to it is divided by it (DamagePatch).</summary>
        public static int LifePercentOf(DXEntity e) => e is Zombie ? ZombiePercent() : e is HumanArmyUnit ? UnitLevels.LifePercentOf(e) : WallPercent(e);

        private static int Effective(int life, int pct) => (int)Math.Min(int.MaxValue, ((long)life * pct + 50) / 100);

        /// <summary>
        /// The selection panel's life shows the life the toughness gives (user 2026-12-11: "늘어난 체력이 표시되게"): a
        /// zombie of day 30 at +3 % a day with the game's 35 shows 61 / 61, a level 2 wall 150 %. The toughness divides the
        /// damage instead of raising the shared life values, so the game itself shows the base. UI only.
        /// </summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.UpdateEntityInfo))]
        private static class LifeDisplayPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXSystem_GameLevel __instance)
            {
                try
                {
                    if (!Founding.Enabled) return;
                    ZXEntity e = CSelectable.get_CurrentEntitySelected();
                    CLife life = e?.get_CLife();
                    if (life == null || e.get_Params() == null) return;
                    int pct = LifePercentOf(e);
                    if (pct <= 100) return;
                    if (!(__instance._OEntityInfo?["@Life"] is DXTextObject text) || !text.Visible || string.IsNullOrEmpty(text.Text)) return;
                    int max = Effective(e.get_Params().Life, pct);
                    string now = text.Text.TrimStart().StartsWith("*", StringComparison.Ordinal) ? "*" : Effective(life.Life, pct).ToString(CultureInfo.InvariantCulture);
                    text.Text = now + " / " + max + " ";
                    if (text.Tag is ZXHelp help) help.Description = string.Format(ZXSystem.W("LifeHelp"), now, max) + "\n(기본 " + e.get_Params().Life + "의 " + pct + "%)"
                        + (e is Zombie && ZombieAttackBonus() > 0 ? "\n오늘 좀비 공격력 +" + ZombieAttackBonus() + "%" : "");
                }
                catch (Exception ex) { Log.Error("WallLevels: life display failed", ex); }
            }
        }

        /// <summary>A strengthened wall's repair: the game's step (once a second) once more for every extra percent.</summary>
        [HarmonyPatch(typeof(Repair), "OnUpdate")]
        private static class RepairSpeedPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity actor)
            {
                if (actor == null || !Founding.Enabled) return;
                int pct = WallPercent(actor);
                if (pct <= 100) return;
                ZXEntityDefaultParams p = actor.get_Params();
                CLife life = actor.GetComponent<CLife>();
                CBuilder builder = actor.GetComponent<CBuilder>();
                if (p == null || life == null || builder == null || p.BuildingTime == 0 || !DXGame.Current.IsIAIterationModule(60)) return;
                int step = Math.Max(1, p.Life / p.BuildingTime);
                int extra = (int)((long)step * (pct - 100) / 100);
                if (extra <= 0) return;
                life.AddLife(extra);
                builder.LifeRepaired += extra;
                builder.BuildingFactor += (pct - 100) / 100f / p.BuildingTime;
            }
        }

        /// <summary>Repairs start with zombies near too (Repair.IsEnabledFor's HasNearEnemies check, in a They Hunger game).</summary>
        [HarmonyPatch(typeof(Repair), nameof(Repair.IsEnabledFor))]
        private static class RepairNearEnemiesPatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var getter = AccessTools.PropertyGetter(typeof(Structure), nameof(Structure.HasNearEnemies));
                var ours = AccessTools.Method(typeof(WallLevels), nameof(NearEnemiesStopRepair));
                int n = 0;
                foreach (CodeInstruction ins in instructions)
                {
                    if (ins.Calls(getter)) { ins.opcode = OpCodes.Call; ins.operand = ours; n++; }
                    yield return ins;
                }
                Log.Info("WallLevels: " + n + " near-enemies check(s) in Repair.IsEnabledFor replaced");
            }
        }

        public static bool NearEnemiesStopRepair(Structure s) => !Founding.Enabled && s.HasNearEnemies;
    }
}
