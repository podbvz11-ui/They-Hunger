using System;
using System.Globalization;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// The selection panel shows what the upgrades give (user 2026-12-11 evening: "모든 업그레이드가 건물이나 유닛 정보에도
    /// 적용되게"). The game reads most of its numbers from the shared parameters, which the levels leave alone:
    ///  - the name says the level: "(레벨 3)" on a building of a levelled kind, the cards on a soldier ("(공격+6% 공속+5%)",
    ///    and an old save's "강화 2단계"), "(벽 2단계)" on the Command Center;
    ///  - storage: the level's storage (BuildingLevels.StoragePatch adds it to the settlement's);
    ///  - attack damage: the soldier's strengthened damage (UnitLevels.AttackPatch, then UnitCards.AttackPatch);
    ///  - life: WallLevels.LifeDisplayPatch (zombie toughness, walls, soldiers).
    /// Workers, gold, food, energy, wood, stone, iron and oil come from the building's own totals, which have the level
    /// already. UI only: nothing of the simulation changes.
    /// </summary>
    internal static class LevelInfo
    {
        /// <summary>The level text after the name, or null (level 1, or nothing that levels).</summary>
        private static string Suffix(ZXEntity e)
        {
            if (e == null || e.Team != ZXTeamType.Player) return null;
            if (e is CommandCenter)
            {
                int w = WallLevels.LevelOf(BuildingLevels.OwnerOf(e));
                return w > 1 ? " (벽 " + w + "단계)" : null;
            }
            if (e is HumanArmyUnit)
            {
                int u = UnitLevels.LevelOf(BuildingLevels.OwnerOf(e), UnitLevels.KindOf(e)); // old saves' strengthening
                int atk = UnitCards.BonusOf(e, UnitCards.Stat.Attack), spd = UnitCards.BonusOf(e, UnitCards.Stat.Speed), rng = UnitCards.BonusOf(e, UnitCards.Stat.Range);
                string cards = (atk > 0 ? " 공격+" + atk + "%" : "") + (spd > 0 ? " 공속+" + spd + "%" : "") + (rng > 0 ? " 사거리+" + rng + "%" : "");
                string level = u > 1 ? "강화 " + u + "단계" + (cards.Length > 0 ? "," : "") : "";
                return level.Length + cards.Length > 0 ? " (" + (level + cards).Trim() + ")" : null;
            }
            if (!BuildingLevels.IsLevelable(e)) return null;
            int l = BuildingLevels.LevelOf(e);
            return l > 1 ? " (레벨 " + l + ")" : null;
        }

        /// <summary>
        /// After the game has filled the panel (every frame): the name, then the feature slots. Not a patch on
        /// ZXFeaturesManager: patching it ran its static constructor at the mod's load, before the game's texts, and the
        /// whole panel failed from then on (2026-12-11).
        /// </summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.UpdateEntityInfo))]
        private static class InfoPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXSystem_GameLevel __instance)
            {
                if (!Founding.Enabled || __instance._OEntityInfo == null || !__instance._OEntityInfo.Visible) return;
                ZXEntity e = CSelectable.get_CurrentEntitySelected();
                if (e is Zombie)
                {
                    try { Features(__instance._Features, e); }
                    catch (Exception ex) { LogOnce("zombie features", ex); }
                    return;
                }
                if (e == null || e.Team != ZXTeamType.Player) return;
                try
                {
                    string suffix = Suffix(e);
                    if (suffix != null && __instance._OEntityInfo["@Name"] is DXTextObject name && !string.IsNullOrEmpty(name.Text)
                        && !name.Text.EndsWith(suffix, StringComparison.Ordinal))
                        name.Text += suffix;
                }
                catch (Exception ex) { LogOnce("name", ex); }
                try { Features(__instance._Features, e); }
                catch (Exception ex) { LogOnce("features", ex); }
            }
        }

        private static int _errors, _zombieLogs;

        private static void LogOnce(string what, Exception ex)
        {
            if (_errors++ < 3) Log.Error("LevelInfo: " + what + " failed", ex);
        }

        private static void Features(ZXFeaturesManager features, ZXEntity e)
        {
            if (features?._Features == null || features.ScnObject == null || !features.ScnObject.Visible) return;
            foreach (ZXFeatureControl f in features._Features)
            {
                if (f?.ScnObject == null || !f.ScnObject.Visible) continue;
                string text = null;
                if (ReferenceEquals(f.Help, ZXFeaturesManager._HelpResourcesStorage) && BuildingLevels.IsLevelable(e))
                {
                    int level = BuildingLevels.LevelOf(e), storage = e.get_Params()?.ResourcesStorage ?? 0;
                    if (level > 1 && storage > 0) text = "+" + BuildingLevels.Scale(storage, level).ToString(CultureInfo.InvariantCulture);
                }
                else if (ReferenceEquals(f.Help, ZXFeaturesManager._HelpAttackDamage) && e is HumanArmyUnit u)
                {
                    int pct = UnitLevels.AttackPercentOf(u), card = UnitCards.BonusOf(u, UnitCards.Stat.Attack), damage = u.DefaultAttackCommand?.get_Params()?.Damage ?? 0;
                    long shown = ((long)damage * pct + 50) / 100; // as the attack: the levels, then the cards
                    if (card > 0) shown = (shown * (100 + card) + 50) / 100;
                    if ((pct > 100 || card > 0) && damage > 0) text = shown.ToString(CultureInfo.InvariantCulture);
                }
                else if (ReferenceEquals(f.Help, ZXFeaturesManager._HelpAttackDamage) && e is Zombie z)
                {
                    int bonus = WallLevels.ZombieAttackBonus(), damage = z.DefaultAttackCommand?.get_Params()?.Damage ?? 0;
                    if (bonus > 0 && damage > 0) text = ZombieDamageText(damage, bonus);
                    if (text != null && f.Text != text && _zombieLogs++ < 5)
                        Log.Info("LevelInfo: " + z.Template?.Name + " #" + z.ID + " attack shown " + text + " (the game's " + f.Text + ", +" + bonus + "%)");
                }
                if (text == null || f.Text == text) continue;
                f.Text = text;
                f.Update();
            }
        }

        /// <summary>
        /// A zombie's attack with the day's extra (WallLevels.ZombieAttackPatch): what a blow does on average, the fraction
        /// rounded as the blows round it by chance (a weak zombie's 10 at +7 % shows 10.7).
        /// </summary>
        internal static string ZombieDamageText(int damage, int bonus)
        {
            long tenths = ((long)damage * (100 + bonus) + 5) / 10;
            return tenths % 10 == 0 ? (tenths / 10).ToString(CultureInfo.InvariantCulture) : (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture);
        }
    }
}
