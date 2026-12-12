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
    /// but gold (gold has no limit), 10 veteran rangers next to it (inside its stronghold) and stone walls on the
    /// stronghold's entrance.
    ///
    /// The stock and the rangers come with the founding order (Founding.Apply: frame start, every PC, the settlement's
    /// context, seeded IDs). The Command Center's numbers are added where the game sums every building's supply
    /// (ZXLevelState.UpdateResourcesStats, once per settlement), the same way as the building levels' storage: the shared
    /// parameter objects stay the game's. Before ResourceBoost's factor, so the lobby's resource multiplier scales them.
    /// </summary>
    internal static class StartKit
    {
        // Rangers: 10, every one a veteran (user 2026-12-12: "레인저를 10마리로 늘려주고 이 유닛들은 베테랑으로"; 6 before).
        public const int Gold = 300, Stone = 20, Colonists = 50, Workers = 50, Food = 80, Storage = 300, Rangers = 10;

        /// <summary>Stone walls at the stronghold's entrance, at least (user 2026-12-12: "돌벽 8개를 공짜로 줘. 입구에 자동설치";
        /// "돌벽 8개로 다 못막는 입구는 돌벽을 더 설치해줘도 좋아").</summary>
        public const int EntranceWalls = 8;

        /// <summary>Founding.Apply, inside the settlement's context and the seeded scope, right after the Command Center.</summary>
        public static void Give(CommandCenter cc, int s)
        {
            ZXLevelState st = ZXLevelState.get_Current();
            if (st != null) { st.Gold = Gold; st.Stone += Stone; } // stone: user 2026-12-12 ("처음 자원에 석재 20개도 추가")
            var made = new List<string>();
            DXEntityTemplate ranger = EntityTemplates.Units.get_Ranger();
            // Only inside the settlement's own stronghold (user 2026-12-12: "레인저 10명 모두가 내 명당자리 안에 생성되어야해"):
            // the rings around the Command Center can reach past the stronghold's cliffs.
            HashSet<Point> room = RoomOf(cc);
            foreach (Point p in FreeCellsAround(cc, room).Take(Rangers))
            {
                DXEntity u = ranger.CreateInstance();
                u.Cell = p;
                u.AddToScene();
                if (u is Human h && h.CanBeVeteran) h.IsVeteran = true;
                made.Add("#" + u.ID + " " + p + (u is Human v && v.IsVeteran ? " veteran" : ""));
            }
            List<string> walls = EntranceWallsFor(cc, room);
            Log.Info("StartKit: settlement " + s + " gets " + Gold + " gold, " + Stone + " stone (now " + (st?.Stone ?? 0) + "), " + made.Count + " rangers (" + string.Join(", ", made) + ") and "
                     + walls.Count + " stone walls at the entrance (" + string.Join(", ", walls) + ")");
        }

        /// <summary>
        /// Stone walls on the stronghold's entrance: every entrance cell (the room's cells next to a corridor, at most
        /// FixedMapGame.MaxEntranceCells wide each), so the way in is shut whatever its width; then further rows on the
        /// room's side of them (each row the room cells next to the one before, nearest the entrance's middle first) until
        /// at least <see cref="EntranceWalls"/> walls stand. A cell that is taken or blocked is skipped and the next one
        /// tried, so the count is reached. The walls stand finished, the settlement's own (its context). A fixed order:
        /// the same on every PC.
        /// </summary>
        private static List<string> EntranceWallsFor(CommandCenter cc, HashSet<Point> room)
        {
            var made = new List<string>();
            List<Point> doors = Founding.EntranceCellsOf(cc.Cell);
            if (doors.Count == 0) return made;
            DXEntityTemplate wall = EntityTemplates.Buildings.get_WallStone();
            bool Place(Point p)
            {
                if (!DXWorldGrid.ExistCell(p) || DXWorldGrid.EntitiesAtCell(p.X, p.Y, uint.MaxValue).Count > 0 || !DXWorldGrid.IsCellAvailable(p, (uint)ZXBlockMask.All)) return false;
                if (!(wall.CreateInstance() is Structure w)) return false;
                w.Cell = p;
                w.AddToScene();
                made.Add(p.X + "," + p.Y);
                return true;
            }
            foreach (Point p in doors.OrderBy(p => p.X).ThenBy(p => p.Y)) Place(p);
            // Integer centre (x2): no floating point in the order.
            int mx2 = doors.Sum(p => p.X) * 2 / doors.Count, my2 = doors.Sum(p => p.Y) * 2 / doors.Count;
            var seen = new HashSet<Point>(doors);
            List<Point> row = doors;
            for (int depth = 0; depth < 6 && made.Count < EntranceWalls && row.Count > 0; depth++)
            {
                var next = new HashSet<Point>();
                foreach (Point d in row)
                    foreach (Point q in new[] { new Point(d.X + 1, d.Y), new Point(d.X - 1, d.Y), new Point(d.X, d.Y + 1), new Point(d.X, d.Y - 1) })
                        if (room.Contains(q) && seen.Add(q)) next.Add(q);
                row = next.OrderBy(q => (2 * q.X - mx2) * (2 * q.X - mx2) + (2 * q.Y - my2) * (2 * q.Y - my2)).ThenBy(q => q.X).ThenBy(q => q.Y).ToList();
                foreach (Point q in row)
                {
                    if (made.Count >= EntranceWalls) break;
                    Place(q);
                }
            }
            return made;
        }

        /// <summary>The cells of the stronghold the Command Center stands in (empty when it is in none).</summary>
        private static HashSet<Point> RoomOf(CommandCenter cc)
        {
            int room = Founding.StrongholdAt(cc.Cell);
            return room < 0 ? new HashSet<Point>() : new HashSet<Point>(Founding.StrongholdCells(room));
        }

        /// <summary>Free walkable cells of the room around the Command Center, nearest rings first, one cell apart, in a
        /// fixed order. With no room known (no stronghold), any free cell.</summary>
        private static IEnumerable<Point> FreeCellsAround(DXEntity cc, HashSet<Point> room)
        {
            Rectangle a = cc.CellArea;
            var used = new HashSet<Point>();
            for (int r = 2; r <= 20; r++)
                for (int x = a.Left - r; x < a.Right + r; x++)
                    for (int y = a.Top - r; y < a.Bottom + r; y++)
                    {
                        if (x > a.Left - r && x < a.Right + r - 1 && y > a.Top - r && y < a.Bottom + r - 1) continue; // only the ring's edge
                        var p = new Point(x, y);
                        if (room.Count > 0 && !room.Contains(p)) continue;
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
