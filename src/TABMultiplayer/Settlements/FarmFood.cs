using System;
using System.Drawing;
using HarmonyLib;
using ZX;
using ZX.Entities;
using ZX.Systems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger (user, 2026-12-10): a farm gives a fixed amount of food wherever it stands. In the game a farm must
    /// touch fertile land and yields food per fertile cell around it; on a They Hunger map it can be built anywhere and
    /// always yields what it would on fully fertile land (every cell of its collection area, its own cells excluded,
    /// times its cell value). The same formula on every PC: it only reads the farm's parameters and its size.
    /// </summary>
    internal static class FarmFood
    {
        /// <summary>The food of a farm of this size on fully fertile land (its base food supply excluded).</summary>
        public static int FullYield(Rectangle cellArea, ZXEntityDefaultParams p)
        {
            int r = p.ResourceCollectionRadius;
            int around = (cellArea.Width + 2 * r) * (cellArea.Height + 2 * r) - cellArea.Width * cellArea.Height;
            return (int)Math.Ceiling(around * p.ResourceCollectionCellValue);
        }

        /// <summary>Test (TestFarmAtTick, logic tick): can a farm stand on land that is not fertile near this cell, and what would it yield.</summary>
        public static void Test(Point around)
        {
            var farm = EntityTemplates.Buildings.get_Farm().CreateInstance() as Structure;
            if (farm == null) { Log.Info("FarmFood test: no farm template"); return; }
            for (int r = 0; r < 40; r++)
                for (int x = around.X - r; x <= around.X + r; x++)
                    for (int y = around.Y - r; y <= around.Y + r; y++)
                    {
                        if (Math.Max(Math.Abs(x - around.X), Math.Abs(y - around.Y)) != r || x < 0 || y < 0) continue;
                        if (DXVision.DXSystem.Get<SysTerrainResources>().TerrainResourceCells[x, y] == ZXTerrainResourceType.Grass) continue; // not fertile land
                        farm.Cell = new Point(x, y);
                        if (!farm.CanBeBuiltAtCell(x, y)) continue;
                        ZXResourcesCost res = DXVision.DXSystem.Get<SysTerrainResources>().GetResourcesAtAreaFor(farm.CellArea, farm);
                        Log.Info("FarmFood test: a farm can be built at " + farm.Cell + " (terrain " + DXVision.DXSystem.Get<SysTerrainResources>().TerrainResourceCells[x, y]
                                 + "), food " + res.Food + " (full yield " + FullYield(farm.CellArea, farm.get_Params()) + ")");
                        return;
                    }
            Log.Info("FarmFood test: no cell near " + around + " takes a farm (" + ZXEntity.MessageForCannotBuildInCurrentCell + ")");
        }

        /// <summary>
        /// First of the postfixes (user 2026-12-12: "농장을 레벨업해도 어느순간 식량이 늘지 않는 버그"): BuildingLevels.SupplyPatch
        /// scales the food by the farm's level afterwards. Run after it, this postfix overwrote the scaled food and a
        /// farm gave the same food at every level.
        /// </summary>
        [HarmonyPatch(typeof(SysTerrainResources), nameof(SysTerrainResources.GetResourcesAtAreaFor))]
        private static class YieldPatch
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.First)]
            private static void Postfix(Rectangle cellArea, ZXEntity entity, ref ZXResourcesCost __result)
            {
                ZXEntityDefaultParams p = entity?.get_Params();
                if (p == null || p.ResourceCollectionType != ZXResourceActivityType.Farming || p.ResourceCollectionRadius <= 0 || !Founding.Enabled) return;
                __result.Food = p.FoodSupply + FullYield(cellArea, p);
            }
        }

        /// <summary>Fertile land is asked for only by the farm's "next to grass" building rule.</summary>
        [HarmonyPatch(typeof(SysTerrainResources), nameof(SysTerrainResources.IsCellAreaNextToTerrain))]
        private static class PlacementPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(ZXTerrainResourceType terrain, ref bool __result)
            {
                if (terrain != ZXTerrainResourceType.Grass || !Founding.Enabled) return true;
                __result = true;
                return false;
            }
        }
    }
}
