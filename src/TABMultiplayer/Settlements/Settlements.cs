using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;
using ZX.Components;
using ZX.Entities;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Phase C: several settlements on one map (docs/phase-c-settlements.md). Every settlement keeps Team = Player, so
    /// the engine's many Player checks keep working; the mod keeps the owner per entity in its own table:
    ///  - an entity made while the simulation works for a settlement (a player's order, or an entity's own update such
    ///    as a barracks training a unit) belongs to that settlement;
    ///  - any other Player entity (the level's own, events) belongs to the settlement whose start is nearest, decided
    ///    at the next frame start (between two ticks, the same moment on every PC).
    /// The table goes into the lockstep state hash and into a sidecar file next to the save (".zxsettle").
    /// Off (Count = 0) unless the host's lobby started the game with two or more settlements.
    /// </summary>
    internal static class Settlements
    {
        public const string SidecarExtension = ".zxsettle";

        /// <summary>Number of settlements in this game; 0 = off (one shared colony, as before phase C).</summary>
        public static int Count { get; private set; }
        public static bool Active => Count > 1;

        /// <summary>Versus: the settlements play against each other (lobby game mode); otherwise co-op.</summary>
        public static bool Versus { get; private set; }

        /// <summary>Settlement number (1..Count) per player number.</summary>
        private static readonly Dictionary<int, int> PlayerToSettlement = new Dictionary<int, int>();

        /// <summary>Where each settlement started (its first Command Center), index = settlement - 1.</summary>
        public static readonly List<Point> StartCells = new List<Point>();

        private static readonly Dictionary<ulong, int> Owner = new Dictionary<ulong, int>();
        private static readonly List<DXEntity> Pending = new List<DXEntity>();
        private static readonly object Gate = new object();

        /// <summary>The settlement the simulation works for on this thread (0 = none).</summary>
        [ThreadStatic] private static int _context;

        public static int Context => _context;

        /// <summary>Set the current settlement; returns the previous one (restore it with Swap again).</summary>
        public static int Swap(int settlement)
        {
            int previous = _context;
            _context = settlement;
            if (settlement > 0) Economy.Ensure(settlement); // its resources, reserves and totals
            return previous;
        }

        /// <summary>
        /// Start of a session game: "1,1,2" = the settlement of each player in <paramref name="players"/> (same order).
        /// Empty, or everyone in one settlement = off.
        /// </summary>
        private static int _configuredAtLoad = -1;

        /// <summary>
        /// A session game was configured and its level has not loaded yet: the level on screen is the one before (a resync,
        /// rejoin or the next game reloads), and the settlement tables already belong to the next one.
        /// </summary>
        public static bool AwaitingLoad => _configuredAtLoad == Determinism.DeterminismTest.LevelLoads;

        public static void Configure(List<int> players, string spec)
        {
            lock (Gate)
            {
                Owner.Clear();
                Pending.Clear();
            }
            PlayerToSettlement.Clear();
            StartCells.Clear();
            _loadedSidecar = null;
            _configuredAtLoad = Determinism.DeterminismTest.LevelLoads;
            Economy.Reset();
            EnergyGrids.Reset();
            EnergyAreas.Reset();
            BuildDestroyGuard.Reset();
            VersusFog.Reset();
            SwarmTargets.Reset();
            ZombieBase.Reset();
            GameEnd.Reset();
            Stats.Reset();
            Defeat.Reset();
            Colors.Reset();
            Determinism.BuildOverlapGuard.Reset();
            Determinism.BuildRefund.Reset();
            Mayors.Reset();
            MayorParams.Reset();
            Founding.Reset();
            BuildingLevels.Reset();
            UI.DevMode.Reset();
            VersusRules.Reset();
            _cameraDone = false;
            _assignLogs = 0;
            SavedNames.Clear();
            Count = 0;
            Versus = false;
            if (string.IsNullOrEmpty(spec) || players == null) return;
            // "...#3": a resumed save has 3 settlements, also when not all of them have a player now.
            int minCount = 0;
            int hash = spec.IndexOf('#');
            if (hash >= 0) { int.TryParse(spec.Substring(hash + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out minCount); spec = spec.Substring(0, hash); }
            // "coop:1,1,2" or "versus:1,2" (the lobby's game mode); an older host sent the numbers only (co-op).
            int colon = spec.IndexOf(':');
            if (colon >= 0) { Versus = spec.Substring(0, colon) == "versus"; spec = spec.Substring(colon + 1); }
            string[] f = spec.Split(',');
            for (int i = 0; i < players.Count && i < f.Length; i++)
                if (int.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) && s > 0) PlayerToSettlement[players[i]] = s;
            int count = Math.Max(minCount, PlayerToSettlement.Count == 0 ? 0 : PlayerToSettlement.Values.Max());
            Count = count > 1 ? count : 0;
            if (Count > 0)
                Log.Info("Settlements: " + Count + " settlements: " + string.Join(", ", PlayerToSettlement.OrderBy(p => p.Key).Select(p => "player " + p.Key + " -> " + p.Value)));
            else
                PlayerToSettlement.Clear();
        }

        /// <summary>
        /// Host: the lobby's settlement numbers of the players, renumbered 1..N in order of the lowest slot
        /// (e.g. slots with settlement 3,3,1 -> "1,1,2"). Empty when everyone is in one settlement.
        /// </summary>
        public static string SpecFromLobby(List<int> players, Func<int, int> settlementOfPlayer)
        {
            var renumber = new Dictionary<int, int>();
            var result = new List<int>();
            foreach (int p in players.OrderBy(p => p))
            {
                int s = settlementOfPlayer(p);
                if (!renumber.ContainsKey(s)) renumber[s] = renumber.Count + 1;
            }
            foreach (int p in players) result.Add(renumber[settlementOfPlayer(p)]);
            return renumber.Count > 1 ? string.Join(",", result) : "";
        }

        public static int SettlementOfPlayer(int player) =>
            Active && PlayerToSettlement.TryGetValue(player, out int s) ? s : 0;

        public static int OwnerOf(DXEntity e)
        {
            if (!Active || e == null) return 0;
            lock (Gate) return Owner.TryGetValue(e.ID, out int s) ? s : 0;
        }

        /// <summary>OwnerOf for a whole list under one lock (into[i] for list[i]; 0 = no settlement).</summary>
        public static void OwnersOf<T>(List<T> list, int[] into) where T : DXEntity
        {
            if (!Active) { Array.Clear(into, 0, list.Count); return; }
            lock (Gate)
                for (int i = 0; i < list.Count; i++)
                    into[i] = list[i] != null && Owner.TryGetValue(list[i].ID, out int s) ? s : 0;
        }

        /// <summary>Entities per settlement (for logs and tests).</summary>
        public static string Summary()
        {
            lock (Gate)
                return string.Join(" ", Enumerable.Range(1, Count).Select(s => "s" + s + "=" + Owner.Values.Count(v => v == s)));
        }

        // ---------------- assignment ----------------

        private static void OnEntityAdded(DXEntity entity)
        {
            if (!Active || !(entity is ZXEntity)) return;
            lock (Gate)
            {
                if (Owner.ContainsKey(entity.ID)) return; // from the save's sidecar
                if (_context > 0)
                {
                    Owner[entity.ID] = _context;
                    LogAssignment(entity, _context, "made for it");
                    MayorParams.PointAtOwn(entity);
                    VersusRules.Enqueue(entity);
                }
                else Pending.Add(entity);
            }
        }

        private static int _assignLogs;

        private static void LogAssignment(DXEntity e, int settlement, string how)
        {
            if (++_assignLogs > 80) return;
            Log.Info("Settlements: " + (e.Template?.Name ?? e.GetType().Name) + " #" + e.ID + " at " + e.Cell + " -> settlement " + settlement + " (" + how + ")");
        }

        /// <summary>
        /// Frame start, before the inputs of the boundary run: the previous tick has finished, and the next one has not
        /// started, on every PC (an extra catch-up tick is a whole frame too). Player entities made without a settlement
        /// go to the settlement with the nearest start.
        /// </summary>
        public static void ProcessPending()
        {
            Founding.OnFrameStart(); // also a game of one
            if (!Active) return;
            Economy.CheckLevel();
            if (!_cameraDone) CameraToOwnStart();
            else TestCamera();
            if (_cameraCheckAt != null && _cameraCheckAt.Elapsed.TotalSeconds > 8)
            {
                _cameraCheckAt = null;
                ZXSystem_GameLevel lv = ZXSystem_GameLevel.get_Current();
                if (lv != null) Log.Info("Settlements: camera diag 8 s later: " + lv.Scene.CameraArea + ", opening zoom " + ZXSystem_GameLevel._ShowNewGameAnimation);
            }
            List<DXEntity> pending;
            lock (Gate)
            {
                if (Pending.Count == 0) { VersusRules.Process(); return; }
                pending = Pending.OrderBy(e => e.ID).ToList();
                Pending.Clear();
            }
            foreach (DXEntity e in pending)
            {
                if (e.Disposed || !(e is ZXEntity z) || z.Team != ZXTeamType.Player) continue;
                int planned = Founding.PlannedOwner(e); // They Hunger's start units (no start yet)
                int s = planned > 0 ? planned : NearestStart(e.Cell);
                if (s == 0) continue;
                bool added = false;
                lock (Gate) if (!Owner.ContainsKey(e.ID)) { Owner[e.ID] = s; added = true; }
                if (added) { LogAssignment(e, s, planned > 0 ? "start unit" : "nearest start"); MayorParams.PointAtOwn(e); VersusRules.Enqueue(e); }
            }
            VersusRules.Process();
        }

        /// <summary>
        /// A neutral building joined the colony on this tick (NeutralJoin): it gets the settlement of the unit that took
        /// it, or of the nearest start. Simulation, logic tick, the same on every PC.
        /// </summary>
        public static void AssignJoined(DXEntity e, int settlement, string how)
        {
            if (!Active || e == null || settlement <= 0) return;
            bool added = false;
            lock (Gate) if (!Owner.ContainsKey(e.ID)) { Owner[e.ID] = settlement; added = true; }
            if (!added) return;
            Log.Info("Settlements: " + (e.Template?.Name ?? e.GetType().Name) + " #" + e.ID + " at " + e.Cell + " joined -> settlement " + settlement
                     + " (" + how + ", tick " + DeterministicClock.Ticks + ")");
            MayorParams.PointAtOwn(e);
            VersusRules.Enqueue(e);
        }

        internal static int NearestStartOf(Point cell) => NearestStart(cell);

        private static bool _cameraDone;
        private static System.Diagnostics.Stopwatch _cameraCheckAt;

        /// <summary>The game starts every camera at the first Command Center; a player of another settlement starts at its own (view only).</summary>
        private static void CameraToOwnStart()
        {
            _cameraDone = true;
            try
            {
                int own = SettlementOfPlayer(Net.Lockstep.LocalPlayer);
                if (own < 1 || own > StartCells.Count) return; // also settlement 1: its start need not be the game's
                if (StartCells[own - 1] == Point.Empty) return; // They Hunger: not founded yet (Founding shows the start unit)
                ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
                if (level == null) return;
                RectangleF before = level.Scene.CameraArea;
                // The own Command Center as it is drawn (its scene object), else its start cell.
                DXEntity cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).FirstOrDefault(e => !e.Disposed && OwnerOf(e) == own);
                PointF? drawn = cc?.SceneObject != null ? (PointF?)cc.SceneObject.Center : null;
                if (drawn.HasValue) level.Scene.SetCameraCenter(drawn.Value, 30);
                else level.CenterCameraAtCell(StartCells[own - 1], 30);
                Log.Info("Settlements: camera diag: cell " + StartCells[own - 1] + " scene point " + DXWorldGrid.ScenePointFromWorldCell(StartCells[own - 1])
                         + ", Command Center drawn at " + (drawn.HasValue ? drawn.Value.ToString() : "-") + " (cell " + cc?.Cell + ")"
                         + ", camera before " + before + ", after " + level.Scene.CameraArea + ", opening zoom " + ZXSystem_GameLevel._ShowNewGameAnimation
                         + " end " + level._NewGameAnimationFinalArea + ", playable " + DXLevel.Current?.PlayableArea);
                _cameraCheckAt = System.Diagnostics.Stopwatch.StartNew();
                // A new map opens with the game's 6 s zoom-in: it keeps setting the camera towards the area it took at its
                // first frame (the game's own start) and ended there (user, 2026-12-01: both players saw the same base).
                // Its end area goes to our start too.
                if (ZXSystem_GameLevel._ShowNewGameAnimation && !level._NewGameAnimationFinalArea.IsEmpty)
                {
                    RectangleF ours = level.Scene.CameraArea, end = level._NewGameAnimationFinalArea;
                    level._NewGameAnimationFinalArea = new RectangleF(ours.X + ours.Width / 2f - end.Width / 2f, ours.Y + ours.Height / 2f - end.Height / 2f, end.Width, end.Height);
                }
                Log.Info("Settlements: camera to settlement " + own + "'s start " + StartCells[own - 1] + (ZXSystem_GameLevel._ShowNewGameAnimation ? " (also the opening zoom's end)" : ""));
            }
            catch (Exception ex) { Log.Error("Settlements: camera to the own start failed", ex); }
            finally { TestCamera(); }
        }

        private static bool _testCameraLogged;

        /// <summary>
        /// Test (ini TestCameraAt = "x,y[,width]"): the camera to that cell and width, for screenshots. View only. Set on
        /// every frame start (the game's own camera steps move it again, as for TestCenterOnRemoteGhost).
        /// </summary>
        private static void TestCamera()
        {
            try
            {
                string spec = Determinism.DeterminismTest.CurrentConfig?.TestCameraAt;
                if (string.IsNullOrWhiteSpace(spec)) return;
                // "x,y[,width]" or "starts[,width]" (the middle of all settlement starts).
                string[] p = spec.Split(',');
                bool starts = p[0].Trim().Equals("starts", StringComparison.OrdinalIgnoreCase);
                if (starts && StartCells.Count == 0) return;
                var cell = starts
                    ? new Point((int)StartCells.Average(c => c.X), (int)StartCells.Average(c => c.Y))
                    : new Point(int.Parse(p[0].Trim()), int.Parse(p[1].Trim()));
                int wAt = starts ? 1 : 2;
                float width = p.Length > wAt ? float.Parse(p[wAt].Trim(), System.Globalization.CultureInfo.InvariantCulture) : 30f;
                // Optional shift in cells after the width ("starts,40,-3,-3": up on screen, above the command bar).
                if (p.Length > wAt + 2) cell = new Point(cell.X + int.Parse(p[wAt + 1].Trim()), cell.Y + int.Parse(p[wAt + 2].Trim()));
                ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
                if (level == null) return;
                level.CenterCameraAtCell(cell, (int)width);
                // A new map's opening zoom keeps steering the camera to its end area: end it at ours.
                if (ZXSystem_GameLevel._ShowNewGameAnimation) level._NewGameAnimationFinalArea = level.Scene.CameraArea;
                if (!_testCameraLogged) Log.Info("Test: camera at cell " + cell + ", width " + width + ": " + level.Scene.CameraArea);
                _testCameraLogged = true;
            }
            catch (Exception ex) { Log.Error("Test: TestCameraAt failed", ex); }
        }

        private static int NearestStart(Point cell)
        {
            int best = 0;
            long bestD = long.MaxValue;
            for (int i = 0; i < StartCells.Count; i++)
            {
                if (StartCells[i] == Point.Empty) continue; // not founded yet (They Hunger)
                long dx = cell.X - StartCells[i].X, dy = cell.Y - StartCells[i].Y;
                long d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = i + 1; }
            }
            return best;
        }

        /// <summary>The generator placed settlement <paramref name="settlement"/>'s Command Center here.</summary>
        public static void SetStart(int settlement, Point cell)
        {
            while (StartCells.Count < settlement) StartCells.Add(Point.Empty);
            StartCells[settlement - 1] = cell;
        }

        // ---------------- sidecar file ----------------

        private static string _loadingSave;
        private static string _loadedSidecar;

        public static string SidecarPath(string savePath) => Path.ChangeExtension(savePath, null) + SidecarExtension;

        /// <summary>Players of the loaded save, per settlement (kept for settlements nobody plays now).</summary>
        private static readonly Dictionary<int, List<string>> SavedNames = new Dictionary<int, List<string>>();

        /// <summary>What a settlement save says for the lobby: its mode, settlement count and players (null: not a settlement save).</summary>
        public sealed class SaveInfo
        {
            public bool Versus;
            public int Count;
            public float Resources = 1f;
            public int FinalDay = HungerRules.DefaultFinalDay, ToughPerDay = HungerRules.DefaultTough, WavePercent = HungerRules.DefaultWaves;
            public readonly List<(int Settlement, string Name)> Players = new List<(int, string)>();
        }

        /// <param name="anyCount">Also a save of one settlement (its room rules: the lobby resumes it with them).</param>
        public static SaveInfo ReadSaveInfo(string sidecarPath, bool anyCount = false)
        {
            try
            {
                if (!File.Exists(sidecarPath)) return null;
                var info = new SaveInfo();
                foreach (string line in File.ReadAllLines(sidecarPath))
                {
                    string[] f = line.Split(' ');
                    if (f[0] == "count" && f.Length == 2) int.TryParse(f[1], out info.Count);
                    else if (f[0] == "mode" && f.Length == 2) info.Versus = f[1] == "versus";
                    else if (f[0] == "resources" && f.Length == 2) float.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out info.Resources);
                    else if (f[0] == "hunger" && f.Length == 4)
                    {
                        int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out info.FinalDay);
                        int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out info.ToughPerDay);
                        int.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out info.WavePercent);
                    }
                    else if (f[0] == "player" && f.Length >= 3 && int.TryParse(f[1], out int s)) info.Players.Add((s, string.Join(" ", f.Skip(2))));
                }
                return info.Count > 1 || anyCount ? info : null;
            }
            catch (Exception ex) { Log.Error("Settlements: could not read " + sidecarPath, ex); return null; }
        }

        /// <summary>They Hunger's rules of this game (HungerRules), for the lobby when it is resumed.</summary>
        private static string HungerLine() => "hunger " + HungerRules.FinalDay.ToString(CultureInfo.InvariantCulture) + " "
            + HungerRules.ToughPerDay.ToString(CultureInfo.InvariantCulture) + " " + HungerRules.WavePercent.ToString(CultureInfo.InvariantCulture);

        private static void WriteSidecar(string savePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("TABMultiplayer settlements 1");
            sb.AppendLine("count " + Count);
            for (int i = 0; i < StartCells.Count; i++) sb.AppendLine("start " + (i + 1) + " " + StartCells[i].X + " " + StartCells[i].Y);
            lock (Gate)
                foreach (var kv in Owner.OrderBy(k => k.Key)) sb.Append("own ").Append(kv.Key.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(kv.Value).AppendLine();
            foreach (int fallen in Defeat.FallenList) sb.Append("fallen ").Append(fallen).AppendLine();
            // Resuming from the lobby (AoE2-like): the mode and who played which settlement (by name).
            sb.AppendLine("mode " + (Versus ? "versus" : "coop"));
            sb.AppendLine("resources " + ResourceBoost.Factor.ToString("0.##", CultureInfo.InvariantCulture));
            sb.AppendLine(HungerLine());
            for (int s = 1; s <= Count; s++)
            {
                List<string> names = Net.Session.Slots.Where(x => x.Taken && SettlementOfPlayer(x.Player) == s && !string.IsNullOrWhiteSpace(x.Name))
                    .Select(x => x.Name.Trim()).ToList();
                if (names.Count == 0 && SavedNames.TryGetValue(s, out List<string> before)) names = before; // not in this game: keep them
                foreach (string name in names) sb.Append("player ").Append(s).Append(' ').Append(name).AppendLine();
            }
            Economy.WriteSidecar(sb);
            BuildingLevels.WriteSidecar(sb);
            File.WriteAllText(SidecarPath(savePath), sb.ToString());
        }

        /// <summary>A They Hunger game without settlements (one player): its building levels only.</summary>
        private static void WriteSoloSidecar(string savePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("TABMultiplayer settlements 1");
            sb.AppendLine("count 1");
            sb.AppendLine(HungerLine());
            BuildingLevels.WriteSidecar(sb);
            File.WriteAllText(SidecarPath(savePath), sb.ToString());
        }

        private static void ReadSidecar(string path)
        {
            int owners = 0;
            foreach (string line in File.ReadAllLines(path))
            {
                string[] f = line.Split(' ');
                if (f[0] == "start" && f.Length == 4)
                    SetStart(int.Parse(f[1], CultureInfo.InvariantCulture), new Point(int.Parse(f[2], CultureInfo.InvariantCulture), int.Parse(f[3], CultureInfo.InvariantCulture)));
                else if (f[0] == "econ") Economy.ReadSidecarLine(f);
                else if (f[0] == "research") Economy.ReadResearchLine(f);
                else if (f[0] == "mayor" || f[0] == "mayorimg" || f[0] == "bonus") Economy.ReadMayorLine(f);
                else if (BuildingLevels.IsSidecarLine(f[0])) BuildingLevels.ReadSidecarLine(f);
                else if (f[0] == "fallen" && f.Length == 2) Defeat.MarkFallen(int.Parse(f[1], CultureInfo.InvariantCulture));
                else if (f[0] == "player" && f.Length >= 3 && int.TryParse(f[1], out int ps))
                {
                    if (!SavedNames.TryGetValue(ps, out List<string> list)) SavedNames[ps] = list = new List<string>();
                    list.Add(string.Join(" ", f.Skip(2)));
                }
                else if (f[0] == "own" && f.Length == 3)
                {
                    lock (Gate) Owner[ulong.Parse(f[1], CultureInfo.InvariantCulture)] = int.Parse(f[2], CultureInfo.InvariantCulture);
                    owners++;
                }
            }
            _loadedSidecar = path;
            Log.Info("Settlements: read " + owners + " owners, " + StartCells.Count + " starts and " + BuildingLevels.Count + " building levels, " + WallLevels.Count + " wall levels from " + path);
        }

        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.SaveGame))]
        private static class SavePatch
        {
            [HarmonyPrefix]
            private static void Prefix(string name)
            {
                if (string.IsNullOrEmpty(name)) return;
                bool solo = !Active && Founding.Enabled; // a They Hunger game of one player: its building levels
                if (!Active && !solo) return;
                try
                {
                    string file = DXHelper_Path.FixFileName(name) ?? "Game";
                    string path = Path.IsPathRooted(file) ? file : Path.Combine(ZXGame.get_SaveGameFolder(), file);
                    if (solo) WriteSoloSidecar(path); else WriteSidecar(path);
                    Log.Info("Settlements: " + (solo ? "building levels (one player)" : "owners") + " saved next to " + path);
                }
                catch (Exception ex) { Log.Error("Settlements: could not write the sidecar file", ex); }
            }
        }

        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.LoadGameSaved))]
        private static class LoadSavedPatch
        {
            [HarmonyPrefix]
            private static void Prefix(string name) => _loadingSave = name;
        }

        /// <summary>Before LoadLevel adds the level's entities: owners from the save's sidecar file, if it has one.</summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.LoadLevel))]
        private static class LoadLevelPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                string save = _loadingSave;
                _loadingSave = null;
                bool loading = ZXGame.get_Current()?.LoadingSaveGame == true && !string.IsNullOrEmpty(save);
                if (!Active)
                {
                    // No settlements (one player, or single player): only They Hunger's building levels, from the
                    // save's sidecar if it has one; nothing left over from the game before.
                    BuildingLevels.ClearLevels();
                    if (!loading) return;
                    try
                    {
                        string solo = SidecarPath(Path.IsPathRooted(save) ? save : Path.Combine(ZXGame.get_SaveGameFolder(), save));
                        if (!File.Exists(solo)) return;
                        foreach (string line in File.ReadAllLines(solo))
                        {
                            string[] f = line.Split(' ');
                            if (BuildingLevels.IsSidecarLine(f[0])) BuildingLevels.ReadSidecarLine(f);
                        }
                        Log.Info("Settlements: read " + BuildingLevels.Count + " building levels, " + WallLevels.Count + " wall levels (one player) from " + solo);
                    }
                    catch (Exception ex) { Log.Error("Settlements: could not read the sidecar file", ex); }
                    return;
                }
                if (!loading) return;
                try
                {
                    string path = SidecarPath(Path.IsPathRooted(save) ? save : Path.Combine(ZXGame.get_SaveGameFolder(), save));
                    if (File.Exists(path)) ReadSidecar(path);
                    else Log.Info("Settlements: no sidecar file " + path + "; owners follow the nearest start");
                }
                catch (Exception ex) { Log.Error("Settlements: could not read the sidecar file", ex); }
            }
        }

        // ---------------- who may command what ----------------

        /// <summary>True while lockstep applies an order (any player's): it selects that player's units, not ours.</summary>
        public static bool ApplyingOrder;

        /// <summary>Test (TestSelectAnyInstance2): this window selects anything, like a cheating client.</summary>
        public static bool TestSelectAny;

        /// <summary>
        /// May the settlement the current order works for command this entity? Used when an order is applied, on every
        /// PC the same (the owner table is the same everywhere). No settlement context = no limit.
        /// </summary>
        public static bool MayCommand(DXEntity e)
        {
            int s = _context;
            if (Active && Defeat.HasFallen(s)) return false; // a fallen settlement's players only watch
            return !Active || s == 0 || e == null || OwnerOf(e) == s;
        }

        /// <summary>
        /// "Repair all" repairs only the own settlement's buildings: the ordering player's while an order is applied
        /// (the same on every PC), the local player's for the button on screen.
        /// 2026-12-06 (user: "mijn repair all knop neemt ook gebouwen van mijn bondgenoot mee"): the postfix on
        /// GetStructuresToRepairAvailable alone did not hold. That method is 41 bytes of IL, and RepairAll is re-jitted
        /// by Harmony (InputCapture patches it), so the JIT can inline the original into it and skip the postfix. Now
        /// RepairAll's call itself is rewritten to <see cref="RepairAllTargets"/> (patch the caller, not the small callee).
        /// The filter stays lazy, like vanilla: each building's IsEnabledFor (can we still pay?) is checked right before
        /// it is repaired, after the earlier ones have paid.
        /// </summary>
        public static IEnumerable<Structure> RepairAllTargets(ZXSystem_GameLevel level)
        {
            int s = !Active ? 0 : _context != 0 ? _context : SettlementOfPlayer(Net.Lockstep.LocalPlayer);
            if (s == 0) return level.GetStructuresToRepairAvailable();
            ZX.Commands.Repair repair = ZX.Commands.ZXCommand.Get<ZX.Commands.Repair>();
            List<Structure> damaged = level.GetStructuresToRepair().ToList();
            List<Structure> own = damaged.Where(b => OwnerOf(b) == s).ToList();
            Log.Info("Settlements: repair all for settlement " + s + ": " + own.Count + " of " + damaged.Count + " damaged buildings are its own");
            return own.Where(b => repair.IsEnabledFor(b));
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.RepairAll))]
        private static class RepairAllCallPatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                System.Reflection.MethodInfo available = AccessTools.Method(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.GetStructuresToRepairAvailable));
                int n = 0;
                foreach (CodeInstruction ins in instructions)
                {
                    if (ins.Calls(available)) { ins.opcode = System.Reflection.Emit.OpCodes.Call; ins.operand = AccessTools.Method(typeof(Settlements), nameof(RepairAllTargets)); n++; }
                    yield return ins;
                }
                if (n == 0) Log.Error("Settlements: no GetStructuresToRepairAvailable call found in ZXSystem_GameLevel.RepairAll");
            }
        }

        /// <summary>The button's tooltip (where the call is not inlined): own buildings only. Lazy, like vanilla.</summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.GetStructuresToRepairAvailable))]
        private static class RepairAvailablePatch
        {
            [HarmonyPostfix]
            private static void Postfix(ref IEnumerable<Structure> __result)
            {
                if (!Active || __result == null) return;
                int s = _context != 0 ? _context : SettlementOfPlayer(Net.Lockstep.LocalPlayer);
                if (s == 0) return;
                __result = __result.Where(b => OwnerOf(b) == s);
            }
        }

        /// <summary>
        /// Safety net: while an order is applied, a repair of a building of another settlement is not enabled (the same on
        /// every PC: the owner table and the order's settlement are the same everywhere).
        /// </summary>
        [HarmonyPatch(typeof(ZX.Commands.Repair), nameof(ZX.Commands.Repair.IsEnabledFor))]
        private static class RepairEnabledPatch
        {
            [HarmonyPostfix]
            private static void Postfix(object __0, ref bool __result)
            {
                if (!__result || !Active || !ApplyingOrder || _context == 0 || !(__0 is DXEntity e)) return;
                if (OwnerOf(e) != _context) __result = false;
            }
        }

        /// <summary>The local player's settlement for the "repair all" button on screen (0 = no filter). Display only.</summary>
        private static int LocalRepairSettlement() =>
            !Active || ApplyingOrder ? 0 : SettlementOfPlayer(Net.Lockstep.LocalPlayer);

        private static readonly Func<Structure, bool> IsStructureToRepair =
            AccessTools.MethodDelegate<Func<Structure, bool>>(AccessTools.Method(typeof(ZXSystem_GameLevel), "IsStructureToRepair"));

        /// <summary>
        /// The "repair all" button's number and enabled state (ZXSystem_GameLevel.GetStructuresToRepairButtonState, run
        /// by the UI update): only the local player's own damaged buildings. Display only, no simulation state.
        /// </summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), "GetStructuresToRepairButtonState")]
        private static class RepairButtonStatePatch
        {
            // After Economy.UiMethodsPatch's prefix (normal priority), which loads the local player's own economy and
            // energy grid for this call: Repair.IsEnabledFor (can we pay, energy) must see our own settlement.
            [HarmonyPrefix, HarmonyPriority(Priority.Low)]
            private static bool Prefix(out bool anyAvailable, out int count)
            {
                anyAvailable = false;
                count = 0;
                int s = LocalRepairSettlement();
                if (s == 0) return true;
                ZX.Commands.Repair repair = ZX.Commands.ZXCommand.Get<ZX.Commands.Repair>();
                foreach (Structure item in ZXGame.get_Current().EntitiesOfType<Structure>())
                {
                    if (!IsStructureToRepair(item) || OwnerOf(item) != s) continue;
                    count++;
                    if (!anyAvailable && repair.IsEnabledFor(item)) anyAvailable = true;
                }
                return false;
            }
        }

        /// <summary>The tooltip's list of damaged buildings: only the local player's own. Display only.</summary>
        public static IEnumerable<Structure> TooltipStructuresToRepair(ZXSystem_GameLevel level)
        {
            int s = LocalRepairSettlement();
            IEnumerable<Structure> all = level.GetStructuresToRepair();
            return s == 0 ? all : all.Where(b => OwnerOf(b) == s);
        }

        /// <summary>The tooltip's "can any be repaired" check: only the local player's own. Display only.</summary>
        public static IEnumerable<Structure> TooltipStructuresToRepairAvailable(ZXSystem_GameLevel level)
        {
            int s = LocalRepairSettlement();
            IEnumerable<Structure> all = level.GetStructuresToRepairAvailable();
            return s == 0 ? all : all.Where(b => OwnerOf(b) == s);
        }

        /// <summary>
        /// The "repair all" tooltip (an anonymous method in ZXSystem_GameLevel, found by its IL: it calls
        /// GetStructuresToRepair and uses "NoNeedRepair"): its calls go to the two helpers above, so the tooltip counts
        /// only the local player's own buildings (the calls may be inlined, so they are rewritten in the caller).
        /// </summary>
        [HarmonyPatch]
        private static class RepairTooltipPatch
        {
            private static readonly System.Reflection.MethodInfo ToRepair =
                AccessTools.Method(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.GetStructuresToRepair));
            private static readonly System.Reflection.MethodInfo Available =
                AccessTools.Method(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.GetStructuresToRepairAvailable));

            private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                var found = new List<System.Reflection.MethodBase>();
                foreach (Type t in new[] { typeof(ZXSystem_GameLevel) }.Concat(typeof(ZXSystem_GameLevel).GetNestedTypes(AccessTools.all)))
                {
                    foreach (System.Reflection.MethodInfo m in t.GetMethods(AccessTools.allDeclared))
                    {
                        if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null) continue;
                        try
                        {
                            List<CodeInstruction> il = PatchProcessor.GetOriginalInstructions(m);
                            if (il.Any(ci => Equals(ci.operand, ToRepair)) && il.Any(ci => Equals(ci.operand, "NoNeedRepair"))) found.Add(m);
                        }
                        catch
                        {
                            // not readable: not ours
                        }
                    }
                }
                Log.Info("Settlements: repair-all tooltip method(s) found: " + found.Count + (found.Count == 1 ? "" : " (expected 1)"));
                return found;
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                foreach (CodeInstruction ins in instructions)
                {
                    if (ins.Calls(ToRepair)) { ins.opcode = System.Reflection.Emit.OpCodes.Call; ins.operand = AccessTools.Method(typeof(Settlements), nameof(TooltipStructuresToRepair)); }
                    else if (ins.Calls(Available)) { ins.opcode = System.Reflection.Emit.OpCodes.Call; ins.operand = AccessTools.Method(typeof(Settlements), nameof(TooltipStructuresToRepairAvailable)); }
                    yield return ins;
                }
            }
        }

        /// <summary>The local player selects only units and buildings of the own settlement (view only, per PC).</summary>
        [HarmonyPatch(typeof(CSelectable), nameof(CSelectable.Selected), MethodType.Setter)]
        private static class LocalSelectionPatch
        {
            [HarmonyPrefix]
            private static void Prefix(CSelectable __instance, ref bool value)
            {
                if (!value || !Active || ApplyingOrder || TestSelectAny) return;
                int own = SettlementOfPlayer(Net.Lockstep.LocalPlayer);
                if (own == 0 || (OwnerOf(__instance.Entity) == own && !Defeat.HasFallen(own))) return;
                // Someone else's unit or building (an ally's, an enemy's, a zombie; or anything for a spectator): view
                // only, so only on its own (2026-12-01). Orders never reach it: MayCommand refuses them on every PC.
                int others = CSelectable.AllSelected.Count - (CSelectable.AllSelected.Contains(__instance) ? 1 : 0);
                if (others > 0) { value = false; return; }
                ViewOnly = __instance.Entity as ZXEntity;
            }
        }

        /// <summary>The selection is someone else's entity (view only): the command panel shows no orders.</summary>
        public static ZXEntity ViewOnly;

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.UpdateCommands))]
        private static class ViewOnlyCommandsPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXSystem_GameLevel __instance)
            {
                ZXEntity v = ViewOnly;
                if (v == null) return;
                if (!Active || v.Disposed || v.get_CSelectable()?.Selected != true) { ViewOnly = null; return; }
                // Our own after all: the level start selects the game's first Command Center before the owners are known, so
                // a player's own Command Center was marked view only and stayed so while selected: every refresh of the
                // command panel (a hover over it, too) emptied the build menu until something else was selected (user,
                // 2026-12-04: "after opening and cancelling the mayor it worked again"; 2026-12-02 for the host).
                int own = SettlementOfPlayer(Net.Lockstep.LocalPlayer);
                if (own > 0 && OwnerOf(v) == own && !Defeat.HasFallen(own)) { ViewOnly = null; return; }
                try { __instance._CommandsControl?.Clear(); }
                catch (Exception ex) { Log.Error("Settlements: hiding the orders of a view-only selection failed", ex); }
            }
        }

        // ---------------- context ----------------

        [HarmonyPatch(typeof(DXGame), "AddEntityToList")]
        private static class AddEntityPatch
        {
            [HarmonyPostfix]
            private static void Postfix(DXEntity entity)
            {
                try { OnEntityAdded(entity); }
                catch (Exception ex) { Log.Error("Settlements: owner of a new entity", ex); }
            }
        }

        /// <summary>The entity whose own update runs now on this thread (zombie swarm targets).</summary>
        [ThreadStatic] public static DXEntity Updating;

        /// <summary>An entity's own update (production, training, building) works for its settlement.</summary>
        [HarmonyPatch(typeof(DXGame), "UpdateEntityIsolated")]
        private static class UpdateEntityPatch
        {
            [HarmonyPrefix]
            private static void Prefix(DXEntity entity, out int __state)
            {
                __state = _context;
                if (!Active) { if (Founding.Enabled) Updating = entity; return; } // They Hunger alone: swarm targets only
                Updating = entity;
                // No lock for decoration, effects and zombies (speed; zombies update on many threads at once).
                _context = entity is ZXEntity z && z._Team == ZXTeamType.Player ? OwnerOf(entity) : 0;
                if (_context > 0) { Economy.Ensure(_context); MayorParams.PointAtOwn(entity); }
            }

            [HarmonyFinalizer]
            private static void Finalizer(int __state) { _context = __state; Updating = null; }
        }

        /// <summary>Work queued for the next frame start (e.g. a Build order adds its building there) keeps its settlement.</summary>
        [HarmonyPatch(typeof(DXGame), nameof(DXGame.InvokeOnStartFrame))]
        private static class InvokeOnStartFramePatch
        {
            [HarmonyPrefix]
            private static void Prefix(ref Action a)
            {
                int settlement = _context;
                if (!Active || settlement == 0 || a == null) return;
                Action inner = a;
                a = () =>
                {
                    int previous = Swap(settlement);
                    try { inner(); }
                    finally { Swap(previous); }
                };
            }
        }
    }
}
