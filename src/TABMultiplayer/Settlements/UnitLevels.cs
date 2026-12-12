using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;
using ZX.Commands;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's unit strengthening (user 2026-12-11), only in a They Hunger game: every settlement has a level per
    /// kind of soldier (ranger, soldier, sniper, Lucifer, Thanatos, Titan, mutant; HumanArmyUnit), from 1 without a limit,
    /// raised from any own soldier of that kind. Level L gives all of that kind's soldiers
    /// more attack (ZXCommand.PerformAttackEffectOnTarget: melee, shots and projectiles all land there) and more life
    /// (damage taken divided by it, WallLevels.DamagePatch), by steps of their own per kind (<see cref="Steps"/>). L → L + 1 costs
    /// the unit's training cost × <see cref="CostFactor"/> × L. Each player's levels are their own.
    ///
    /// Simulation: the level changes only by the lockstep building level order on a soldier; the factors read only the
    /// level and the unit's owner, the same on every PC.
    /// </summary>
    internal static class UnitLevels
    {
        /// <summary>
        /// The strengthening button on a soldier. Off since 2026-12-12 (user: "기존의 유닛을 레벨업 시키는 시스템은 없애줘. 인게임
        /// 내에서만 삭제하고 ... 기능 자체는 저장해놔"): the unit cards (UnitCards) took its place. The code stays; an older
        /// save's levels still count.
        /// </summary>
        public static readonly bool ButtonShown = false;

        public const double UnitStep = 0.16; // the steps 4/5 of 2026-12-11 morning's (user, evening: "배율을 조금 낮춰도")
        public const int CostFactor = 10;

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, int> Levels = new Dictionary<string, int>();
        /// <summary>Read on many threads (attacks, damage): replaced whole on a change, never changed in place.</summary>
        private static volatile Dictionary<string, int> _snapshot = new Dictionary<string, int>();

        public static void Clear()
        {
            lock (Gate) { Levels.Clear(); _snapshot = new Dictionary<string, int>(); }
            TestWatch = 0;
            _testLogged = 0;
        }

        public static string KindOf(DXEntity e) => e?.Template?.Name ?? "?";

        public static string KindName(DXEntity e) => (e as ZXEntity)?.get_Params()?.Name ?? KindOf(e);

        private static string Key(int s, string kind) => s.ToString(CultureInfo.InvariantCulture) + "|" + kind;

        public static int LevelOf(int s, string kind) => _snapshot.TryGetValue(Key(s, kind), out int l) ? l : 1;

        /// <summary>
        /// What one level adds, per kind of soldier (user 2026-12-11: every kind strengthens its own way), in percent of
        /// the base: (attack, life). Snipers and Thanatos hit harder, Lucifers, Titans and mutants that fight up close
        /// get more life, the cheap ranger the least. Other kinds (heroes): <see cref="UnitStep"/> both.
        /// </summary>
        private static readonly Dictionary<string, (int Attack, int Life)> Steps = new Dictionary<string, (int, int)>(StringComparer.Ordinal)
        {
            ["Ranger"] = (12, 12),
            ["SoldierRegular"] = (16, 16),
            ["Sniper"] = (24, 8),
            ["Lucifer"] = (16, 24),
            ["Thanatos"] = (24, 12),
            ["Titan"] = (20, 20),
            ["Mutant"] = (12, 28),
        };

        public static (int Attack, int Life) StepOf(string kind) =>
            Steps.TryGetValue(kind ?? "", out var s) ? s : ((int)Math.Round(UnitStep * 100), (int)Math.Round(UnitStep * 100));

        private static int Percent(int step, int level) => (int)Math.Min(int.MaxValue, 100 + (long)step * (Math.Max(1, level) - 1));

        public static int AttackPercent(string kind, int level) => Percent(StepOf(kind).Attack, level);

        public static int LifePercent(string kind, int level) => Percent(StepOf(kind).Life, level);

        private static bool Counts(DXEntity e, out HumanArmyUnit u)
        {
            u = e as HumanArmyUnit;
            return u != null && u.Team == ZXTeamType.Player && _snapshot.Count > 0;
        }

        /// <summary>A player's soldier's attack in percent (100: level 1, not a soldier, or no levels yet).</summary>
        public static int AttackPercentOf(DXEntity e)
        {
            if (!Counts(e, out HumanArmyUnit u)) return 100;
            string kind = KindOf(u);
            return AttackPercent(kind, LevelOf(BuildingLevels.OwnerOf(u), kind));
        }

        /// <summary>A player's soldier's life in percent (damage taken is divided by it).</summary>
        public static int LifePercentOf(DXEntity e)
        {
            if (!Counts(e, out HumanArmyUnit u)) return 100;
            string kind = KindOf(u);
            return LifePercent(kind, LevelOf(BuildingLevels.OwnerOf(u), kind));
        }

        public static ZXResourcesCost Cost(ZXEntity unit, int level)
        {
            ZXEntityDefaultParams p = unit.get_Params();
            long f = (long)CostFactor * Math.Max(1, level);
            int T(int v) => (int)Math.Min(int.MaxValue, Math.Max(0, v) * f);
            return new ZXResourcesCost { Gold = T(p.GoldCost), Wood = T(p.WoodCost), Stone = T(p.StoneCost), Iron = T(p.IronCost), Oil = BuildingLevels.OilShare(T(p.OilCost)) };
        }

        /// <summary>The building level order on an own soldier (every PC, frame start).</summary>
        public static void Apply(int s, HumanArmyUnit unit, int seenLevel, Func<ZXResourcesCost, bool> pay, Action<string, System.Drawing.Color> tell)
        {
            string kind = KindOf(unit);
            int level = LevelOf(s, kind);
            if (level != seenLevel) { Log.Info("UnitLevels: settlement " + s + "'s " + kind + " is at level " + level + " already (order for " + seenLevel + ")"); return; }
            if (!pay(Cost(unit, level))) return;
            lock (Gate) { Levels[Key(s, kind)] = level + 1; _snapshot = new Dictionary<string, int>(Levels); }
            Log.Info("UnitLevels: settlement " + s + "'s " + kind + " level " + level + " -> " + (level + 1) + " at tick " + DeterministicClock.Ticks + ": attack " + AttackPercent(kind, level + 1) + "%, life " + LifePercent(kind, level + 1) + "%");
            tell(KindName(unit) + " 강화 " + (level + 1) + "단계: 공격력 " + AttackPercent(kind, level + 1) + "%, 체력 " + LifePercent(kind, level + 1) + "%", System.Drawing.Color.YellowGreen);
        }

        // ---------------- sidecar ("ulevel <settlement> <kind> <level>") ----------------

        public static void WriteSidecar(StringBuilder sb)
        {
            lock (Gate)
                foreach (var kv in Levels.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (kv.Value <= 1) continue;
                    string[] sk = kv.Key.Split('|');
                    sb.Append("ulevel ").Append(sk[0]).Append(' ').Append(sk[1]).Append(' ').Append(kv.Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
                }
        }

        public static void ReadSidecarLine(string[] f)
        {
            if (f.Length != 4) return;
            if (!int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) || s <= 0) return;
            if (!int.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int level)) return;
            lock (Gate) { Levels[Key(s, f[2])] = Math.Max(1, level); _snapshot = new Dictionary<string, int>(Levels); }
        }

        public static int Count { get { lock (Gate) return Levels.Count; } }

        // ---------------- the attack ----------------

        /// <summary>Test: the first attacks of this unit are logged (0: none).</summary>
        internal static ulong TestWatch;
        private static int _testLogged;

        [HarmonyPatch(typeof(ZXCommand), nameof(ZXCommand.PerformAttackEffectOnTarget))]
        private static class AttackPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ZXEntity actor, ref int damage)
            {
                if (damage <= 0 || _snapshot.Count == 0 || !Founding.Enabled) return;
                int pct = AttackPercentOf(actor), was = damage;
                if (pct > 100) damage = (int)Math.Min(int.MaxValue, ((long)damage * pct + 50) / 100);
                if (TestWatch != 0 && actor != null && actor.ID == TestWatch && _testLogged < 3)
                {
                    _testLogged++;
                    Log.Info("UnitLevels test: attack of " + actor.Template?.Name + " #" + actor.ID + " (" + pct + "%): damage " + was + " -> " + damage);
                }
            }
        }
    }
}
