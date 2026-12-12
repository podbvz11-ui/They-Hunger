using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// What a They Hunger settlement starts with once its Command Center stands (user 2026-12-11): 300 gold, 20 stone
    /// (user 2026-12-12), a Command Center that gives 50 colonists and workers, 80 food and 300 storage of every resource
    /// but gold (gold has no limit), and 6 rangers next to it.
    ///
    /// The stock and the rangers come with the founding order (Founding.Apply: frame start, every PC, the settlement's
    /// context, seeded IDs). The Command Center's numbers are added where the game sums every building's supply
    /// (ZXLevelState.UpdateResourcesStats, once per settlement), the same way as the building levels' storage: the shared
    /// parameter objects stay the game's. Before ResourceBoost's factor, so the lobby's resource multiplier scales them.
    /// </summary>
    internal static class StartKit
    {
        public const int Gold = 300, Stone = 20, Colonists = 50, Workers = 50, Food = 80, Storage = 300, Rangers = 6;

        /// <summary>Founding.Apply, inside the settlement's context and the seeded scope, right after the Command Center.</summary>
        public static void Give(CommandCenter cc, int s)
        {
            ZXLevelState st = ZXLevelState.get_Current();
            if (st != null) { st.Gold = Gold; st.Stone += Stone; } // stone: user 2026-12-12 ("처음 자원에 석재 20개도 추가")
            var made = new List<string>();
            DXEntityTemplate ranger = EntityTemplates.Units.get_Ranger();
            foreach (Point p in FreeCellsAround(cc).Take(Rangers))
            {
                DXEntity u = ranger.CreateInstance();
                u.Cell = p;
                u.AddToScene();
                made.Add("#" + u.ID + " " + p);
            }
            Log.Info("StartKit: settlement " + s + " gets " + Gold + " gold, " + Stone + " stone (now " + (st?.Stone ?? 0) + ") and " + made.Count + " rangers (" + string.Join(", ", made) + ")");
        }

        /// <summary>Free walkable cells around the Command Center, nearest rings first, one cell apart, in a fixed order.</summary>
        private static IEnumerable<Point> FreeCellsAround(DXEntity cc)
        {
            Rectangle a = cc.CellArea;
            var used = new HashSet<Point>();
            for (int r = 2; r <= 10; r++)
                for (int x = a.Left - r; x < a.Right + r; x++)
                    for (int y = a.Top - r; y < a.Bottom + r; y++)
                    {
                        if (x > a.Left - r && x < a.Right + r - 1 && y > a.Top - r && y < a.Bottom + r - 1) continue; // only the ring's edge
                        var p = new Point(x, y);
                        if (!DXWorldGrid.ExistCell(p) || used.Contains(p) || !DXWorldGrid.IsCellAvailable(p, (uint)ZXBlockMask.All)) continue;
                        for (int dx = -1; dx <= 1; dx++)
                            for (int dy = -1; dy <= 1; dy++)
                                used.Add(new Point(x + dx, y + dy));
                        yield return p;
                    }
        }

        /// <summary>The Command Center's supply in They Hunger (see the class).</summary>
        [HarmonyPatch(typeof(ZXLevelState), nameof(ZXLevelState.UpdateResourcesStats))]
        private static class SupplyPatch
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.High)]
            private static void Postfix(ZXLevelState __instance, bool __runOriginal)
            {
                if (!__runOriginal || !Founding.Enabled) return;
                int counted = 0;
                foreach (CommandCenter cc in DXGame.Current.EntitiesOfType<CommandCenter>())
                {
                    // The settlement being counted: its buildings are the Player team's now.
                    if (cc == null || cc.Disposed || cc.Team != ZXTeamType.Player || cc.DisabledManually || cc.Infected || !cc.CanSupplyResources) continue;
                    ZXEntityDefaultParams p = cc.get_Params();
                    if (p == null) continue;
                    __instance._Colonists += Colonists - p.Colonists;
                    __instance._TotalWorkers += Workers - cc.TotalWorkersSupply;
                    __instance._TotalFood += Food - cc.TotalFoodSupply;
                    __instance._TotalResourcesStorage += Storage - p.ResourcesStorage;
                    if (counted == 0) counted = Settlements.Active ? Settlements.OwnerOf(cc) : 1;
                }
                if (counted <= 0) return;
                // The developer mode's extras (Ctrl+F10), per settlement.
                int extra = UI.DevMode.SupplyOf(counted);
                __instance._Colonists += extra;
                __instance._TotalWorkers += extra;
                __instance._TotalFood += extra;
                __instance._TotalEnergy += extra;
                __instance._TotalResourcesStorage += UI.DevMode.StorageOf(counted);
            }
        }
    }
}
