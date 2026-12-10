using System.Collections.Generic;
using System.Drawing;
using HarmonyLib;
using ZX.Entities;
using ZX.Systems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger (user, 2026-12-10): inside its own stronghold a settlement builds anywhere, without energy towers.
    /// The stronghold where a settlement has its Command Center counts as powered for that settlement: every cell of it is
    /// put into the settlement's energy map after each energy pass (EnergyGrids.Recompute), so the game's own rules follow:
    /// a building may be placed there (Structure.CanBePlacedAtSubCell asks HasCellEnergy), it runs there
    /// (DetectIfHasEnergy / _ConnectedToEnergy), and no other settlement may build there (EnergyAreas: another
    /// settlement's energy area). Outside the stronghold energy works as in the game (towers from the Command Center).
    /// Only simulation data (map rooms, Command Center owners) decides it, in a fixed order: the same on every PC.
    /// </summary>
    internal static class StrongholdEnergy
    {
        private static readonly AccessTools.FieldRef<SysMiniMapUpdater, List<int>> Powered =
            AccessTools.FieldRefAccess<SysMiniMapUpdater, List<int>>("_EnergyPoweredCells");

        /// <summary>
        /// The energy map of settlement <paramref name="s"/> is in use (EnergyGrids.Use): power its strongholds' cells.
        /// The game's next rebuild clears cells it did not cover itself and this puts them back, so the map stays whole.
        /// Returns the number of cells that changed.
        /// </summary>
        public static int Fill(SysMiniMapUpdater mm, int s)
        {
            if (!Founding.Enabled || mm?.LayerEnergy == null) return 0;
            int n = mm.LayerEnergy.GetLength(0), changed = 0;
            List<int> powered = Powered(mm);
            foreach (int room in Founding.StrongholdsOf(s))
                foreach (Point p in Founding.StrongholdCells(room))
                {
                    if (p.X < 0 || p.Y < 0 || p.X >= n || p.Y >= n || mm.LayerEnergy[p.X, p.Y] != 0) continue;
                    mm.LayerEnergy[p.X, p.Y] = 1u;
                    powered?.Add(p.X * n + p.Y);
                    changed++;
                }
            if (changed > 0)
            {
                mm._NEnergyMapChanges++;
                mm._LayerEnergyUpdated = true;
            }
            return changed;
        }

        private static bool Placeable(Structure s)
        {
            if (!s.CanBeBuiltAtCell(s.Cell.X, s.Cell.Y)) return false;
            Rectangle a = s.CellArea;
            for (int x = a.Left; x < a.Right; x++)
                for (int y = a.Top; y < a.Bottom; y++)
                    if (!s.CanBePlacedAtSubCell(x, y)) return false;
            return true;
        }

        /// <summary>
        /// Test (TestStrongholdBuildAtTick, logic tick): in settlement 1's stronghold, the cell farthest from its Command
        /// Center where a house fits: is it powered on settlement 1's map, may a house be placed there, and may settlement 2
        /// place one there.
        /// </summary>
        public static void Test()
        {
            List<int> rooms = Founding.StrongholdsOf(1);
            if (rooms.Count == 0) { Log.Info("StrongholdEnergy test: settlement 1 has no stronghold"); return; }
            CommandCenter cc = null;
            foreach (DXVision.DXEntity e in DXVision.DXGame.Current.EntitiesOfType(typeof(CommandCenter)))
                if (e is CommandCenter c && !c.Disposed && Settlements.OwnerOf(c) == 1 && (cc == null || c.ID < cc.ID)) cc = c;
            var house = ZX.EntityTemplates.Buildings.get_TentHouse().CreateInstance() as Structure;
            Point best = Point.Empty;
            double bestD = -1;
            foreach (Point p in Founding.StrongholdCells(rooms[0]))
            {
                double d = (p.X - cc.Cell.X) * (p.X - cc.Cell.X) + (p.Y - cc.Cell.Y) * (p.Y - cc.Cell.Y);
                if (d <= bestD) continue;
                house.Cell = p;
                Rectangle a = house.CellArea;
                a.Inflate(1, 1);
                bool fits = true;
                for (int x = a.Left; x < a.Right && fits; x++)
                    for (int y = a.Top; y < a.Bottom && fits; y++)
                        fits = Founding.StrongholdAt(new Point(x, y)) == rooms[0] && DXVision.DXWorldGrid.IsCellAvailable(new Point(x, y), (uint)ZX.ZXBlockMask.All);
                if (!fits) continue;
                best = p; bestD = d;
            }
            int back = Settlements.Swap(1);
            try
            {
                bool powered = SysMiniMapUpdater.Current.HasRealCellEnergy(best.X, best.Y);
                house.Cell = best;
                bool own = Placeable(house);
                string why = ZX.Entities.ZXEntity.MessageForCannotBuildInCurrentCell;
                Settlements.Swap(2);
                bool otherPowered = SysMiniMapUpdater.Current.HasRealCellEnergy(best.X, best.Y);
                bool other = Placeable(house);
                string otherWhy = ZX.Entities.ZXEntity.MessageForCannotBuildInCurrentCell;
                Log.Info("StrongholdEnergy test: " + best + " is " + System.Math.Sqrt(bestD).ToString("0") + " cells from settlement 1's Command Center; powered "
                         + powered + ", settlement 1 may build " + own + (own ? "" : " (" + why + ")") + "; for settlement 2 powered " + otherPowered
                         + ", may build " + other + (other ? "" : " (" + otherWhy + ")") + "; level Command Center " + (ZX.ZXLevelState.get_Current()?.CurrentCommandCenter != null));
            }
            finally { Settlements.Swap(back); }
            // The stronghold's oil source takes an oil platform of settlement 1.
            back = Settlements.Swap(1);
            try
            {
                OilSource oil = null;
                foreach (DXVision.DXEntity e in DXVision.DXGame.Current.EntitiesOfType(typeof(OilSource)))
                    if (e is OilSource o && Founding.StrongholdAt(o.Cell) == rooms[0]) oil = o;
                if (oil == null) { Log.Info("StrongholdEnergy test: no oil source in settlement 1's stronghold"); return; }
                var platform = ZX.EntityTemplates.Buildings.get_OilPlatform().CreateInstance() as Structure;
                platform.CellArea = oil.CellArea;
                bool ok = Placeable(platform);
                Log.Info("StrongholdEnergy test: oil source at " + oil.CellArea + ", platform at " + platform.CellArea + ": settlement 1 may build " + ok
                         + (ok ? "" : " (" + ZX.Entities.ZXEntity.MessageForCannotBuildInCurrentCell + ")"));
            }
            finally { Settlements.Swap(back); }
        }
    }
}
