using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GameSystems;
using ZX.GUI;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's start (user, 2026-12-10): every settlement begins with one start unit near the middle of the map, no
    /// Command Center. The player walks it into a free stronghold (a grass area of the map, see FixedMapGame) and orders
    /// "Found Command Center": the Command Center stands in that stronghold, the unit is gone. The first settlement to
    /// found in a stronghold has it. The order goes through lockstep (InputCapture kind FoundHq), so every PC places the
    /// same Command Center at the same moment.
    ///
    /// A settlement has founded when it has a start cell (Settlements.StartCells, kept in the save's sidecar). Before
    /// that it has not fallen (Defeat), unless its start unit is dead.
    /// </summary>
    internal static class Founding
    {
        public const int MinStrongholdCells = 400;

        /// <summary>How far (cells) the Command Center keeps from trees and minerals when the stronghold allows it.</summary>
        private const int ResourceMargin = 6;

        /// <summary>The game is a They Hunger map game (also a resumed save of one).</summary>
        public static bool Enabled
        {
            get
            {
                ZXGameState g = ZXGameState.get_Current();
                return g != null && g.GameMode == ZXGameModeType.CustomLevel && (g.Name ?? "").StartsWith(Net.FixedMapGame.Title, StringComparison.Ordinal);
            }
        }

        /// <summary>Start units placed at the level load: cell and settlement (they get their settlement at the first frame start).</summary>
        private static readonly List<KeyValuePair<Point, int>> Planned = new List<KeyValuePair<Point, int>>();

        /// <summary>Settlements whose start unit died before founding (reported once).</summary>
        private static readonly HashSet<int> Lost = new HashSet<int>();

        private static bool _hinted, _testOrdered, _testSent;
        private static readonly Dictionary<int, int> TestRoom = new Dictionary<int, int>();

        public static void Reset()
        {
            Planned.Clear();
            Lost.Clear();
            TestRoom.Clear();
            _rooms = null;
            _roomsLevel = null;
            _hinted = false;
            _testOrdered = false;
            _testSent = false;
            _selectCc = null;
            _explored = false;
            _venom = null;
            _venomTarget = null;
            ZombieWallSight.Reset();
        }

        public static void Plan(Point cell, int settlement) => Planned.Add(new KeyValuePair<Point, int>(cell, settlement));

        /// <summary>Settlements.ProcessPending: the settlement of a start unit placed at the level load (0 = not one).</summary>
        public static int PlannedOwner(DXEntity e)
        {
            if (!(e is Unit) || Planned.Count == 0) return 0;
            int best = -1;
            long bestD = 5; // within 2 cells
            for (int i = 0; i < Planned.Count; i++)
            {
                long dx = e.Cell.X - Planned[i].Key.X, dy = e.Cell.Y - Planned[i].Key.Y;
                long d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = i; }
            }
            if (best < 0) return 0;
            int s = Planned[best].Value;
            Planned.RemoveAt(best);
            return s;
        }

        // ---------------- settlements (also a game of one: settlement 1, no owner table) ----------------

        private static int Count => Settlements.Active ? Settlements.Count : 1;

        public static int SettlementOf(int player) => Settlements.Active ? Settlements.SettlementOfPlayer(player) : 1;

        private static int OwnerOf(DXEntity e) =>
            Settlements.Active ? Settlements.OwnerOf(e) : e is ZXEntity z && z.Team == ZXTeamType.Player ? 1 : 0;

        public static bool Founded(int s)
        {
            if (Settlements.Active) return s >= 1 && s <= Settlements.StartCells.Count && Settlements.StartCells[s - 1] != Point.Empty;
            return DXGame.Current.EntitiesOfType(typeof(CommandCenter)).Any(e => !e.Disposed);
        }

        /// <summary>Still to found: a They Hunger game, no Command Center yet, not fallen, the start unit alive.</summary>
        public static bool Waiting(int s) => Enabled && !Founded(s) && !Defeat.HasFallen(s) && StartUnit(s) != null;

        /// <summary>The settlement's start unit (its living unit with the lowest ID) while it has not founded.</summary>
        public static Unit StartUnit(int s)
        {
            Unit best = null;
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Unit)))
            {
                if (!(e is Unit u) || u.Disposed || !(u.get_CLife()?.IsAlive ?? false) || OwnerOf(u) != s) continue;
                if (best == null || u.ID < best.ID) best = u;
            }
            return best;
        }

        // ---------------- strongholds ----------------

        private sealed class RoomMap
        {
            public int[,] Index;
            public List<List<Point>> Cells;
            public List<PointF> Centres;
            public DXLevel Level;
            public ZXMapDrawer Drawer;
            public bool[,] Corridors;
        }

        private static RoomMap _rooms;
        private static DXLevel _roomsLevel;

        private static RoomMap Rooms()
        {
            DXLevel level = DXLevel.Current;
            if (_rooms != null && ReferenceEquals(_roomsLevel, level)) return _rooms;
            ZXMapDrawer drawer = (level?.Extension as ZXLevelExtension)?.MapDrawer;
            if (level == null || drawer == null) return null;
            List<List<Point>> cells = Net.FixedMapGame.Strongholds(level, drawer);
            var index = new int[level.NCells, level.NCells];
            for (int x = 0; x < level.NCells; x++)
                for (int y = 0; y < level.NCells; y++)
                    index[x, y] = -1;
            for (int i = 0; i < cells.Count; i++)
                if (cells[i].Count >= MinStrongholdCells)
                    foreach (Point p in cells[i]) index[p.X, p.Y] = i;
            _rooms = new RoomMap { Index = index, Cells = cells, Centres = cells.Select(Net.FixedMapGame.Centre).ToList(), Level = level, Drawer = drawer, Corridors = Net.FixedMapGame.Corridors(level, drawer) };
            _roomsLevel = level;
            return _rooms;
        }

        /// <summary>
        /// Log aid: the cells around <paramref name="centre"/>, a row per y. R a free cell of stronghold <paramref name="room"/>,
        /// x one of its cells with a map object, r another stronghold's cell, C corridor, # anything else; W a wall
        /// (Structure), E another entity, lower case when the grid does not let a building stand there.
        /// </summary>
        internal static string CellMap(Point centre, int radius, int room)
        {
            RoomMap r = Rooms();
            if (r == null) return "";
            int n = r.Index.GetLength(0);
            var sb = new System.Text.StringBuilder();
            for (int y = centre.Y - radius; y <= centre.Y + radius; y++)
            {
                sb.Append(" | y").Append(y).Append(' ');
                for (int x = centre.X - radius; x <= centre.X + radius; x++)
                {
                    if (x < 0 || y < 0 || x >= n || y >= n) { sb.Append(' '); continue; }
                    var p = new Point(x, y);
                    char c = r.Index[x, y] == room ? (r.Drawer.LayerObjects[x, y] == ZXMapLayerObjectType.None ? 'R' : 'X')
                           : r.Index[x, y] >= 0 ? 'Q' : r.Corridors[x, y] ? 'C' : '#';
                    var at = DXWorldGrid.EntitiesAtCell(x, y, uint.MaxValue);
                    if (at.Count > 0) c = at.Any(e => e is ZX.Entities.Structure) ? 'W' : 'E';
                    if (!DXWorldGrid.IsCellAvailable(p, (uint)ZXBlockMask.All)) c = char.ToLowerInvariant(c);
                    sb.Append(c);
                }
            }
            return "x from " + (centre.X - radius) + sb;
        }

        /// <summary>The strongholds (room numbers, ascending) where settlement <paramref name="s"/> has a Command Center.</summary>
        internal static List<int> StrongholdsOf(int s)
        {
            var rooms = new List<int>(1);
            RoomMap r = Rooms();
            if (r == null || s <= 0) return rooms;
            HashSet<DXEntity> ccs = DXGame.Current.EntitiesOfTypeSet<CommandCenter>();
            if (ccs == null) return rooms;
            foreach (DXEntity e in ccs)
            {
                if (!(e is CommandCenter cc) || cc.Disposed || OwnerOf(cc) != s) continue;
                int room = RoomAt(r, cc.Cell);
                if (room >= 0 && !rooms.Contains(room)) rooms.Add(room);
            }
            rooms.Sort();
            return rooms;
        }

        /// <summary>The cells of a stronghold (a fixed order).</summary>
        internal static List<Point> StrongholdCells(int room) => Rooms()?.Cells[room] ?? new List<Point>();

        /// <summary>How far from a stronghold's entrance cells a wall counts as blocking the entrance.</summary>
        public const int EntranceReach = 3;
        private static readonly object EntranceGate = new object();
        private static bool[,] _nearEntrance;
        private static DXLevel _nearEntranceLevel;

        /// <summary>
        /// A cell within <see cref="EntranceReach"/> of a stronghold entrance (its cells next to a corridor). Any thread;
        /// worked out once per level.
        /// </summary>
        internal static bool NearEntrance(Point p)
        {
            bool[,] near = _nearEntrance;
            if (near == null || !ReferenceEquals(_nearEntranceLevel, DXLevel.Current))
            {
                lock (EntranceGate)
                {
                    if (_nearEntrance == null || !ReferenceEquals(_nearEntranceLevel, DXLevel.Current))
                    {
                        RoomMap r = Rooms();
                        if (r == null) return false;
                        int n = r.Index.GetLength(0);
                        var mask = new bool[n, n];
                        for (int room = 0; room < r.Cells.Count; room++)
                        {
                            if (r.Cells[room].Count < MinStrongholdCells) continue;
                            foreach (Point e in Net.FixedMapGame.EntranceCells(r.Drawer, r.Corridors, r.Cells[room]))
                                for (int x = Math.Max(0, e.X - EntranceReach); x <= Math.Min(n - 1, e.X + EntranceReach); x++)
                                    for (int y = Math.Max(0, e.Y - EntranceReach); y <= Math.Min(n - 1, e.Y + EntranceReach); y++)
                                        mask[x, y] = true;
                        }
                        _nearEntrance = mask;
                        _nearEntranceLevel = r.Level;
                    }
                    near = _nearEntrance;
                }
            }
            return p.X >= 0 && p.Y >= 0 && p.X < near.GetLength(0) && p.Y < near.GetLength(1) && near[p.X, p.Y];
        }

        /// <summary>The entrance cells of the stronghold a cell belongs to (empty: none).</summary>
        internal static List<Point> EntranceCellsOf(Point inside)
        {
            RoomMap r = Rooms();
            int room = r == null ? -1 : RoomAt(r, inside);
            return room < 0 ? new List<Point>() : Net.FixedMapGame.EntranceCells(r.Drawer, r.Corridors, r.Cells[room]);
        }

        /// <summary>The stronghold a cell belongs to (-1 = none).</summary>
        internal static int StrongholdAt(Point p) { RoomMap r = Rooms(); return r == null ? -1 : RoomAt(r, p); }

        private static int RoomAt(RoomMap r, Point p) =>
            p.X >= 0 && p.Y >= 0 && p.X < r.Index.GetLength(0) && p.Y < r.Index.GetLength(1) ? r.Index[p.X, p.Y] : -1;

        /// <summary>The settlement that has a Command Center in the stronghold (0 = free).</summary>
        private static int TakenBy(RoomMap r, int room)
        {
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OrderBy(e => e.ID))
                if (!e.Disposed && RoomAt(r, e.Cell) == room) return Math.Max(1, OwnerOf(e));
            return 0;
        }

        /// <summary>
        /// Where the Command Center and a ring of one free cell fit, as far from the stronghold's entrances as the room
        /// allows (user, 2026-12-10: "not in the entrance, as far from it as possible"): the most steps inside the room
        /// from any entrance cell to the nearest cell of the Command Center. Ties: nearest the room's middle.
        /// First, though, it keeps up to ResourceMargin cells away from trees and minerals (user, 2026-12-10: the Command
        /// Center must not take the place of a sawmill or a quarry): the farthest such distance the room allows wins.
        /// </summary>
        private static Point? Spot(RoomMap r, int room, DXEntity cc)
        {
            List<Point> cells = r.Cells[room];
            var inRoom = new HashSet<Point>(cells);
            // Steps from the entrances, inside the room (4-connected).
            var steps = new Dictionary<Point, int>();
            var queue = new Queue<Point>();
            foreach (Point e in Net.FixedMapGame.EntranceCells(r.Drawer, r.Corridors, cells)) { steps[e] = 0; queue.Enqueue(e); }
            while (queue.Count > 0)
            {
                Point p = queue.Dequeue();
                int d = steps[p] + 1;
                foreach (var q in new[] { new Point(p.X + 1, p.Y), new Point(p.X - 1, p.Y), new Point(p.X, p.Y + 1), new Point(p.X, p.Y - 1) })
                    if (inRoom.Contains(q) && !steps.ContainsKey(q)) { steps[q] = d; queue.Enqueue(q); }
            }
            // Chebyshev distance to the nearest tree or mineral cell, around the room only.
            int n = r.Level.NCells;
            Rectangle box = Rectangle.FromLTRB(cells.Min(p => p.X) - ResourceMargin - 1, cells.Min(p => p.Y) - ResourceMargin - 1,
                                               cells.Max(p => p.X) + ResourceMargin + 2, cells.Max(p => p.Y) + ResourceMargin + 2);
            box.Intersect(new Rectangle(0, 0, n, n));
            var resDist = new int[box.Width, box.Height];
            var resQueue = new Queue<Point>();
            for (int x = box.Left; x < box.Right; x++)
                for (int y = box.Top; y < box.Bottom; y++)
                {
                    ZXMapLayerObjectType o = r.Drawer.LayerObjects[x, y];
                    bool resource = o == ZXMapLayerObjectType.Tree || o == ZXMapLayerObjectType.MineralGold
                                    || o == ZXMapLayerObjectType.MineralStone || o == ZXMapLayerObjectType.MineralIron;
                    resDist[x - box.X, y - box.Y] = resource ? 0 : int.MaxValue;
                    if (resource) resQueue.Enqueue(new Point(x, y));
                }
            // The oil source (Net.FixedMapGame.PlaceOil) counts too: it is the oil platform's place.
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(OilSource)).OrderBy(e => e.ID))
            {
                Rectangle a = e.CellArea;
                for (int x = a.Left; x < a.Right; x++)
                    for (int y = a.Top; y < a.Bottom; y++)
                        if (box.Contains(x, y) && resDist[x - box.X, y - box.Y] != 0) { resDist[x - box.X, y - box.Y] = 0; resQueue.Enqueue(new Point(x, y)); }
            }
            while (resQueue.Count > 0)
            {
                Point p = resQueue.Dequeue();
                int d = resDist[p.X - box.X, p.Y - box.Y] + 1;
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int x = p.X + dx, y = p.Y + dy;
                        if (!box.Contains(x, y) || resDist[x - box.X, y - box.Y] <= d) continue;
                        resDist[x - box.X, y - box.Y] = d;
                        resQueue.Enqueue(new Point(x, y));
                    }
            }
            PointF c = r.Centres[room];
            Point? best = null;
            int bestSteps = -1, bestFree = -1;
            float bestCentre = float.MaxValue;
            foreach (Point p in cells)
            {
                cc.Cell = p;
                Rectangle area = cc.CellArea;
                Rectangle a = area;
                a.Inflate(1, 1);
                bool fits = true;
                for (int x = a.Left; x < a.Right && fits; x++)
                    for (int y = a.Top; y < a.Bottom && fits; y++)
                    {
                        var q = new Point(x, y);
                        fits = inRoom.Contains(q) && DXWorldGrid.IsCellAvailable(q, (uint)ZXBlockMask.All);
                    }
                if (!fits) continue;
                int near = int.MaxValue;
                for (int x = area.Left; x < area.Right; x++)
                    for (int y = area.Top; y < area.Bottom; y++)
                        near = Math.Min(near, steps.TryGetValue(new Point(x, y), out int s) ? s : 0);
                int free = ResourceMargin;
                for (int x = area.Left; x < area.Right; x++)
                    for (int y = area.Top; y < area.Bottom; y++)
                        if (box.Contains(x, y)) free = Math.Min(free, resDist[x - box.X, y - box.Y]);
                float centre = (p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y);
                if (free > bestFree || (free == bestFree && (near > bestSteps || (near == bestSteps && centre < bestCentre))))
                {
                    best = p;
                    bestFree = free;
                    bestSteps = near;
                    bestCentre = centre;
                }
            }
            if (best.HasValue) Log.Info("Founding: Command Center spot " + best.Value + " is " + bestSteps + " steps from the nearest entrance, "
                                        + bestFree + " cells from trees, minerals and oil");
            return best;
        }

        // ---------------- the order ----------------

        /// <summary>UI: the local player orders the start unit to found the Command Center where it stands.</summary>
        public static void Submit(ulong unit)
        {
            Net.Lockstep.SubmitLocal(new InputCapture.InputEvent { Kind = InputCapture.Kind.FoundHq, ObjEntity = unit });
            Log.Info("Founding: order sent for unit #" + unit);
        }

        /// <summary>Lockstep order (every PC, frame start).</summary>
        public static void Apply(int player, ulong unitId)
        {
            int s = SettlementOf(player);
            int own = SettlementOf(Net.Lockstep.LocalPlayer);
            void Tell(string text) { if (own == s) Message(text, Color.Orange); }
            if (!Enabled || s <= 0) return;
            if (Founded(s) || Defeat.HasFallen(s)) { Log.Info("Founding: settlement " + s + " has already founded (or fallen)"); return; }
            if (!(DXGame.Current.GetEntityByID(unitId) is Unit unit) || unit.Disposed || !(unit.get_CLife()?.IsAlive ?? false) || OwnerOf(unit) != s)
            {
                Log.Info("Founding: unit #" + unitId + " of settlement " + s + " cannot found (gone, or not its own)");
                return;
            }
            RoomMap r = Rooms();
            if (r == null) { Log.Error("Founding: the map has no terrain layer"); return; }
            int room = RoomAt(r, unit.Cell);
            if (room < 0)
            {
                Log.Info("Founding: settlement " + s + "'s unit at " + unit.Cell + " is not in a stronghold");
                Tell("먼저 유닛을 명당(풀밭)으로 데려가세요.");
                return;
            }
            int taken = TakenBy(r, room);
            if (taken > 0)
            {
                Log.Info("Founding: the stronghold at " + Point.Round(r.Centres[room]) + " is settlement " + taken + "'s");
                Tell("이 명당에는 이미 본부가 있습니다. 비어 있는 명당을 찾으세요.");
                return;
            }
            CommandCenter cc;
            SimRandom.EnterLevelLoad(); // simulation scope: seeded IDs for the new Command Center
            int backContext = Settlements.Active ? Settlements.Swap(s) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                cc = (CommandCenter)EntityTemplates.Buildings.get_CommandCenter().CreateInstance();
                Point? spot = Spot(r, room, cc);
                if (!spot.HasValue)
                {
                    Log.Info("Founding: no room for a Command Center in the stronghold at " + Point.Round(r.Centres[room]));
                    Tell("이 명당에는 본부를 지을 빈자리가 없습니다.");
                    return;
                }
                cc.Cell = spot.Value;
                cc.AddToScene(); // made for the settlement (Settlements context)
                unit.Dispose();
                StartKit.Give(cc, s); // 300 gold and 6 rangers (user 2026-12-11)
            }
            finally
            {
                if (Settlements.Active) { Settlements.Swap(backContext); Economy.Ensure(backEconomy); }
                SimRandom.ExitLevelLoad();
            }
            if (Settlements.Active) Settlements.SetStart(s, cc.Cell);
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            // The game's own "current" Command Center (zombies, colonists, energy) was none until now.
            if (level != null && (level.CurrentCommandCenter == null || level.CurrentCommandCenter.Disposed)) level.CurrentCommandCenter = cc;
            Log.Info("Founding: settlement " + s + " founded its Command Center #" + cc.ID + " at " + cc.Cell + " in the stronghold of " + r.Cells[room].Count
                     + " cells around " + Point.Round(r.Centres[room]) + " at tick " + DeterministicClock.Ticks + " (unit #" + unitId + " is gone); " + Settlements.Summary());
            if (own == s)
            {
                Message("본부를 건설했습니다: 이 명당은 이제 내 것입니다.", Color.YellowGreen);
                try { level?.CenterCameraAtCell(cc.Cell, 30); } catch { }
                _selectCc = cc; // selected by the UI (Frame), after the order's own selection is back
            }
            else if (own > 0) Message(s + "번 정착지가 본부를 건설했습니다.", Color.LightGray);
        }

        private static void Message(string text, Color color)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, color, 6000); } catch { }
        }

        // ---------------- frame start and logic tick ----------------

        /// <summary>Frame start (every PC, between ticks): a settlement whose start unit died before founding has fallen.</summary>
        public static void OnFrameStart()
        {
            if (!Enabled || !DeterminismTest.LevelReady) return;
            // Between a reload's start (tables of the next game, empty) and its level: the old level must not lose for it
            // (2026-12-11: a resync made both start units "die", ended the game and deleted the save being loaded).
            if (Settlements.AwaitingLoad) return;
            if (!_explored) ExploreAll();
            ZombieWallSight.Prepare();
            if (DeterministicClock.Ticks < 15) return; // the game sets its own camera when it starts to run
            Hint();
            if (DeterministicClock.Ticks < 60) return; // the start units have their settlement by then
            for (int s = 1; s <= Count; s++)
            {
                if (Lost.Contains(s) || Founded(s) || Defeat.HasFallen(s) || StartUnit(s) != null) continue;
                Lost.Add(s);
                Log.Info("Founding: settlement " + s + "'s start unit died before it founded a Command Center (tick " + DeterministicClock.Ticks + ")");
                // The game's lose path: Defeat marks the settlement fallen, or the game ends when none is left.
                DXGame.Current.InvokeOnStartFrame(() => ZXSystem_GameLevel.get_Current()?.EndGame(false));
            }
        }

        private static bool _explored;

        /// <summary>
        /// The whole map starts explored (user, 2026-12-10): in the dark the players see the terrain and can pick a
        /// stronghold. Only "explored" (SysMiniMapUpdater.LayerFog); what is watched now (units, buildings) stays as it is.
        /// Every PC at the same frame start; a resumed save keeps its own (explored) layer.
        /// </summary>
        private static void ExploreAll()
        {
            _explored = true;
            try
            {
                ZX.Systems.SysMiniMapUpdater map = DXSystem.Get<ZX.Systems.SysMiniMapUpdater>();
                int[] fog = map?.LayerFog;
                if (fog == null) { Log.Info("Founding: no fog layer to explore"); return; }
                int n = 0;
                for (int i = 0; i < fog.Length; i++)
                    if (fog[i] != 0) { fog[i] = 0; n++; }
                map.LayerFogUpdated = true;
                Log.Info("Founding: the map is explored (" + n + " of " + fog.Length + " cells were dark)");
            }
            catch (Exception ex) { Log.Error("Founding: exploring the map failed", ex); }
        }

        /// <summary>UI, once: the camera to the own start unit, selected, and what to do.</summary>
        private static void Hint()
        {
            if (_hinted) return;
            int own = SettlementOf(Net.Lockstep.LocalPlayer);
            if (own <= 0 || Founded(own)) { _hinted = true; return; }
            Unit unit = StartUnit(own);
            if (unit == null) return; // not assigned yet
            _hinted = true;
            try
            {
                ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
                level?.CenterCameraAtCell(unit.Cell, 30);
                CSelectable.UnSelectAll();
                CSelectable sel = unit.get_CSelectable();
                if (sel != null) sel.Selected = true;
                Message("유닛을 비어 있는 명당(풀밭)으로 데려간 뒤 \"본부 건설\"을 누르세요.", Color.Gold);
                Log.Info("Founding: settlement " + own + "'s start unit #" + unit.ID + " at " + unit.Cell + " selected; camera " + level?.Scene.CameraArea);
            }
            catch (Exception ex) { Log.Error("Founding: start hint failed", ex); }
        }

        /// <summary>Test (TestFoundHqAtTick, logic tick, every PC): each start unit walks to a stronghold near it (settlement s: the s-th nearest).</summary>
        public static void OnTickEnd(long tick)
        {
            int killAt = DeterminismTest.CurrentConfig?.TestKillStartUnitAtTick ?? 0;
            if (killAt > 0 && tick == killAt && Enabled && !Founded(Count) && StartUnit(Count) is Unit victim)
            {
                Log.Info("Founding: test kills settlement " + Count + "'s start unit #" + victim.ID + " at tick " + tick);
                victim.get_CLife()?.AddDamage(10000000, false, default(ZXDamageType));
            }
            if (Enabled) ZombieBase.OnTickEnd(tick);
            if (Enabled) GameEnd.OnTickEnd(tick);
            if (Enabled) { WallRules.OnTickEnd(tick); WallRules.Test(tick); }
            int houseAt = DeterminismTest.CurrentConfig?.TestHouseUpgradeAtTick ?? 0;
            if (Enabled && houseAt > 0 && tick == houseAt + 250) UnusedContent.Test(tick);
            if (Enabled) BuildingLevels.OnTickEnd(tick, DeterminismTest.CurrentConfig?.TestHouseUpgradeAtTick ?? 0);
            if (Enabled && tick == (DeterminismTest.CurrentConfig?.TestFarmAtTick ?? 0))
                FarmFood.Test(DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OfType<CommandCenter>().Where(c => !c.Disposed && OwnerOf(c) == 1).Select(c => c.Cell).DefaultIfEmpty(new Point(256, 256)).First());
            if (Enabled && tick == (DeterminismTest.CurrentConfig?.TestStrongholdBuildAtTick ?? 0)) StrongholdEnergy.Test();
            int venomAt = DeterminismTest.CurrentConfig?.TestVenomWallAtTick ?? 0;
            if (venomAt > 0 && Enabled)
            {
                if (tick == venomAt) TestVenom();
                else if (_venomTarget != null && tick > venomAt && (tick - venomAt) % 150 == 0 && tick - venomAt <= 3600)
                    Log.Info("Founding: venom test at tick " + tick + ": tent life " + (_venomTarget as ZXEntity)?.get_CLife()?.Life + (_venomTarget.Disposed ? " (gone)" : "")
                             + ", venom " + (_venom == null || _venom.Disposed ? "gone" : "at " + _venom.Cell + " range " + (_venom as ZXEntity)?.CurrentAttackRange)
                             + ", spit refused " + ZombieWallSight.Blocked + " time(s)" + VenomDiagnosis());
            }
            int at = DeterminismTest.CurrentConfig?.TestFoundHqAtTick ?? 0;
            if (at <= 0 || tick != at || _testOrdered || !Enabled) return;
            _testOrdered = true;
            RoomMap r = Rooms();
            if (r == null) return;
            var travel = ZXCommand.Get<ZX.Commands.Travel>();
            for (int s = 1; s <= Count; s++)
            {
                Unit u = StartUnit(s);
                if (u == null || Founded(s)) continue;
                List<int> near = Enumerable.Range(0, r.Cells.Count).Where(i => r.Cells[i].Count >= MinStrongholdCells)
                    .OrderBy(i => Dist(r.Centres[i], u.Cell)).ThenBy(i => i).ToList();
                if (near.Count == 0) continue;
                int room = near[Math.Min(s - 1 + (DeterminismTest.CurrentConfig?.TestFoundHqSkip ?? 0), near.Count - 1)];
                PointF c = r.Centres[room];
                Point target = r.Cells[room].OrderBy(p => Dist(c, p)).ThenBy(p => p.X).ThenBy(p => p.Y)
                    .FirstOrDefault(p => DXWorldGrid.IsCellAvailable(p, (uint)ZXBlockMask.All));
                TestRoom[s] = room;
                travel?.Execute(u, new ZXCommandTarget(new PointF(target.X + 0.5f, target.Y + 0.5f)));
                Log.Info("Founding: test sends settlement " + s + "'s unit #" + u.ID + " from " + u.Cell + " to the stronghold around " + Point.Round(c) + " (" + target + ")");
            }
        }

        private static DXEntity _venomTarget;
        private static DXEntity _venom;

        /// <summary>Test (TestVenomWallAtTick, logic tick, every PC): a tent in a stronghold and a Venom in the corridor behind its rock wall, far from the entrances.</summary>
        private static void TestVenom()
        {
            RoomMap r = Rooms();
            CommandCenter cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OfType<CommandCenter>().Where(c => !c.Disposed && OwnerOf(c) == 1).OrderBy(c => c.ID).FirstOrDefault();
            if (r == null || cc == null) { Log.Info("Founding: venom test: no Command Center of settlement 1"); return; }
            bool[,] rock = ZombieWallSight.RockCells(r.Level, r.Drawer);
            // A tent inside a stronghold against its rock wall, the Venom in the corridor right behind that rock, both as far
            // from the stronghold's entrances as the map allows (any stronghold: the spit has to be the only way to reach it).
            DXEntity tent = EntityTemplates.Buildings.get_TentHouse().CreateInstance();
            Point? tentAt = null, venomAt = null;
            double bestD = 0; int bestDoor = -1;
            for (int room = 0; room < r.Cells.Count; room++)
            {
                if (r.Cells[room].Count < MinStrongholdCells) continue;
                var inRoom = new HashSet<Point>(r.Cells[room]);
                List<Point> doors = Net.FixedMapGame.EntranceCells(r.Drawer, r.Corridors, r.Cells[room]);
                int DoorDistance(int x, int y) => doors.Count == 0 ? 999 : doors.Min(d => Math.Max(Math.Abs(d.X - x), Math.Abs(d.Y - y)));
                foreach (Point p in r.Cells[room])
                {
                    tent.Cell = p;
                    Rectangle a = tent.CellArea;
                    bool fits = true;
                    for (int x = a.Left; x < a.Right && fits; x++)
                        for (int y = a.Top; y < a.Bottom && fits; y++)
                            fits = inRoom.Contains(new Point(x, y)) && DXWorldGrid.IsCellAvailable(new Point(x, y), (uint)ZXBlockMask.All);
                    if (!fits) continue;
                    int tentDoor = DoorDistance(p.X, p.Y);
                    if (tentDoor < bestDoor) continue;
                    PointF centre = new PointF(a.X + a.Width / 2f, a.Y + a.Height / 2f);
                    for (int x = p.X - 6; x <= p.X + 6; x++)
                        for (int y = p.Y - 6; y <= p.Y + 6; y++)
                        {
                            if (x < 0 || y < 0 || x >= r.Corridors.GetLength(0) || y >= r.Corridors.GetLength(1) || !r.Corridors[x, y]) continue;
                            var q = new PointF(x + 0.5f, y + 0.5f);
                            double d = Math.Sqrt((q.X - centre.X) * (q.X - centre.X) + (q.Y - centre.Y) * (q.Y - centre.Y));
                            if (d < 2.5 || d > 4.5 || ZombieWallSight.ClearOfRock(rock, q, centre)) continue;
                            if (!DXWorldGrid.IsCellAvailable(new Point(x, y), (uint)ZXBlockMask.All)) continue;
                            if (DeterminismTest.CurrentConfig?.TestVenomGap == true && !DXWorldGrid.IsPointVisibleFrom(q, centre, 2u)) continue; // a gap the game itself leaves open
                            int door = Math.Min(tentDoor, DoorDistance(x, y));
                            if (door < bestDoor || (door == bestDoor && d >= bestD - 0.001)) continue;
                            tentAt = p; venomAt = new Point(x, y); bestD = d; bestDoor = door;
                        }
                }
            }
            if (!tentAt.HasValue) { Log.Info("Founding: venom test: no wall spot found in any stronghold"); return; }
            tent.Cell = tentAt.Value;
            DXEntity venom = EntityTemplates.Zombies.get_ZombieVenom().CreateInstance();
            venom.Cell = venomAt.Value;
            _venom = venom;
            _venomTarget = tent;
            DXGame.Current.InvokeOnStartFrame(() => { tent.AddToScene(); venom.AddToScene(); });
            Log.Info("Founding: venom test: tent #" + tent.ID + " at " + tent.Cell + ", Venom #" + venom.ID + " at " + venom.Cell + " behind rock, "
                     + bestD.ToString("0.0") + " cells apart, " + bestDoor + " cells from an entrance; wall sight " + (DeterminismTest.CurrentConfig?.TestNoWallSight == true ? "off" : "on"));
        }

        private static string VenomDiagnosis()
        {
            if (!(_venom is ZXEntity v) || !(_venomTarget is ZXEntity t) || v.Disposed || t.Disposed) return "";
            return " [in range " + v.IsEntityInAttackRange(t) + ", game sight " + DXWorldGrid.IsPointVisibleFrom(v.Position, t.Position, 2u)
                   + ", clear of rock " + ZombieWallSight.ClearOfRock(ZombieWallSight.RockCells(Rooms().Level, Rooms().Drawer), v.Position, t.Position)
                   + ", enemy " + ((v.GetEnemyMask() & t.BodyCategoryMask) != 0) + ", owner " + OwnerOf(t) + "]";
        }

        private static double Dist(PointF a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        /// <summary>Test, UI: the own unit has reached its stronghold: the order, as the button sends it.</summary>
        private static void TestSend()
        {
            if (_testSent || !_testOrdered) return;
            int own = SettlementOf(Net.Lockstep.LocalPlayer);
            if (own <= 0 || !TestRoom.TryGetValue(own, out int room) || Founded(own)) return;
            Unit u = StartUnit(own);
            RoomMap r = Rooms();
            if (u == null || r == null || RoomAt(r, u.Cell) != room) return;
            _testSent = true;
            Log.Info("Founding: test unit #" + u.ID + " reached its stronghold at " + u.Cell + " (tick " + DeterministicClock.Ticks + ")");
            Submit(u.ID);
        }

        // ---------------- the button (UI only) ----------------

        private static CommandCenter _selectCc;
        private static ZXButtonScreen _button;
        private static DXObject _parent;
        private static ulong _shownFor;
        private static int _frame;

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class ButtonPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { Frame(); }
                catch (Exception ex) { Log.Error("Founding: button failed", ex); Remove(); }
            }
        }

        private static void Frame()
        {
            if (++_frame % 6 != 0) return;
            if (!Enabled) { if (_button != null) Remove(); return; }
            TestSend();
            CommandCenter select = _selectCc;
            _selectCc = null;
            if (select != null && !select.Disposed && select.get_CSelectable() != null)
            {
                CSelectable.UnSelectAll();
                select.get_CSelectable().Selected = true;
            }
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            DXObject gui = level?._OGUI;
            int own = SettlementOf(Net.Lockstep.LocalPlayer);
            ulong show = 0;
            if (gui != null && DeterminismTest.LevelReady && own > 0 && !Founded(own) && !Defeat.HasFallen(own)
                && CSelectable.get_CurrentEntitySelected() is Unit u && !u.Disposed && OwnerOf(u) == own)
                show = u.ID;
            if (show == _shownFor && (show == 0 || ReferenceEquals(_parent, gui))) return;
            Remove();
            _shownFor = show;
            if (show == 0) return;
            float unitSize = DXScene.ScreenVirtualUnit;
            ulong id = show;
            _button = new ZXButtonScreen("본부 건설")
            {
                TextRenderer = TextTemplates.Interface.get_ButtonGreen(),
                Height = unitSize * 24f,
                Width = unitSize * 150f,
            };
            _button.Update();
            _button.Location = new PointF(gui.Width * 0.5f - _button.Width / 2f, gui.Height - unitSize * 250f);
            _button.Activated += _ =>
            {
                try { Submit(id); }
                catch (Exception ex) { Log.Error("Founding: sending the order failed", ex); }
            };
            gui.AddObject(_button);
            _parent = gui;
        }

        private static void Remove()
        {
            try { _button?.RemoveFromParent(); } catch { }
            _button = null;
            _parent = null;
            _shownFor = 0;
        }
    }
}
