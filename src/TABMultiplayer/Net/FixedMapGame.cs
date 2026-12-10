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
    /// Until the start unit that walks to a stronghold and builds the Command Center there exists (to-do), every
    /// settlement gets a Command Center and the game's start army in a stronghold of its own, as far from the middle
    /// (the zombie base) and from each other as the map allows.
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
        public static string Describe() => "512 x 512, strongholds around the zombie base";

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

        // ---------------- starts (until the start unit builds the Command Center itself) ----------------

        /// <summary>
        /// The map's strongholds are its grass areas (the editor paints rooms grass, corridors earth, walls mountain). The
        /// editor's own Command Center (in the middle, where the zombie base will be) goes; each settlement gets one in the
        /// stronghold farthest from the middle and from the starts chosen before it, with 4 Rangers and 1 Soldier beside
        /// it like the game's start. Level-load scope, fixed order: the same on every PC.
        /// </summary>
        private static void PlaceStarts(DXLevel level, ZXMapDrawer drawer, int settlements)
        {
            int removed = level.Entities.RemoveAll(e => e is CommandCenter);
            List<List<Point>> rooms = Strongholds(level, drawer);
            Log.Info("FixedMapGame: " + rooms.Count + " strongholds (" + string.Join(",", rooms.Select(r => r.Count)) + " cells); removed the editor's "
                     + removed + " Command Center(s)");
            var middle = new PointF(level.NCells / 2f, level.NCells / 2f);
            var taken = new List<PointF>();
            var used = new HashSet<int>();
            double Dist(PointF a, PointF b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
            for (int s = 1; s <= settlements; s++)
            {
                int best = -1;
                double bestScore = double.MinValue;
                for (int i = 0; i < rooms.Count; i++)
                {
                    if (used.Contains(i) || rooms[i].Count < 400) continue;
                    PointF c = Centre(rooms[i]);
                    // Far from the starts chosen before (most), and from the middle (some): opposite corners for two.
                    double score = (taken.Count == 0 ? 0 : taken.Min(t => Dist(t, c))) + 0.25 * Dist(middle, c);
                    if (score > bestScore + 0.001) { bestScore = score; best = i; }
                }
                if (best < 0) { Log.Error("FixedMapGame: no stronghold left for settlement " + s); continue; }
                used.Add(best);
                PointF centre = Centre(rooms[best]);
                taken.Add(centre);
                DXEntity cc = EntityTemplates.Buildings.get_CommandCenter().CreateInstance();
                var free = new HashSet<Point>(rooms[best].Where(p => Free(level, drawer, p)));
                Point? spot = rooms[best]
                    .OrderBy(p => (p.X - centre.X) * (p.X - centre.X) + (p.Y - centre.Y) * (p.Y - centre.Y)).ThenBy(p => p.X).ThenBy(p => p.Y)
                    .Cast<Point?>()
                    .FirstOrDefault(p => { cc.Cell = p.Value; Rectangle a = cc.CellArea; a.Inflate(1, 1); return Cells(a).All(free.Contains); });
                if (!spot.HasValue) { Log.Error("FixedMapGame: no room for settlement " + s + "'s Command Center in the stronghold at " + centre); continue; }
                cc.Cell = spot.Value;
                level.AddEntity(cc);
                foreach (Point p in Cells(cc.CellArea)) free.Remove(p);
                Settlements.Settlements.SetStart(s, cc.Cell);
                int army = 0;
                Point corner = new Point(cc.CellArea.Right, cc.CellArea.Bottom);
                foreach (Point p in free.OrderBy(p => (p.X - corner.X) * (p.X - corner.X) + (p.Y - corner.Y) * (p.Y - corner.Y)).ThenBy(p => p.X).ThenBy(p => p.Y).Take(5).ToList())
                {
                    level.CreateEntity(army < 4 ? EntityTemplates.Units.get_Ranger() : EntityTemplates.Units.get_SoldierRegular(), p);
                    free.Remove(p);
                    army++;
                }
                Log.Info("FixedMapGame: settlement " + s + "'s Command Center at " + cc.Cell + " in the stronghold of " + rooms[best].Count
                         + " cells around " + Point.Round(centre) + ", " + army + " units beside it");
            }
        }

        /// <summary>Grass areas (4-connected), in a fixed order: by their first cell, x then y.</summary>
        private static List<List<Point>> Strongholds(DXLevel level, ZXMapDrawer drawer)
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

        private static bool Free(DXLevel level, ZXMapDrawer drawer, Point p) =>
            level.IsCellInPlayableArea(p) && drawer.LayerTerrain[p.X, p.Y] == ZXMapLayerTerrainType.Grass && drawer.LayerObjects[p.X, p.Y] == ZXMapLayerObjectType.None;

        private static PointF Centre(List<Point> cells) => new PointF((float)cells.Average(p => p.X), (float)cells.Average(p => p.Y));

        private static IEnumerable<Point> Cells(Rectangle r)
        {
            for (int x = r.Left; x < r.Right; x++)
                for (int y = r.Top; y < r.Bottom; y++)
                    yield return new Point(x, y);
        }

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
