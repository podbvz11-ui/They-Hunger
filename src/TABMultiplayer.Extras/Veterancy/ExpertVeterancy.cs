using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using HarmonyLib;
using ZX;
using ZX.Entities;
using ZX.Systems;

namespace TABMultiplayer.Extras.Veterancy
{
    /// <summary>
    /// Expert Veterancy (user, 2026-12-03): army units climb 5 ranks with kills, each rank much harder to reach than the
    /// one before and with a big reward. The rank comes from the experience the game already keeps and saves
    /// (Human.Experience: the Power of every zombie the unit killed), so there is no new saved state, and every PC
    /// computes the same rank on the same tick. Rank 1 is the game's own veteran.
    /// </summary>
    internal static class ExpertVeterancy
    {
        /// <summary>Experience for rank 1..5 as a multiple of the unit's own veteran threshold (user: hard to obtain).</summary>
        internal static readonly int[] RankFactor = { 1, 4, 10, 25, 60 };

        /// <summary>
        /// Unit types the game never makes veteran (no threshold in their data). User, 2026-12-04: their rank 1 needs the
        /// Soldier's veteran threshold, and ranks 2..5 the same multiples as every other unit.
        /// </summary>
        private static readonly HashSet<string> BigUnits = new HashSet<string>(StringComparer.Ordinal) { "Lucifer", "Thanatos", "Titan", "Mutant" };

        /// <summary>The Soldier's veteran threshold, read from the game's data at every game start (80 if not found).</summary>
        private static int _soldierThreshold;
        private const int SoldierFallback = 80;

        private static int SoldierThreshold()
        {
            int t = _soldierThreshold;
            if (t > 0) return t;
            try
            {
                var dic = ZXGame.get_Current()?.DicDefaultParamsPerTemplate;
                if (dic != null && dic.TryGetValue("SoldierRegular", out ZXEntityDefaultParams p) && p != null && p.ExperienceNeededToVeteran > 0) t = p.ExperienceNeededToVeteran;
            }
            catch { }
            if (t <= 0) t = SoldierFallback;
            _soldierThreshold = t; // every thread computes the same value: a harmless race
            return t;
        }

        public static void Patch(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(Human), nameof(Human.AddExperience)),
                prefix: new HarmonyMethod(typeof(ExpertVeterancy), nameof(AddExperiencePrefix)),
                postfix: new HarmonyMethod(typeof(ExpertVeterancy), nameof(AddExperiencePostfix)));
            RankBonuses.Patch(harmony);
            RankPanel.Patch(harmony);
        }

        /// <summary>A new game with the rule on (statics of this rule start fresh).</summary>
        public static void Reset()
        {
            _soldierThreshold = 0;
            ExtrasEntry.Info("ExpertVeterancy: big units (" + string.Join(", ", BigUnits.OrderBy(x => x, StringComparer.Ordinal)) + ") reach rank 1 at the Soldier's " + SoldierThreshold() + " xp; ranks 1-5 at " + string.Join("/", RankFactor) + " times the unit's threshold");
            if (_dumped) return;
            _dumped = true;
            // Once per process: the real values of the army units, to tune the ranks against (log only).
            try
            {
                foreach (var pair in ZXGame.get_Current().DicDefaultParamsPerTemplate)
                {
                    ZXEntityDefaultParams p = pair.Value;
                    if (p == null || p.ExperienceNeededToVeteran <= 0 && !BigUnits.Contains(pair.Key)) continue;
                    string Attack(ZX.Commands.ZXCommand c)
                    {
                        var a = c?.get_Params();
                        return a == null ? "-" : "damage " + a.Damage + ", range " + a.ActionRange + ", time " + a.TimePreAction + "+" + a.TimeAction + "+" + a.TimePostAction + " ms";
                    }
                    ExtrasEntry.Info("ExpertVeterancy: " + pair.Key + ": life " + p.Life + ", armor " + p.Armor + ", walk " + p.WalkSpeed + ", power " + p.Power
                        + ", veteran at " + p.ExperienceNeededToVeteran + " xp; attack " + Attack(p.AttackCommandBasic) + "; veteran attack " + Attack(p.AttackCommandVeteran));
                }
                ExtrasEntry.Info("ExpertVeterancy: experience per kill (Power): " + string.Join(", ", ZXGame.get_Current().DicDefaultParamsPerTemplate
                    .Where(kv => kv.Value != null && kv.Value.Power > 0 && (kv.Key.StartsWith("Zombie") || kv.Key.StartsWith("Harpy") || kv.Key.StartsWith("Venom") || kv.Key.StartsWith("Giant") || kv.Key.StartsWith("Mutant") || kv.Key.StartsWith("Executor") || kv.Key.StartsWith("Chubby")))
                    .OrderBy(kv => kv.Value.Power).Select(kv => kv.Key + " " + kv.Value.Power)));
            }
            catch (Exception ex) { ExtrasEntry.Error("ExpertVeterancy: unit dump failed", ex); }
        }

        private static bool _dumped;

        public static int RankOf(object entity) => entity is Human h ? Rank(h) : 0;

        /// <summary>The unit's veteran threshold (the game's own; the Soldier's for the big units that have none).</summary>
        internal static int Threshold(Human h)
        {
            int own = h.get_Params()?.ExperienceNeededToVeteran ?? 0;
            if (own > 0) return own;
            return BigUnits.Contains(h.GetType().Name) ? SoldierThreshold() : 0;
        }

        /// <summary>Experience needed for a rank (1..5) of this unit; 0 when it has no ranks.</summary>
        internal static int Needed(Human h, int rank)
        {
            int v = Threshold(h);
            return v <= 0 || rank < 1 || rank > RankFactor.Length ? 0 : RankFactor[rank - 1] * v;
        }

        internal static int Rank(Human h)
        {
            int v = Threshold(h);
            if (v <= 0) return 0;
            int xp = h.Experience, rank = 0;
            while (rank < RankFactor.Length && xp >= RankFactor[rank] * v) rank++;
            return rank;
        }

        private static void AddExperiencePrefix(Human __instance, out int __state) => __state = Rank(__instance);

        /// <summary>Logic tick: a rank above the game's own veteran was reached (message and sound, as the game does for rank 1),
        /// shown only to the unit's owner.</summary>
        private static void AddExperiencePostfix(Human __instance, int __state)
        {
            try
            {
                int now = Rank(__instance);
                if (now != __state) Abilities.OnRankChanged(__instance); // into the rank snapshot at the tick end
                if (now <= __state || now < 2) return;
                // Presentation only (everything above runs on every PC): the message and sound go to the unit's owner.
                if (ExtrasEntry.Foreign(__instance)) return;
                string name = __instance.get_Params()?.Name ?? __instance.GetType().Name;
                ZXSystem_GameLevel.get_Current()?.ShowEventMessage(__instance.Cell, name + ": " + now + "계급 달성" + (now == 5 ? " (정예)!" : "!"),
                    Color.Gold, __instance.GetPortraitImage());
                SysSoundSystem.Current.PlaySoundFile(ZXSoundCategory.Interface, Sounds.Interface.get_VeteranLevelUp(), false);
            }
            catch (Exception ex) { ExtrasEntry.Error("ExpertVeterancy: rank up failed", ex); }
        }
    }
}
