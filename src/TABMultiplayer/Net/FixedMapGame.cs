using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DXVision;
using TABMultiplayer.Determinism;
using ZX;
using ZX.Entities;
using ZX.GameSystems;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// They Hunger's one fixed map (user, 2026-12-10: "the map loads by itself when the host starts the room, no
    /// settings"). The map is the editor's TheyHunger.TABLevel (src\TheyHunger.EditorTools, layout command), embedded in
    /// the DLL: the auto-update installs only the DLL, and every player of a lobby has the same build (S.HELLO), so the
    /// same map. The host sends a seed and a name in S.START ("MAP:seed,name"); every player loads the map the way the
    /// game's own Custom Levels button does (ZXSystem_StartScreen._BCustomLevels_Activated), deterministically like
    /// NewMapGame: multiplayer mode first, the seeded generators reset, the whole set-up in level-load scope.
    ///
    /// No settlement has a Command Center at the start: each gets one start unit near the middle (the zombie base), which
    /// the player walks to a stronghold (a grass area) to found the Command Center there (Settlements.Founding).
    /// </summary>
    internal static class FixedMapGame
    {
        public const string Prefix = "MAP:";
        private const string Resource = "TheyHunger.Maps.TheyHunger.TABLevel";
        private const string FileName = "TheyHunger.TABLevel";
        public const string Title = "They Hunger";

        public sealed class Settings
        {
            public int Seed;
            public string Name = "";

            /// <summary>seed,name</summary>
            public string Serialize() => Seed.ToString(CultureInfo.InvariantCulture) + "," + (Name ?? "").Replace(",", " ");

            public static Settings Parse(string s)
            {
                string[] f = (s ?? "").Split(new[] { ',' }, 2);
                return new Settings
                {
                    Seed = f.Length > 0 && int.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed) ? seed : 1,
                    Name = f.Length > 1 ? f[1] : Title,
                };
            }
        }

        /// <summary>Host, at the start: a fresh seed and a name the host can find back in the save list.</summary>
        public static Settings ForStart() => new Settings
        {
            Seed = new Random().Next(1, int.MaxValue),
            Name = Title + " " + DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture),
        };

        /// <summary>The lobby's line about the map.</summary>
        public static string Describe() => "512 x 512, 좀비 기지를 둘러싼 명당들";

        private static string _hash;

        /// <summary>The embedded map's first 12 hex digits of SHA256 (logs: every PC should show the same).</summary>
        public static string Hash
        {
            get
            {
                if (_hash != null) return _hash;
                byte[] data = MapBytes();
                using (var sha = SHA256.Create()) _hash = data == null ? "none" : BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").Substring(0, 12);
                return _hash;
            }
        }

        private static byte[] MapBytes()
        {
            using (Stream s = typeof(FixedMapGame).Assembly.GetManifestResourceStream(Resource))
            {
                if (s == null) return null;
                var m = new MemoryStream();
                s.CopyTo(m);
                return m.ToArray();
            }
        }

        /// <summary>The embedded map as a file (the game loads levels from files): Maps\TheyHunger.TABLevel in the mod's data folder.</summary>
        private static string MapFile()
        {
            byte[] data = MapBytes() ?? throw new InvalidOperationException("the map is not in this build of the mod (" + Resource + ")");
            string folder = Path.Combine(ModEntry.DataPath, "Maps");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, FileName);
            if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(data)) File.WriteAllBytes(path, data);
            return path;
        }

        /// <summary>Main thread: load the map (everyone, with the same settings).</summary>
        public static void Start(Settings s)
        {
            Log.Info("FixedMapGame: loading '" + s.Name + "' (map " + Hash + "), seed " + s.Seed);
            ZXGame game = ZXGame.get_Current();
            // Like NewMapGame: old saves of the same name go, only ever in the multiplayer folder.
            string folder = ZXGame.get_SaveGameFolder();
            if (CampaignGuard.IsPlayersSaves(folder)) Log.Info("FixedMapGame: not deleting old saves named '" + s.Name + "': the save folder is the player's own " + folder);
            else game.DeleteSaveGames(s.Name);
            string path = MapFile();
            game.ChangeScene(20, () =>
            {
                // Seeded from here on: multiplayer mode, generators reset from the seed, level-load scope (see NewMapGame).
                ZXGame.set_PlayerMode(ZXGame.ZXPlayerModeType.Multiplayer);
                DXPool.Enabled = false;
                LoadLeftovers.Reset();
                ZXDefaultParams.ResetAllToDefaultValues();
                Settlements.HungerRules.FromSession(); // before the waves are made (ZombieBase.Setup): the host's final day
                SimRandom.Reset(true, seed: s.Seed);
                DXLevel level;
                SimRandom.EnterLevelLoad();
                try
                {
                    var custom = ZXFile<ZXModFile>.LoadFromFile(path) as ZXModFileCustomLevel
                                 ?? throw new InvalidOperationException(path + " is not a custom level");
                    level = custom.Level;
                    level.Random = new DXRandom(s.Seed);
                    level.Name = s.Name;
                    var extension = (ZXLevelExtension)level.Extension;
                    ZXGameState.set_Current(new ZXGameState(s.Name));
                    ZXGameState.get_Current().GameMode = ZXGameModeType.CustomLevel;
                    ZXGameState.get_Current().SurvivalModeParams = new ZXRandomLevelParams(s.Seed, level.NCells, extension.MapDrawer.ThemeType);
                    ZXLevelState.set_Current(new ZXLevelState());
                    ZXLevelState.get_Current().WriteCurrentGameState();
                    game.CurrentGameSystem = DXSystem.Load<ZXSystem_GameLevel>(false);
                    RemoveWater(level, extension.MapDrawer);
                    RemoveGold(level, extension.MapDrawer);
                    NarrowEntrances(level, extension.MapDrawer);
                    PlaceOil(level, extension.MapDrawer);
                    Settlements.ZombieBase.Setup(level, extension, s.Seed);
                    PlaceStarts(level, extension.MapDrawer, Math.Max(1, Settlements.Settlements.Count));
                }
                finally
                {
                    SimRandom.ExitLevelLoad();
                }
                (game.CurrentGameSystem as ZXSystem_GameLevel).LoadLevel(level);
            }, () =>
            {
                try { game.CurrentGameSystem.ShowScene(); }
                catch (Exception ex) { Log.Error("FixedMapGame: ShowScene failed", ex); throw; }
            }, LoadingMessages(game), showLoadingScreen: true);
        }

        // ---------------- stronghold entrances ----------------

        /// <summary>The widest a stronghold's entrance may be, in cells (user, 2026-12-10).</summary>
        public const int MaxEntranceCells = 5;

        /// <summary>Walkable ground outside the strongholds: corridor earth, no object (wall, tree, ...), on the map.</summary>
        private static bool OpenGround(DXLevel level, ZXMapDrawer drawer, int x, int y) =>
            x >= 0 && y >= 0 && x < level.NCells && y < level.NCells && level.IsCellInPlayableArea(x, y)
            && drawer.LayerTerrain[x, y] != ZXMapLayerTerrainType.Grass && drawer.LayerTerrain[x, y] != ZXMapLayerTerrainType.Water
            && drawer.LayerObjects[x, y] == ZXMapLayerObjectType.None;

        /// <summary>
        /// The corridors: open ground 4-connected to the middle of the map (the zombie base). The single earth cells
        /// shut in between a room's grass and its rock wall (where a slanting wall meets the room in steps) are not part
        /// of it: nothing comes in through them.
        /// </summary>
        internal static bool[,] Corridors(DXLevel level, ZXMapDrawer drawer)
        {
            int n = level.NCells;
            var outside = new bool[n, n];
            Point? seed = null;
            for (int r = 0; r < n / 2 && seed == null; r++)
                for (int x = n / 2 - r; x <= n / 2 + r && seed == null; x++)
                    for (int y = n / 2 - r; y <= n / 2 + r && seed == null; y++)
                        if (OpenGround(level, drawer, x, y)) seed = new Point(x, y);
            if (seed == null) return outside;
            var queue = new Queue<Point>();
            outside[seed.Value.X, seed.Value.Y] = true;
            queue.Enqueue(seed.Value);
            while (queue.Count > 0)
            {
                Point p = queue.Dequeue();
                foreach (var q in new[] { new Point(p.X + 1, p.Y), new Point(p.X - 1, p.Y), new Point(p.X, p.Y + 1), new Point(p.X, p.Y - 1) })
                {
                    if (q.X < 0 || q.Y < 0 || q.X >= n || q.Y >= n || outside[q.X, q.Y] || !OpenGround(level, drawer, q.X, q.Y)) continue;
                    outside[q.X, q.Y] = true;
                    queue.Enqueue(q);
                }
            }
            return outside;
        }

        /// <summary>A stronghold's entrance cells: its free cells next to a corridor (in the room's cell order).</summary>
        internal static List<Point> EntranceCells(ZXMapDrawer drawer, bool[,] corridors, List<Point> room)
        {
            int n = corridors.GetLength(0);
            bool C(int x, int y) => x >= 0 && y >= 0 && x < n && y < n && corridors[x, y];
            return room.Where(p => drawer.LayerObjects[p.X, p.Y] == ZXMapLayerObjectType.None
                                   && (C(p.X + 1, p.Y) || C(p.X - 1, p.Y) || C(p.X, p.Y + 1) || C(p.X, p.Y - 1))).ToList();
        }

        /// <summary>Entrances: 8-connected groups of entrance cells, in a fixed order.</summary>
        internal static List<List<Point>> Entrances(List<Point> cells)
        {
            var left = new HashSet<Point>(cells);
            var groups = new List<List<Point>>();
            foreach (Point start in cells)
            {
                if (!left.Remove(start)) continue;
                var group = new List<Point>();
                var queue = new Queue<Point>();
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    Point p = queue.Dequeue();
                    group.Add(p);
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            var q = new Point(p.X + dx, p.Y + dy);
                            if (left.Remove(q)) queue.Enqueue(q);
                        }
                }
                groups.Add(group);
            }
            return groups;
        }

        /// <summary>
        /// No gold ore on a They Hunger map (user, 2026-12-10: gold comes from houses such as tents anyway). The gold cells
        /// become plain ground. Level-load scope: the same on every PC.
        /// </summary>
        private static void RemoveGold(DXLevel level, ZXMapDrawer drawer)
        {
            int n = level.NCells, cells = 0;
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                    if (drawer.LayerObjects[x, y] == ZXMapLayerObjectType.MineralGold)
                    {
                        drawer.LayerObjects[x, y] = ZXMapLayerObjectType.None;
                        cells++;
                    }
            int entities = level.Entities.RemoveAll(e => e.Template != null && e.Template.ID == EntityTemplates.Geology.get_MineralGoldA().ID);
            Log.Info("FixedMapGame: gold ore removed (" + cells + " cells, " + entities + " entities)");
        }

        /// <summary>
        /// <see cref="OilPerStronghold"/> oil sources (2 x 2, each for an oil platform) in every stronghold (user, 2026-12-10:
        /// one; 2026-12-11 evening: one more), never near an entrance: where one fits with a free ring of one cell (grass, no
        /// tree, ore or rock) at about 60% of the stronghold's longest walk from its entrances, at least half of it, and a
        /// few cells from the stronghold's other oil. That keeps the farthest corner free for the Command Center
        /// (Founding.Spot). A stronghold's oil sources of the map count. Level-load scope, fixed order.
        /// </summary>
        public const int OilPerStronghold = 2;
        /// <summary>Free cells between two oil sources of a stronghold (each platform has room around it).</summary>
        private const int OilGap = 3;

        /// <summary>Free cells between two areas (Chebyshev; 0 when they touch or overlap).</summary>
        private static int Gap(Rectangle a, Rectangle b) =>
            Math.Max(0, Math.Max(Math.Max(a.Left - b.Right, b.Left - a.Right), Math.Max(a.Top - b.Bottom, b.Top - a.Bottom)));

        private static void PlaceOil(DXLevel level, ZXMapDrawer drawer)
        {
            List<List<Point>> rooms = Strongholds(level, drawer);
            bool[,] corridors = Corridors(level, drawer);
            var taken = level.Entities.Where(e => e.CellArea.Width > 0 && e.CellArea.Height > 0).Select(e => e.CellArea).ToList();
            var oil = level.Entities.OfType<OilSource>().Select(e => e.CellArea).ToList();
            int placed = 0, kept = 0, none = 0;
            var log = new List<string>();
            foreach (List<Point> cells in rooms)
            {
                if (cells.Count < Settlements.Founding.MinStrongholdCells) continue;
                var inRoom = new HashSet<Point>(cells);
                int have = oil.Count(o => inRoom.Contains(o.Location));
                kept += have;
                if (have >= OilPerStronghold) continue;
                var steps = new Dictionary<Point, int>();
                var queue = new Queue<Point>();
                foreach (Point e in EntranceCells(drawer, corridors, cells)) { steps[e] = 0; queue.Enqueue(e); }
                while (queue.Count > 0)
                {
                    Point p = queue.Dequeue();
                    int d = steps[p] + 1;
                    foreach (var q in new[] { new Point(p.X + 1, p.Y), new Point(p.X - 1, p.Y), new Point(p.X, p.Y + 1), new Point(p.X, p.Y - 1) })
                        if (inRoom.Contains(q) && !steps.ContainsKey(q)) { steps[q] = d; queue.Enqueue(q); }
                }
                int longest = steps.Count == 0 ? 0 : steps.Values.Max();
                int target = longest * 6 / 10, least = longest / 2;
                for (; have < OilPerStronghold; have++)
                {
                    Rectangle? best = null;
                    int bestScore = -1, bestOff = int.MaxValue;
                    foreach (Point p in cells)
                    {
                        var area = new Rectangle(p.X, p.Y, 2, 2);
                        Rectangle ring = area;
                        ring.Inflate(1, 1);
                        bool fits = true;
                        for (int x = ring.Left; x < ring.Right && fits; x++)
                            for (int y = ring.Top; y < ring.Bottom && fits; y++)
                                fits = inRoom.Contains(new Point(x, y)) && drawer.LayerObjects[x, y] == ZXMapLayerObjectType.None;
                        if (!fits || taken.Any(t => t.IntersectsWith(ring))) continue;
                        if (oil.Any(o => inRoom.Contains(o.Location) && Gap(o, area) < OilGap)) continue;
                        int score = int.MaxValue;
                        for (int x = area.Left; x < area.Right; x++)
                            for (int y = area.Top; y < area.Bottom; y++)
                                score = Math.Min(score, steps.TryGetValue(new Point(x, y), out int s) ? s : 0);
                        if (score < least) continue;
                        int off = Math.Abs(score - target);
                        if (off < bestOff) { best = area; bestOff = off; bestScore = score; }
                    }
                    if (!best.HasValue) { none++; break; }
                    level.CreateEntity(EntityTemplates.Geology.get_OilSource(), best.Value);
                    taken.Add(best.Value);
                    oil.Add(best.Value);
                    placed++;
                    log.Add(best.Value.Location + " " + bestScore + "/" + longest);
                }
            }
            if (_picture.HasValue)
            {
                WriteMapImage(level, drawer, _picture.Value.Key, _picture.Value.Value, level.Entities.OfType<OilSource>().Select(e => e.CellArea).ToList());
                _picture = null;
            }
            Log.Info("FixedMapGame: oil sources (" + OilPerStronghold + " a stronghold): " + placed + " placed, " + kept + " kept, " + none + " without room ("
                     + string.Join(", ", log) + " steps from the entrances)");
        }

        /// <summary>
        /// No water on a They Hunger map (user, 2026-12-10: water is only there for fishing, and food has other sources).
        /// A pond inside a stronghold becomes grass, a pond in a corridor earth. Where a pond touches both (it was part of
        /// a stronghold's wall), its cells next to the corridor become rock so the wall keeps no new hole. Level-load scope,
        /// fixed order: the same on every PC.
        /// </summary>
        private static void RemoveWater(DXLevel level, ZXMapDrawer drawer)
        {
            int n = level.NCells, ponds = 0, grass = 0, earth = 0, rock = 0;
            var seen = new bool[n, n];
            bool Inside(int x, int y) => x >= 0 && y >= 0 && x < n && y < n;
            bool IsWater(int x, int y) => drawer.LayerTerrain[x, y] == ZXMapLayerTerrainType.Water;
            bool IsGround(int x, int y, ZXMapLayerTerrainType t) => drawer.LayerTerrain[x, y] == t && drawer.LayerObjects[x, y] != ZXMapLayerObjectType.Mountain;
            for (int sx = 0; sx < n; sx++)
                for (int sy = 0; sy < n; sy++)
                {
                    if (seen[sx, sy] || !IsWater(sx, sy)) continue;
                    var pond = new List<Point>();
                    var queue = new Queue<Point>();
                    seen[sx, sy] = true;
                    queue.Enqueue(new Point(sx, sy));
                    bool touchesGrass = false, touchesEarth = false;
                    while (queue.Count > 0)
                    {
                        Point p = queue.Dequeue();
                        pond.Add(p);
                        foreach (var q in new[] { new Point(p.X + 1, p.Y), new Point(p.X - 1, p.Y), new Point(p.X, p.Y + 1), new Point(p.X, p.Y - 1) })
                        {
                            if (!Inside(q.X, q.Y)) continue;
                            if (IsWater(q.X, q.Y))
                            {
                                if (!seen[q.X, q.Y]) { seen[q.X, q.Y] = true; queue.Enqueue(q); }
                            }
                            else if (IsGround(q.X, q.Y, ZXMapLayerTerrainType.Grass)) touchesGrass = true;
                            else if (IsGround(q.X, q.Y, ZXMapLayerTerrainType.Earth)) touchesEarth = true;
                        }
                    }
                    ponds++;
                    foreach (Point p in pond)
                    {
                        bool nextToEarth = false;
                        if (touchesGrass && touchesEarth)
                            for (int dx = -1; dx <= 1 && !nextToEarth; dx++)
                                for (int dy = -1; dy <= 1 && !nextToEarth; dy++)
                                    nextToEarth = Inside(p.X + dx, p.Y + dy) && IsGround(p.X + dx, p.Y + dy, ZXMapLayerTerrainType.Earth);
                        if (nextToEarth)
                        {
                            drawer.LayerTerrain[p.X, p.Y] = ZXMapLayerTerrainType.Earth;
                            drawer.LayerObjects[p.X, p.Y] = ZXMapLayerObjectType.Mountain;
                            rock++;
                        }
                        else if (touchesGrass)
                        {
                            drawer.LayerTerrain[p.X, p.Y] = ZXMapLayerTerrainType.Grass;
                            grass++;
                        }
                        else
                        {
                            drawer.LayerTerrain[p.X, p.Y] = ZXMapLayerTerrainType.Earth;
                            earth++;
                        }
                    }
                }
            Log.Info("FixedMapGame: " + ponds + " pond(s) removed: " + grass + " cells to grass, " + earth + " to earth, " + rock + " to rock");
        }

        /// <summary>
        /// Every stronghold entrance wider than MaxEntranceCells gets rock at both ends, so the middle 5 cells stay open
        /// (user, 2026-12-10: "at most 5 cells"). The map's walls are a 45-degree grid on screen, so the width is counted
        /// in cells along the opening. Level-load scope, fixed order: the same on every PC.
        /// </summary>
        private static void NarrowEntrances(DXLevel level, ZXMapDrawer drawer)
        {
            int narrowed = 0, closedCells = 0, entrances = 0;
            var before = new List<int>();
            var entranceCells = new HashSet<Point>();
            var rockCells = new HashSet<Point>();
            bool[,] corridors = Corridors(level, drawer);
            foreach (List<Point> room in Strongholds(level, drawer).Where(r => r.Count >= Settlements.Founding.MinStrongholdCells))
            {
                foreach (List<Point> e in Entrances(EntranceCells(drawer, corridors, room)))
                {
                    entrances++;
                    before.Add(e.Count);
                    entranceCells.UnionWith(e);
                    if (e.Count <= MaxEntranceCells) continue;
                    // Along the opening: screen-horizontal openings run along x-y, screen-vertical ones along x+y.
                    int spanDiff = e.Max(p => p.X - p.Y) - e.Min(p => p.X - p.Y), spanSum = e.Max(p => p.X + p.Y) - e.Min(p => p.X + p.Y);
                    List<Point> along = (spanDiff >= spanSum ? e.OrderBy(p => p.X - p.Y) : e.OrderBy(p => p.X + p.Y)).ThenBy(p => p.X).ThenBy(p => p.Y).ToList();
                    int keepFrom = (along.Count - MaxEntranceCells) / 2;
                    for (int i = 0; i < along.Count; i++)
                    {
                        if (i >= keepFrom && i < keepFrom + MaxEntranceCells) continue;
                        Point p = along[i];
                        drawer.LayerTerrain[p.X, p.Y] = ZXMapLayerTerrainType.Earth;
                        drawer.LayerObjects[p.X, p.Y] = ZXMapLayerObjectType.Mountain;
                        rockCells.Add(p);
                        closedCells++;
                    }
                    narrowed++;
                }
            }
            Log.Info("FixedMapGame: " + entrances + " stronghold entrances (cells " + string.Join(",", before) + "); " + narrowed + " narrowed to "
                     + MaxEntranceCells + " cells with " + closedCells + " cells of rock");
            bool picture = false; try { picture = Config.Load(ModEntry.DataPath).TestMapImage; } catch { }
            _picture = picture ? new KeyValuePair<HashSet<Point>, HashSet<Point>>(entranceCells, rockCells) : (KeyValuePair<HashSet<Point>, HashSet<Point>>?)null;
        }

        /// <summary>Test: the map's cells as a picture (2 px per cell): grass, earth, rock, water, other objects, entrances, added rock.</summary>
        /// <summary>TestMapImage: entrances and added rock, kept until the oil sources are placed.</summary>
        private static KeyValuePair<HashSet<Point>, HashSet<Point>>? _picture;

        private static void WriteMapImage(DXLevel level, ZXMapDrawer drawer, HashSet<Point> entrances, HashSet<Point> rock, List<Rectangle> oil)
        {
            try
            {
                int n = level.NCells;
                using (var bmp = new Bitmap(n * 2, n * 2))
                {
                    for (int x = 0; x < n; x++)
                        for (int y = 0; y < n; y++)
                        {
                            var p = new Point(x, y);
                            ZXMapLayerObjectType o = drawer.LayerObjects[x, y];
                            ZXMapLayerTerrainType t = drawer.LayerTerrain[x, y];
                            Color c = oil.Any(r => r.Contains(p)) ? Color.Black
                                : rock.Contains(p) ? Color.Yellow
                                : entrances.Contains(p) ? Color.Red
                                : o == ZXMapLayerObjectType.Mountain ? Color.FromArgb(90, 90, 90)
                                : o == ZXMapLayerObjectType.MineralGold ? Color.Gold
                                : o == ZXMapLayerObjectType.MineralStone ? Color.WhiteSmoke
                                : o == ZXMapLayerObjectType.MineralIron ? Color.SteelBlue
                                : o != ZXMapLayerObjectType.None ? Color.FromArgb(20, 90, 20)
                                : t == ZXMapLayerTerrainType.Water ? Color.RoyalBlue
                                : t == ZXMapLayerTerrainType.Grass ? Color.FromArgb(120, 200, 90)
                                : Color.FromArgb(150, 110, 70);
                            for (int i = 0; i < 4; i++) bmp.SetPixel(x * 2 + i % 2, y * 2 + i / 2, c);
                        }
                    string path = Path.Combine(ModEntry.DataPath, "Maps", "entrances.png");
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                    Log.Info("FixedMapGame: map picture written to " + path);
                }
            }
            catch (Exception ex) { Log.Error("FixedMapGame: map picture failed", ex); }
        }

        // ---------------- starts: one start unit per settlement near the middle ----------------

        /// <summary>Directions from the middle (whole cells, no trigonometry: the same on every PC).</summary>
        private static readonly Point[] StartOffsets =
        {
            new Point(-12, 0), new Point(12, 0), new Point(0, -12), new Point(0, 12),
            new Point(-9, -9), new Point(9, 9), new Point(9, -9), new Point(-9, 9),
        };

        /// <summary>
        /// The editor's own Command Center (in the middle, where the zombie base will be) goes. Every settlement gets one
        /// start unit near the middle; the player walks it to a stronghold and founds the Command Center there
        /// (Settlements.Founding). Level-load scope, fixed order: the same on every PC.
        /// </summary>
        private static void PlaceStarts(DXLevel level, ZXMapDrawer drawer, int settlements)
        {
            int removed = level.Entities.RemoveAll(e => e is CommandCenter);
            List<List<Point>> rooms = Strongholds(level, drawer);
            Log.Info("FixedMapGame: " + rooms.Count(r => r.Count >= Settlements.Founding.MinStrongholdCells) + " strongholds ("
                     + string.Join(",", rooms.Where(r => r.Count >= Settlements.Founding.MinStrongholdCells).Select(r => r.Count)) + " cells); removed the editor's "
                     + removed + " Command Center(s)");
            var middle = new Point(level.NCells / 2, level.NCells / 2);
            var used = new HashSet<Point>();
            for (int s = 1; s <= settlements; s++)
            {
                Point o = StartOffsets[(s - 1) % StartOffsets.Length];
                int ring = 1 + (s - 1) / StartOffsets.Length;
                var target = new Point(middle.X + o.X * ring, middle.Y + o.Y * ring);
                Point? spot = null;
                long best = long.MaxValue;
                for (int x = target.X - 30; x <= target.X + 30; x++)
                    for (int y = target.Y - 30; y <= target.Y + 30; y++)
                    {
                        var p = new Point(x, y);
                        if (used.Contains(p) || !Walkable(level, drawer, p)) continue;
                        long d = (long)(x - target.X) * (x - target.X) + (long)(y - target.Y) * (y - target.Y);
                        if (d < best) { best = d; spot = p; }
                    }
                if (!spot.HasValue) { Log.Error("FixedMapGame: no free cell for settlement " + s + "'s start unit near " + target); continue; }
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        used.Add(new Point(spot.Value.X + dx, spot.Value.Y + dy));
                level.CreateEntity(EntityTemplates.Units.get_Ranger(), spot.Value);
                Settlements.Founding.Plan(spot.Value, s);
                Log.Info("FixedMapGame: settlement " + s + "'s start unit (Ranger) at " + spot.Value);
            }
        }

        /// <summary>Grass areas (4-connected), in a fixed order: by their first cell, x then y.</summary>
        internal static List<List<Point>> Strongholds(DXLevel level, ZXMapDrawer drawer)
        {
            int n = level.NCells;
            var seen = new bool[n, n];
            var rooms = new List<List<Point>>();
            for (int x = 0; x < n; x++)
                for (int y = 0; y < n; y++)
                {
                    if (seen[x, y] || drawer.LayerTerrain[x, y] != ZXMapLayerTerrainType.Grass) continue;
                    var room = new List<Point>();
                    var stack = new Stack<Point>();
                    stack.Push(new Point(x, y)); seen[x, y] = true;
                    while (stack.Count > 0)
                    {
                        Point p = stack.Pop();
                        room.Add(p);
                        foreach (var q in new[] { new Point(p.X + 1, p.Y), new Point(p.X - 1, p.Y), new Point(p.X, p.Y + 1), new Point(p.X, p.Y - 1) })
                        {
                            if (q.X < 0 || q.Y < 0 || q.X >= n || q.Y >= n || seen[q.X, q.Y] || drawer.LayerTerrain[q.X, q.Y] != ZXMapLayerTerrainType.Grass) continue;
                            seen[q.X, q.Y] = true;
                            stack.Push(q);
                        }
                    }
                    rooms.Add(room);
                }
            return rooms;
        }

        /// <summary>Open ground: on the playable map, no object (wall, tree, resource), no water.</summary>
        private static bool Walkable(DXLevel level, ZXMapDrawer drawer, Point p) =>
            p.X >= 0 && p.Y >= 0 && p.X < level.NCells && p.Y < level.NCells && level.IsCellInPlayableArea(p)
            && drawer.LayerTerrain[p.X, p.Y] != ZXMapLayerTerrainType.Water && drawer.LayerObjects[p.X, p.Y] == ZXMapLayerObjectType.None;

        internal static PointF Centre(List<Point> cells) => new PointF((float)cells.Average(p => p.X), (float)cells.Average(p => p.Y));

        /// <summary>The loading screen tips, as the game's own new-game button passes them.</summary>
        private static List<string> LoadingMessages(ZXGame game)
        {
            try
            {
                int col = ZXGame.GetNColTranslated("LoadingMessages", "Text");
                return game.TableManagerStrings["LoadingMessages"].Rows.Select(r => r.Value[col]).ToList();
            }
            catch
            {
                return new List<string> { "" };
            }
        }
    }
}
