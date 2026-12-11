using System;
using System.Collections.Generic;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger hides what has no use in it (user 2026-12-11: "괜히 있어봤자 플레이하는 사람들에게 불편하기만"):
    ///  - houses: only tents (user). Cottages and stone houses are not built, researched (wood and stone workshop) or
    ///    upgraded to; a tent's level (BuildingLevels) grows its gold and workers instead;
    ///  - the fisherman's cottage: the map has no water (FixedMapGame.RemoveWater);
    ///  - the Great Telescope: the map is explored from the start (Founding.ExploreAll), and showing every zombie on a map
    ///    this big costs every PC frames (TelescopeWarning).
    /// Everything else stays (Claude 2026-12-11): the Tesla tower still powers building outside one's stronghold, the inn's
    /// mercenaries come in a custom game too, the other wonders work, the market trades.
    ///
    /// One check in ZXCommand.IsVisibleFor and IsEnabledFor: every command class (Build, Upgrade, Technology) asks it
    /// first. Buildings that already stand (an old save) stay. Simulation: Founding.Enabled is the same on every PC.
    /// </summary>
    internal static class UnusedContent
    {
        /// <summary>Buildings nobody builds or upgrades to in They Hunger.</summary>
        private static readonly HashSet<Type> Buildings = new HashSet<Type>
        {
            typeof(CottageHouse), typeof(StoneHouse), typeof(BunkerHouse), typeof(FishermanCottage), typeof(TheGreatTelescope),
            typeof(MillIron), // the advanced mill: the mill levels up instead (user 2026-12-11)
            // The advanced quarry and farm and the power plant (user 2026-12-11 evening): the quarry, farm and mill level up.
            typeof(AdvancedQuarry), typeof(AdvancedFarm), typeof(PowerPlant),
        };

        /// <summary>Research that only unlocks a hidden building.</summary>
        private static readonly HashSet<Type> Research = new HashSet<Type>
        {
            typeof(TechWoodHouse), typeof(TechStoneHouse), typeof(TechBunkerHouse), typeof(TechTheGreatTelescope),
            typeof(TechIronMill), typeof(TechAdvancedQuarry), typeof(TechAdvancedFarm), typeof(TechPowerPlant),
        };

        /// <summary>Whether They Hunger hides this command (a build, upgrade or research of something it has no use for).</summary>
        public static bool Hidden(ZXCommand c)
        {
            if (c == null || !Founding.Enabled) return false;
            if (c is Technology) return Research.Contains(c.GetType());
            if (c is Build b) return b.EntityType != null && Buildings.Contains(b.EntityType);
            if (c is Upgrade u) return u.EntityType != null && Buildings.Contains(u.EntityType);
            return false;
        }

        [HarmonyPatch(typeof(ZXCommand), nameof(ZXCommand.IsVisibleFor))]
        private static class VisiblePatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXCommand __instance, ref bool __result)
            {
                if (__result && Hidden(__instance)) __result = false;
            }
        }

        [HarmonyPatch(typeof(ZXCommand), nameof(ZXCommand.IsEnabledFor))]
        private static class EnabledPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXCommand __instance, ref bool __result)
            {
                if (__result && Hidden(__instance)) __result = false;
            }
        }

        /// <summary>
        /// Test (with TestHouseUpgradeAtTick, logic tick): which commands settlement 1's Command Center, a tent and a
        /// workshop would show.
        /// </summary>
        public static void Test(long tick)
        {
            try
            {
                CommandCenter cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OfType<CommandCenter>().Where(c => !c.Disposed).OrderBy(c => c.ID).FirstOrDefault();
                if (cc == null) { Log.Info("UnusedContent test: no Command Center"); return; }
                string Shown(ZXCommand c, ZXEntity on) => c == null ? "none" : (c.IsVisibleFor(on) ? "shown" : "hidden") + (Hidden(c) ? " (They Hunger)" : "");
                Log.Info("UnusedContent test at tick " + tick + ": build tent " + Shown(Build.For(typeof(TentHouse)), cc)
                         + ", build cottage " + Shown(Build.For(typeof(CottageHouse)), cc)
                         + ", build stone house " + Shown(Build.For(typeof(StoneHouse)), cc)
                         + ", build fisherman " + Shown(Build.For(typeof(FishermanCottage)), cc)
                         + ", build sawmill " + Shown(Build.For(typeof(Sawmill)), cc)
                         + ", upgrade to cottage " + Shown(Upgrade.For(typeof(CottageHouse)), cc)
                         + ", upgrade to stone wall " + Shown(Upgrade.For(typeof(WallStone)), cc)
                         + ", research cottage " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechWoodHouse)), cc)
                         + ", research stone house " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechStoneHouse)), cc)
                         + ", research telescope " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechTheGreatTelescope)), cc)
                         + ", research stone workshop " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechStoneWorkshop)), cc)
                         + ", research farms " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechFarms)), cc)
                         + ", research advanced mill " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechIronMill)), cc)
                         + ", research advanced quarry " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechAdvancedQuarry)), cc)
                         + ", research advanced farm " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechAdvancedFarm)), cc)
                         + ", research power plant " + Shown(ZXGame.get_Current().GetCommandFromType(typeof(TechPowerPlant)), cc)
                         + ", build power plant " + Shown(Build.For(typeof(PowerPlant)), cc)
                         + ", upgrade to advanced quarry " + Shown(Upgrade.For(typeof(AdvancedQuarry)), cc));
                // Every building that offers research: which of it shows (the research is done there, not at the Command Center).
                var offered = new SortedSet<string>(StringComparer.Ordinal);
                foreach (Building b in DXGame.Current.EntitiesOfType(typeof(Building)).OfType<Building>().Where(x => !x.Disposed).OrderBy(x => x.ID))
                    foreach (ZXCommand c in b.get_CCommandable()?.AvailableCommands?.OfType<Technology>() ?? Enumerable.Empty<Technology>())
                        offered.Add(b.GetType().Name + ":" + c.GetType().Name + "=" + (c.IsVisibleFor(b) ? "shown" : "hidden"));
                Log.Info("UnusedContent test: research offered by buildings: " + (offered.Count == 0 ? "none" : string.Join(", ", offered)));
                TentHouse tent = DXGame.Current.EntitiesOfType(typeof(TentHouse)).OfType<TentHouse>().Where(t => !t.Disposed).OrderBy(t => t.ID).FirstOrDefault();
                if (tent != null)
                {
                    var shown = tent.get_CCommandable()?.AvailableCommands?.Where(c => c != null && c.IsVisibleFor(tent)).Select(c => c.GetType().Name) ?? Enumerable.Empty<string>();
                    Log.Info("UnusedContent test: a tent shows " + string.Join(",", shown));
                }
            }
            catch (Exception ex) { Log.Error("UnusedContent test failed", ex); }
        }
    }
}
