using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Entities;
using ZX.GameSystems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// A new map with several settlements: one Command Center (plus the game's start army of 4 Rangers and 1 Soldier)
    /// per extra settlement. ZXLevelGenerator.Create places one Command Center near the centre and keeps a map of free
    /// cells ("wAccesible"). Our hook is its first GetCellNearPoint call, where it puts the start army next to that
    /// Command Center: villages, resources and ruins are on the map by then, the zombies are not yet. There we place
    /// the extra Command Centers on free cells reachable from the first one (the generator already zeroed unreachable
    /// cells), mark them taken, and clear a circle around them the way the generator keeps weak zombies away from its
    /// own Command Center. Runs in level-load scope (seeded), so every player gets the same map.
    /// </summary>
    internal static class ExtraCommandCenters
    {
        private static bool _generating;
        private static int _settlements;
        private static int _seed;
        private static ZXMapThemeType _theme;
        private static ZXMapDrawer _drawer;
        private static int _nCells;
        private static bool _placed, _inside;
        private static int _playable; // the playable size (384 = a 512 grid with 75% playable; 0 = the whole grid)
        private static int P => _playable > 0 && _playable < _nCells ? _playable : _nCells;

        /// <summary>Inside the playable map (the screen rectangle: |dx|+|dy| from the middle within half the playable size).</summary>
        private static bool OnMap(int x, int y, int margin) => Math.Abs(x - _nCells / 2) + Math.Abs(y - _nCells / 2) <= P / 2 - margin;

        public static void Begin(int settlements, int seed, ZXMapThemeType theme, int playableCells = 0)
        {
            _playable = playableCells;
            _generating = settlements > 1;
            _settlements = settlements;
            _seed = seed;
            _theme = theme;
            _drawer = null;
        }

        public static void End()
        {
            _generating = false;
            _drawer = null;
        }

        /// <summary>A new ZXMapDrawer = a new attempt of the generator (it starts over with another seed when the map is bad).</summary>
        [HarmonyPatch(typeof(ZXMapDrawer), MethodType.Constructor, new[] { typeof(int) })]
        private static class DrawerPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXMapDrawer __instance, int nCells)
            {
                if (!_generating) return;
                _drawer = __instance;
                _nCells = nCells;
                _placed = false;
            }
        }

        [HarmonyPatch(typeof(DXNoyseLayer), nameof(DXNoyseLayer.GetCellNearPoint))]
        private static class FirstCellNearPointPatch
        {
            [HarmonyPrefix]
            private static void Prefix(DXNoyseLayer __instance, ref int cx, ref int cy)
            {
                if (!_generating || _placed || _inside || _drawer == null) return;
                _placed = true;
                _inside = true;
                try
                {
                    // This call places settlement 1's army: its point was taken before we moved the Command Center.
                    Point? army = Place(__instance);
                    if (army.HasValue) { cx = army.Value.X; cy = army.Value.Y; }
                }
                catch (Exception ex) { Log.Error("Settlements: placing the extra Command Centers failed", ex); }
                finally { _inside = false; }
            }
        }

        /// <summary>
        /// Start layout (user, 2026-12-01): one settlement keeps the game's Command Center in the middle; co-op spreads
        /// the settlements evenly around the middle of the map (settlement 1 moves away from it too); versus puts them in
        /// the corners (two players: opposite corners). Every start is the free spot near its target whose surroundings
        /// come closest to the game's own start (trees, grass, stone, iron, gold, oil), topped up where still short.
        /// Returns the moved first Command Center's army point, or null when it stayed.
        /// </summary>
        private static Point? Place(DXNoyseLayer free)
        {
            DXEntity first = _drawer.ExtraEntities.FirstOrDefault(e => e is CommandCenter);
            if (first == null)
            {
                Log.Error("Settlements: the generator's Command Center was not found; no extra settlements");
                return null;
            }
            int minDistance = 28;
            try { minDistance = ZXMapTheme.get_AllThemes()[_theme].MinDistanceForWeakInfected; } catch { }
            // Co-op: neighbours this far apart; versus: corners.
            float distance = P >= 512 ? 72f : P >= 384 ? 60f : 44f;
            try { int test = Config.Load(ModEntry.DataPath).TestStartDistance; if (test > 0) distance = test; } catch { }
            int[] want = Profile(first.Cell); // the game keeps its own start rich in trees and resources
            Log.Info("Settlements: the game's start " + first.Cell + ": " + Describe(want));

            List<Point> targets = Targets(distance, out float spacing);
            int margin = 24;
            Point gameStart = first.Cell;
            Point? armyPoint = null;
            for (int s = 1; s <= _settlements; s++)
            {
                DXEntity cc = s == 1 ? first : EntityTemplates.Buildings.get_CommandCenter().CreateInstance();
                Size size = cc.CellSize;
                if (s == 1) free.SetRectangle(first.CellArea, 1.0); // the game's spot is free again while we look
                Point target = targets[s - 1];
                Point? spot = null;
                double bestScore = double.MinValue;
                float searchRadius = Math.Max(16f, spacing * 0.3f);
                for (int r = 0; r <= searchRadius; r += 4)
                {
                    int steps = r == 0 ? 1 : Math.Max(8, (int)(2 * Math.PI * r / 6));
                    for (int i = 0; i < steps; i++)
                    {
                        double a = 2 * Math.PI * i / steps;
                        int tx = target.X + (int)Math.Round(Math.Cos(a) * r), ty = target.Y + (int)Math.Round(Math.Sin(a) * r);
                        if (tx < 2 || ty < 2 || tx > _nCells - 2 || ty > _nCells - 2 || !OnMap(tx, ty, margin)) continue;
                        Rectangle? area = free.GetAreaNearPoint(tx, ty, size.Width + 4, size.Height + 4, 1.0);
                        if (!area.HasValue) continue;
                        Point centre = new Point(area.Value.X + area.Value.Width / 2, area.Value.Y + area.Value.Height / 2);
                        if (Settlements.StartCells.Take(s - 1).Any(c => Distance(c, centre) < spacing * 0.6f)) continue;
                        // Close to the target, and surroundings like the game's own start.
                        double score = Score(Profile(centre), want) - Distance(centre, target) * 0.08; // the place matters most: the top-up adds what is short
                        if (score > bestScore) { bestScore = score; spot = centre; }
                    }
                }
                if (spot == null)
                {
                    if (s == 1) { free.SetRectangle(first.CellArea, 0.0); Settlements.SetStart(1, first.Cell); Log.Error("Settlements: settlement 1 stays at the game's start"); continue; }
                    Log.Error("Settlements: no room for settlement " + s + "'s Command Center on this map");
                    continue;
                }
                cc.Cell = spot.Value;
                if (s > 1) _drawer.ExtraEntities.Add(cc);
                free.SetRectangle(cc.CellArea, 0.0);
                Settlements.SetStart(s, cc.Cell);
                // The game puts settlement 1's own army next to its Command Center itself (right after this hook).
                if (s == 1) armyPoint = new Point(cc.CellArea.Right, cc.CellArea.Bottom);
                else StartArmy(free, cc);
                int[] before = Profile(cc.Cell);
                int boost = 100; // test: TestStartResourcesPercent asks the top-up for more than the game's start has
                try { boost = Math.Max(100, Config.Load(ModEntry.DataPath).TestStartResourcesPercent); } catch { }
                TopUp(free, cc.Cell, before, want.Select(v => v * boost / 100).ToArray());
                // Settlement 1: the game clears its own (moved) Command Center's surroundings itself, and places its army
                // after this hook on the nearest free cell: a cleared circle here sent that army ~28 cells away.
                if (s > 1) ClearCircle(free, cc.Cell, minDistance);
                Log.Info("Settlements: settlement " + s + "'s Command Center at " + cc.Cell + " (target " + target + ", game's start " + gameStart
                         + ", map " + _nCells + "): " + Describe(before) + " -> " + Describe(Profile(cc.Cell)));
            }
            return armyPoint;
        }

        /// <summary>Where each settlement should start: versus in the corners, co-op on a circle around the middle.</summary>
        private static List<Point> Targets(float distance, out float spacing)
        {
            List<Point> result = TargetsFor(_settlements, P, Settlements.Versus, _seed, distance, out spacing);
            int shift = (_nCells - P) / 2; // the playable part is the middle of the grid
            for (int i = 0; i < result.Count; i++) result[i] = new Point(result[i].X + shift, result[i].Y + shift);
            Log.Info("Settlements: start targets (" + (Settlements.Versus ? "versus, corners" : "co-op, around the middle") + "): " + string.Join(" ", result.Take(_settlements)));
            return result;
        }

        /// <summary>The start targets of n settlements on an N-cell map (also the lobby's map preview).</summary>
        internal static List<Point> TargetsFor(int n, int N, bool versus, int seed, float distance, out float spacing)
        {
            var result = new List<Point>();
            int _seed = seed;
            if (n <= 1) { spacing = N; result.Add(new Point(N / 2, N / 2)); return result; }
            if (versus)
            {
                // The map is isometric: the corners on screen (and on the minimap) are the middles of the cell
                // square's sides. Settlement 1 and 2 get opposite corners, 3 and 4 the other two.
                int d = (int)(N * 0.33f), h = N / 2;
                var ring = new[] { new Point(h, h - d), new Point(h + d, h), new Point(h, h + d), new Point(h - d, h) };
                int k = (int)((uint)_seed % 4u);
                foreach (int step in new[] { 0, 2, 1, 3 }) result.Add(ring[(k + step) % 4]);
                spacing = (float)(d * Math.Sqrt(2));
                if (n > 4)
                {
                    // 5 to 8 settlements (2026-12-12): the middles of the screen's edges, between the corners, as far from
                    // the middle (the cell square's corners pulled in to the same circle); opposite ones first.
                    int e = (int)Math.Round(d / Math.Sqrt(2));
                    var edges = new[] { new Point(h + e, h - e), new Point(h + e, h + e), new Point(h - e, h + e), new Point(h - e, h - e) };
                    foreach (int step in new[] { 0, 2, 1, 3 }) result.Add(edges[(k + step) % 4]);
                    spacing = (float)(2 * d * Math.Sin(Math.PI / 8));
                }
            }
            else
            {
                // Neighbours 'distance' apart on a circle around the middle.
                double radius = distance / (2 * Math.Sin(Math.PI / n));
                radius = Math.Min(radius, N / 2 - 40);
                double baseAngle = (uint)_seed % 360u;
                for (int s = 0; s < n; s++)
                {
                    double a = (baseAngle + s * 360.0 / n) * Math.PI / 180.0;
                    result.Add(new Point(N / 2 + (int)Math.Round(Math.Cos(a) * radius), N / 2 + (int)Math.Round(Math.Sin(a) * radius)));
                }
                spacing = (float)(2 * radius * Math.Sin(Math.PI / n));
            }
            while (result.Count < n) result.Add(new Point(N / 2, N / 2));
            return result;
        }
        // ---------------- equal start ----------------

        // Resources and how far from the Command Center they count (cells): trees, grass, stone, iron, gold, oil.
        private static readonly string[] Names = { "trees", "grass", "stone", "iron", "gold", "oil" };
        private static readonly int[] Radius = { 12, 15, 22, 50, 50, 40 };
        private static readonly int[] InnerRadius = { 4, 4, 8, 14, 14, 10 }; // top-ups don't go nearer than this

        private static int[] Profile(Point c)
        {
            var n = new int[6];
            DXGridLayerEnum<ZXMapLayerObjectType> objects = _drawer.LayerObjects;
            DXGridLayerEnum<ZXMapLayerTerrainType> terrain = _drawer.LayerTerrain;
            int r = Radius.Max();
            for (int x = Math.Max(0, c.X - r); x < Math.Min(_nCells, c.X + r + 1); x++)
                for (int y = Math.Max(0, c.Y - r); y < Math.Min(_nCells, c.Y + r + 1); y++)
                {
                    int d2 = (x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y);
                    ZXMapLayerObjectType o = objects[x, y];
                    if (o == ZXMapLayerObjectType.Tree && d2 <= Radius[0] * Radius[0]) n[0]++;
                    else if (o == ZXMapLayerObjectType.MineralStone && d2 <= Radius[2] * Radius[2]) n[2]++;
                    else if (o == ZXMapLayerObjectType.MineralIron && d2 <= Radius[3] * Radius[3]) n[3]++;
                    else if (o == ZXMapLayerObjectType.MineralGold && d2 <= Radius[4] * Radius[4]) n[4]++;
                    if (terrain[x, y] == ZXMapLayerTerrainType.Grass && o == ZXMapLayerObjectType.None && d2 <= Radius[1] * Radius[1]) n[1]++;
                }
            foreach (DXEntity e in _drawer.ExtraEntities)
                if (e is OilSource && Distance(e.Cell, c) <= Radius[5]) n[5]++;
            return n;
        }

        private static double Score(int[] have, int[] want)
        {
            double score = 0;
            for (int k = 0; k < have.Length; k++) score += want[k] <= 0 ? 1 : Math.Min(1.0, have[k] / (double)want[k]);
            return score;
        }

        private static string Describe(int[] n) => string.Join(" ", Names.Select((name, k) => name + " " + n[k]));

        /// <summary>
        /// Adds what is still missing (below 80% of settlement 1's) on free cells in the same distance band, in a fixed
        /// order (rings outwards, the same on every PC): mineral and tree patches, grass, or an oil source.
        /// </summary>
        private static void TopUp(DXNoyseLayer free, Point c, int[] have, int[] want)
        {
            for (int k = 0; k < 6; k++)
            {
                int missing = want[k] - have[k];
                if (missing <= 0 || have[k] >= want[k] * 0.8) continue;
                if (k == 5) { for (int i = 0; i < missing; i++) AddOil(free, c); continue; }
                int added = 0;
                foreach (Point p in Ring(c, InnerRadius[k], Radius[k]))
                {
                    if (added >= missing) break;
                    // A compact patch: start where a 3x3 block is free, fill it.
                    if (!BlockFree(free, p, 3)) continue;
                    for (int dx = 0; dx < 3 && added < missing; dx++)
                        for (int dy = 0; dy < 3 && added < missing; dy++)
                        {
                            int x = p.X + dx, y = p.Y + dy;
                            if (k == 1) _drawer.LayerTerrain[x, y] = ZXMapLayerTerrainType.Grass;
                            else
                            {
                                _drawer.LayerObjects[x, y] = k == 0 ? ZXMapLayerObjectType.Tree : k == 2 ? ZXMapLayerObjectType.MineralStone
                                    : k == 3 ? ZXMapLayerObjectType.MineralIron : ZXMapLayerObjectType.MineralGold;
                                free[x, y] = 0.0;
                            }
                            added++;
                        }
                }
                if (added > 0) Log.Info("Settlements:   added " + added + " " + Names[k] + " cells near " + c);
            }
        }

        private static void AddOil(DXNoyseLayer free, Point c)
        {
            foreach (Point p in Ring(c, InnerRadius[5], Radius[5]))
            {
                if (!BlockFree(free, p, 4)) continue; // a 2x2 source with a free border
                var area = new Rectangle(p.X + 1, p.Y + 1, 2, 2);
                DXEntity oil = EntityTemplates.Geology.get_OilSource().CreateInstance();
                oil.CellArea = area;
                _drawer.ExtraEntities.Add(oil);
                free.SetRectangle(area, 0.0);
                Log.Info("Settlements:   added an oil source at " + area.Location);
                return;
            }
        }

        private static bool BlockFree(DXNoyseLayer free, Point p, int size)
        {
            if (p.X < 2 || p.Y < 2 || p.X + size >= _nCells - 2 || p.Y + size >= _nCells - 2) return false;
            for (int x = p.X; x < p.X + size; x++)
                for (int y = p.Y; y < p.Y + size; y++)
                {
                    if (free[x, y] < 1.0 || _drawer.LayerObjects[x, y] != ZXMapLayerObjectType.None) return false;
                    ZXMapLayerTerrainType t = _drawer.LayerTerrain[x, y];
                    if (t != ZXMapLayerTerrainType.Earth && t != ZXMapLayerTerrainType.Grass) return false;
                }
            return true;
        }

        /// <summary>Cells from radius <paramref name="from"/> outwards to <paramref name="to"/>, ring by ring, each ring in angle order.</summary>
        private static IEnumerable<Point> Ring(Point c, int from, int to)
        {
            for (int r = from; r <= to; r += 2)
            {
                int steps = Math.Max(8, (int)(2 * Math.PI * r / 3));
                for (int i = 0; i < steps; i++)
                {
                    double a = 2 * Math.PI * i / steps;
                    yield return new Point(c.X + (int)Math.Round(Math.Cos(a) * r), c.Y + (int)Math.Round(Math.Sin(a) * r));
                }
            }
        }

        /// <summary>The generator's start army for its Command Center: 4 Rangers and 1 Soldier at its bottom right.</summary>
        private static void StartArmy(DXNoyseLayer free, DXEntity cc)
        {
            for (int i = 0; i < 5; i++)
            {
                DXEntity unit = (i < 4 ? EntityTemplates.Units.get_Ranger() : EntityTemplates.Units.get_SoldierRegular()).CreateInstance();
                Point? cell = free.GetCellNearPoint(cc.CellArea.Right, cc.CellArea.Bottom, 1.0);
                if (!cell.HasValue) continue;
                unit.Cell = cell.Value;
                free[unit.CellX, unit.CellY] = 0.0;
                _drawer.ExtraEntities.Add(unit);
            }
        }

        /// <summary>No weak zombies near a start: the generator multiplies its zombie map with the free-cell map.</summary>
        private static void ClearCircle(DXNoyseLayer free, Point centre, int radius)
        {
            for (int x = Math.Max(0, centre.X - radius); x < Math.Min(_nCells, centre.X + radius + 1); x++)
                for (int y = Math.Max(0, centre.Y - radius); y < Math.Min(_nCells, centre.Y + radius + 1); y++)
                    if ((x - centre.X) * (x - centre.X) + (y - centre.Y) * (y - centre.Y) <= radius * radius) free[x, y] = 0.0;
        }

        /// <summary>
        /// The generator keeps doom villages, giants and mutants away from its own Command Center only (villages: placed
        /// before we move it; giants at least 70 cells, mutants 64). With the starts moved to the corners or around the
        /// middle, one can land right next to a start. Before the generator turns its entity list into the level (its
        /// CreateDefaultUnitGenerators call comes right after the last giant and mutant) we take out those near any start,
        /// with the game's own distances. Level-load scope: the same on every PC.
        /// </summary>
        [HarmonyPatch(typeof(ZXLevelGenerator), nameof(ZXLevelGenerator.CreateDefaultUnitGenerators))]
        private static class KeepStartsClearPatch
        {
            internal const int DoomDistance = 36, GiantDistance = 70, MutantDistance = 64;

            [HarmonyPrefix]
            private static void Prefix(DXLevel level)
            {
                // The level's own drawer: the theme's decoration makes other (temporary) drawers after ours.
                ZXMapDrawer drawer = (level?.Extension as ZXLevelExtension)?.MapDrawer;
                if (!_generating || drawer == null) return;
                ZXMapDrawer ours = _drawer;
                _drawer = drawer;
                try
                {
                    List<Point> starts = Settlements.StartCells.Take(_settlements).Where(c => c != Point.Empty).ToList();
                    if (starts.Count == 0) return;
                    Log.Info("Settlements: generator entities: " + string.Join(", ", _drawer.ExtraEntities.GroupBy(e => e.GetType().Name).Select(g => g.Key + " " + g.Count())));
                    int doom = 0;
                    _drawer.ExtraEntities.RemoveAll(e =>
                    {
                        if (e is DoomBuilding && starts.Any(c => Math.Max(Math.Abs(c.X - e.CellX), Math.Abs(c.Y - e.CellY)) < DoomDistance)) { doom++; return true; }
                        return false;
                    });
                    DowngradeNearStarts(starts);
                    // Giants and mutants (user, 2026-12-01): spread evenly over the players. The game placed its count
                    // (from the difficulty) around settlement 1's start only; every settlement now gets that many, in
                    // its own part of the map (nearer its own start than any other), at the game's distance from every start.
                    int giants = _drawer.ExtraEntities.RemoveAll(e => e is ZombieGiant);
                    int mutants = _drawer.ExtraEntities.RemoveAll(e => e is ZombieMutant);
                    int placedGiants = 0, placedMutants = 0;
                    for (int s = 1; s <= starts.Count; s++)
                    {
                        var rand = new Random(unchecked(_seed * 31 + s)); // the same on every PC
                        placedGiants += PlaceRoamers(starts, s - 1, giants, GiantDistance, 40, rand, () => EntityTemplates.Zombies.get_ZombieGiant().CreateInstance(), 54);
                        placedMutants += PlaceRoamers(starts, s - 1, mutants, MutantDistance, 10, rand, () => EntityTemplates.Zombies.get_ZombieMutant().CreateInstance(), 50);
                    }
                    Log.Info("Settlements: giants and mutants per settlement: " + giants + " and " + mutants + " (the game's count for this difficulty); placed "
                             + placedGiants + " giant(s), " + placedMutants + " mutant(s) for " + starts.Count + " settlements");
                    string Nearest(Func<DXEntity, bool> kind) => string.Join("/", starts.Select(c =>
                    {
                        var d = _drawer.ExtraEntities.Where(kind).Select(e => Distance(c, e.Cell)).DefaultIfEmpty(-1).Min();
                        return d < 0 ? "-" : ((int)d).ToString();
                    }));
                    Log.Info("Settlements: kept the starts clear: removed " + doom + " doom building(s) near a start;"
                             + " nearest left per start: doom " + Nearest(e => e is DoomBuilding) + ", giant " + Nearest(e => e is ZombieGiant) + ", mutant " + Nearest(e => e is ZombieMutant));
                }
                catch (Exception ex) { Log.Error("Settlements: clearing the starts failed", ex); }
                finally { _drawer = ours; }
            }
        }

        /// <summary>
        /// The game picks each cell's infected kind by its distance from ITS start only (settlement 1): medium ones from
        /// 44 cells, strong from 62, powerful from 75 (theme values). Near another start that left tough kinds right next
        /// to the base (user, 2026-12-01: "business men" at once, few normal ones). Here every cell gets at most what the
        /// game allows at its distance from the NEAREST start, stepping down the way the game's own roll falls through
        /// (powerful -> strong -> medium -> weak); none within the weak-free distance. Level-load scope: the same everywhere.
        /// </summary>
        private static void DowngradeNearStarts(List<Point> starts)
        {
            ZXMapTheme theme;
            try { theme = ZXMapTheme.get_AllThemes()[_theme]; } catch { return; }
            int dW = theme.MinDistanceForWeakInfected, dM = theme.MinDistanceForMediumInfected,
                dS = theme.MinDistanceForStrongInfected, dP = theme.MinDistanceForPowerfulInfected;
            DXGridLayerEnum<ZXMapLayerZombies> layer = _drawer.LayerZombies;
            int down = 0, removed = 0;
            for (int x = 0; x < _nCells; x++)
                for (int y = 0; y < _nCells; y++)
                {
                    ZXMapLayerZombies z = layer[x, y];
                    if (z == ZXMapLayerZombies.None) continue;
                    long best = long.MaxValue;
                    foreach (Point c in starts) { long dx = x - c.X, dy = y - c.Y; best = Math.Min(best, dx * dx + dy * dy); }
                    double d = Math.Sqrt(best);
                    ZXMapLayerZombies was = z;
                    if (d < dW) z = ZXMapLayerZombies.None;
                    else
                    {
                        if (z == ZXMapLayerZombies.Powerful1 && d < dP) z = ZXMapLayerZombies.Strong2;
                        if (z == ZXMapLayerZombies.Powerful2 && d < dP) z = ZXMapLayerZombies.Strong3;
                        if (z >= ZXMapLayerZombies.Strong1 && z <= ZXMapLayerZombies.Strong3 && d < dS) z = z - (ZXMapLayerZombies.Strong1 - ZXMapLayerZombies.Medium1);
                        if (z >= ZXMapLayerZombies.Medium1 && z <= ZXMapLayerZombies.Medium3 && d < dM) z = z - (ZXMapLayerZombies.Medium1 - ZXMapLayerZombies.Weak1);
                    }
                    if (z == was) continue;
                    layer[x, y] = z;
                    if (z == ZXMapLayerZombies.None) removed++; else down++;
                }
            Log.Info("Settlements: infected near the starts: " + down + " cell(s) made weaker, " + removed + " cleared (theme distances " + dW + "/" + dM + "/" + dS + "/" + dP + " from the nearest start)");
        }

        /// <summary>
        /// Puts <paramref name="count"/> new zombies of one kind in settlement <paramref name="own"/>'s part of the map: on open
        /// ground, nearer its own start than any other, at least <paramref name="minDistance"/> from every start (the game's
        /// rule for its own start) and <paramref name="spacing"/> apart (also the game's). Like the game: roaming, on the minimap.
        /// </summary>
        private static int PlaceRoamers(List<Point> starts, int own, int count, int minDistance, int spacing, Random rand, Func<DXEntity> create, int roamCells)
        {
            var placed = new List<Point>(_drawer.ExtraEntities.Where(e => e is ZombieGiant || e is ZombieMutant).Select(e => e.Cell));
            int done = 0;
            for (int n = 0; n < count; n++)
            {
                for (int attempt = 0; attempt < 20000; attempt++)
                {
                    var cell = new Point(rand.Next(10, _nCells - 10), rand.Next(10, _nCells - 10));
                    ZXMapLayerTerrainType t = _drawer.LayerTerrain[cell.X, cell.Y];
                    if ((t != ZXMapLayerTerrainType.Earth && t != ZXMapLayerTerrainType.Grass) || _drawer.LayerObjects[cell.X, cell.Y] != ZXMapLayerObjectType.None || !OnMap(cell.X, cell.Y, 12)) continue;
                    float mine = Distance(cell, starts[own]);
                    if (mine < minDistance || starts.Where((c, i) => i != own).Any(c => Distance(cell, c) < Math.Max(minDistance, mine))) continue;
                    if (placed.Any(p => Distance(p, cell) < spacing)) continue;
                    if (!(create() is Zombie z)) break;
                    z.Cell = cell;
                    z.CellsAwayCommandCenterWhenRoaming = roamCells;
                    z.AddComponent<ZX.Components.CMiniMapInfo>().get_Configuration().InfoType = ZX.Components.CMiniMapInfo.TComponentConfiguration.ZXTypeOfMiniMapInfo.Auto;
                    _drawer.ExtraEntities.Add(z);
                    placed.Add(cell);
                    done++;
                    break;
                }
            }
            return done;
        }

        private static float Distance(Point a, Point b) => (float)Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    }
}
