using System;
using System.Collections.Generic;
using System.Text;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.Extras.Veterancy
{
    /// <summary>
    /// The unit panel shows the rank and the progress to the next one (display only: it reads the selected unit's
    /// experience on the main thread and writes nothing of the simulation). The game's own veteran field (its icon with
    /// the % to veteran, or "VET") becomes "R2 34%": rank 2, 34% of the way to rank 3. Its tooltip gives the numbers and
    /// the whole ladder: every rank with its threshold and what it adds (stats and ability), the ranks reached marked
    /// (user, 2026-12-06: "zorg ervoor dat deze rangen ook ergens te lezen zijn in de UI").
    /// The big units (Lucifer, Thanatos, Titan, Mutant) have no veteran field in the game: it is added after their
    /// attack speed.
    /// </summary>
    internal static class RankPanel
    {
        private static readonly ZXHelp Help = new ZXHelp("전문가 베테랑", "");

        public static void Patch(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(ZXFeaturesManager), nameof(ZXFeaturesManager.AddFeature)),
                prefix: new HarmonyMethod(typeof(RankPanel), nameof(AddFeaturePrefix)),
                postfix: new HarmonyMethod(typeof(RankPanel), nameof(AddFeaturePostfix)));
        }

        private static HumanArmyUnit Selected()
        {
            if (CSelectable.AllSelected.Count > 1) return null; // the game shows no veteran field for a group either
            return CSelectable.get_CurrentEntitySelected() as HumanArmyUnit;
        }

        /// <summary>The game's veteran field: rank and progress instead.</summary>
        private static void AddFeaturePrefix(DXProjectImage pi, ref ZXFeatureControl.TMode mode, ref string text, ref IZXHelp help)
        {
            try
            {
                if (pi == null || !ReferenceEquals(pi, Images.Icons.get__IconFVeteran())) return;
                HumanArmyUnit u = Selected();
                if (u == null || ExpertVeterancy.Threshold(u) <= 0) return;
                Describe(u, out mode, out text);
                help = Help;
            }
            catch (Exception ex) { ExtrasEntry.Error("RankPanel: veteran field failed", ex); }
        }

        /// <summary>A big unit (no veteran field of the game's own): add one after its attack speed.</summary>
        private static void AddFeaturePostfix(ZXFeaturesManager __instance, DXProjectImage pi)
        {
            try
            {
                if (pi == null || !ReferenceEquals(pi, Images.Icons.get__IconFAttackSpeed())) return;
                HumanArmyUnit u = Selected();
                if (u == null || (u.get_Params()?.ExperienceNeededToVeteran ?? 0) > 0 || ExpertVeterancy.Threshold(u) <= 0) return;
                __instance.AddFeature(ZXFeatureControl.TMode.Yellow, Images.Icons.get__IconFVeteran(), "", Help); // the prefix fills it in
            }
            catch (Exception ex) { ExtrasEntry.Error("RankPanel: big unit field failed", ex); }
        }

        /// <summary>
        /// The abilities per unit type and rank (rank 1..5; null = nothing new at that rank), as the player reads them.
        /// Keep in step with RankBonuses.Table and Abilities.cs.
        /// </summary>
        private static readonly Dictionary<string, string[]> AbilityText = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Ranger"] = new[] { "베테랑 공격", null, "유령: 좀비 공격의 30%가 스치기만 함", "이중 사격: 모든 사격이 두 번 명중", "명사수: 사격의 15%가 작은 좀비를 즉사시킴" },
            ["SoldierRegular"] = new[] { "베테랑 공격", null, null, "관통: 총알이 뒤의 좀비 1마리까지 관통 (60%)", "유탄 발사기: 6칸 안의 좀비 주변에 피해 60, 6초마다" },
            ["Sniper"] = new[] { "베테랑 공격", null, null, "관통: 뒤의 좀비 최대 3마리까지 관통 (75%)", "처형자: 처치하면 즉시 추가 사격 1회" },
            ["Lucifer"] = new[] { null, null, "불타는 땅: 화염이 5초 동안 불을 남김", null, "네이팜: 10초 동안 더 큰 불, 맞은 것은 모두 불탐" },
            ["Thanatos"] = new[] { null, null, "이중 일제 사격", null, "폭격: 가장 밀집한 무리에 로켓 6발, 10초마다" },
            ["Titan"] = new[] { null, null, "자가 수리", "중포", "지진: 5칸 안의 모든 좀비에게 피해 150, 8초마다" },
            ["Mutant"] = new[] { null, "흡혈: 준 피해의 4분의 1만큼 회복", "베기: 대상 옆의 좀비 최대 3마리도 공격 (60%)", null, "광전사: 체력 절반 이하일 때 피해 +100%, 공격 속도 +60%" },
        };

        /// <summary>The stat bonus as text ("+30% damage, -33% damage taken"); empty when there is none.</summary>
        private static string Stats(RankBonuses.Bonus b)
        {
            var parts = new List<string>();
            if (b.Damage > 0) parts.Add("피해 +" + b.Damage + "%");
            if (b.Speed > 0) parts.Add("공격 속도 +" + b.Speed + "%");
            if (b.Range > 0) parts.Add("사거리 +" + b.Range);
            if (b.Toughness > 0) parts.Add("받는 피해 -" + b.Toughness + "%");
            if (b.Regen > 0) parts.Add("초당 체력 +" + b.Regen);
            if (b.Move > 0) parts.Add("이동 속도 +" + b.Move + "%");
            return string.Join(", ", parts);
        }

        /// <summary>The bonus gained from <paramref name="from"/> to <paramref name="to"/> (only what grew).</summary>
        private static RankBonuses.Bonus Gain(RankBonuses.Bonus from, RankBonuses.Bonus to) => new RankBonuses.Bonus
        {
            Damage = Math.Max(0, to.Damage - from.Damage), Speed = Math.Max(0, to.Speed - from.Speed), Range = Math.Max(0, to.Range - from.Range),
            Toughness = Math.Max(0, to.Toughness - from.Toughness), Regen = Math.Max(0, to.Regen - from.Regen), Move = Math.Max(0, to.Move - from.Move),
        };

        /// <summary>What a rank adds to this unit type: its stat gain and its new ability.</summary>
        private static string Adds(string type, int rank)
        {
            var parts = new List<string>();
            if (RankBonuses.TryRanks(type, out RankBonuses.Bonus[] ranks) && rank < ranks.Length)
            {
                string st = Stats(Gain(ranks[rank - 1], ranks[rank]));
                if (st.Length > 0) parts.Add(st);
            }
            if (AbilityText.TryGetValue(type, out string[] ab) && rank - 1 < ab.Length && ab[rank - 1] != null) parts.Add(ab[rank - 1]);
            return parts.Count == 0 ? "-" : string.Join("; ", parts);
        }

        private static void Describe(HumanArmyUnit u, out ZXFeatureControl.TMode mode, out string text)
        {
            int xp = u.Experience, rank = ExpertVeterancy.Rank(u), max = ExpertVeterancy.RankFactor.Length;
            string type = u.GetType().Name;
            string name = u.get_Params()?.Name ?? type;
            var sb = new StringBuilder();
            string title;
            if (rank >= max)
            {
                mode = ZXFeatureControl.TMode.Green;
                text = "정예";
                title = "5계급 중 5계급: 정예";
                sb.Append(name).Append(": 최고 계급에 도달했습니다 (경험치 ").Append(xp).Append(").");
            }
            else
            {
                int from = rank == 0 ? 0 : ExpertVeterancy.Needed(u, rank), to = ExpertVeterancy.Needed(u, rank + 1);
                int pct = to > from ? Math.Max(0, Math.Min(99, (xp - from) * 100 / (to - from))) : 0;
                mode = rank == 0 ? ZXFeatureControl.TMode.Yellow : ZXFeatureControl.TMode.Green;
                text = rank + "급 " + pct + "%";
                title = rank == 0 ? "아직 계급 없음 (전문가 베테랑)" : "5계급 중 " + rank + "계급";
                sb.Append(name).Append(": ").Append(rank + 1).Append("계급까지 경험치 ").Append(xp).Append(" / ").Append(to)
                  .Append(". 좀비를 처치하면 그 좀비의 강함만큼 경험치를 얻습니다.");
            }

            // Every rank with its threshold and what it gives; the ranks reached are marked.
            for (int r = 1; r <= max; r++)
            {
                sb.Append('\n').Append(r <= rank ? "[x] " : "[ ] ").Append(r).Append("계급 (경험치 ").Append(ExpertVeterancy.Needed(u, r)).Append("): ").Append(Adds(type, r));
            }
            if (rank > 0 && RankBonuses.TryRanks(type, out RankBonuses.Bonus[] all))
            {
                string now = Stats(all[Math.Min(rank, all.Length - 1)]);
                if (now.Length > 0) sb.Append('\n').Append("현재: ").Append(now);
            }
            string description = sb.ToString();
            // The open tooltip holds this same ZXHelp object, and OToolTip only redraws when IsEqualTo fails: comparing
            // the object with itself never does, so a new rank or another selected unit would keep the old text.
            if (description != Help.Description || title != Help.Title) Help.Modified = true;
            Help.Title = title;
            Help.Description = description;
        }
    }
}
