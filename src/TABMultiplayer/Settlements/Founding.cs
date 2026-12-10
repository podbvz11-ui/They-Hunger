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
            _rooms = new RoomMap { Index = index, Cells = cells, Centres = cells.Select(Net.FixedMapGame.Centre).ToList() };
            _roomsLevel = level;
            return _rooms;
        }

        private static int RoomAt(RoomMap r, Point p) =>
            p.X >= 0 && p.Y >= 0 && p.X < r.Index.GetLength(0) && p.Y < r.Index.GetLength(1) ? r.Index[p.X, p.Y] : -1;

        /// <summary>The settlement that has a Command Center in the stronghold (0 = free).</summary>
        private static int TakenBy(RoomMap r, int room)
        {
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OrderBy(e => e.ID))
                if (!e.Disposed && RoomAt(r, e.Cell) == room) return Math.Max(1, OwnerOf(e));
            return 0;
        }

        /// <summary>The free spot nearest the stronghold's middle where the Command Center and a ring of one cell fit.</summary>
        private static Point? Spot(RoomMap r, int room, DXEntity cc)
        {
            var inRoom = new HashSet<Point>(r.Cells[room]);
            PointF c = r.Centres[room];
            foreach (Point p in r.Cells[room].OrderBy(p => (p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y)).ThenBy(p => p.X).ThenBy(p => p.Y))
            {
                cc.Cell = p;
                Rectangle a = cc.CellArea;
                a.Inflate(1, 1);
                bool fits = true;
                for (int x = a.Left; x < a.Right && fits; x++)
                    for (int y = a.Top; y < a.Bottom && fits; y++)
                    {
                        var q = new Point(x, y);
                        fits = inRoom.Contains(q) && DXWorldGrid.IsCellAvailable(q, (uint)ZXBlockMask.All);
                    }
                if (fits) return p;
            }
            return null;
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
                Tell("Lead your unit into a stronghold (a grass area) first.");
                return;
            }
            int taken = TakenBy(r, room);
            if (taken > 0)
            {
                Log.Info("Founding: the stronghold at " + Point.Round(r.Centres[room]) + " is settlement " + taken + "'s");
                Tell("This stronghold already has a Command Center. Find a free one.");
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
                    Tell("There is no free space for a Command Center in this stronghold.");
                    return;
                }
                cc.Cell = spot.Value;
                cc.AddToScene(); // made for the settlement (Settlements context)
                unit.Dispose();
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
                Message("Command Center founded: this stronghold is yours.", Color.YellowGreen);
                try { level?.CenterCameraAtCell(cc.Cell, 30); } catch { }
                _selectCc = cc; // selected by the UI (Frame), after the order's own selection is back
            }
            else if (own > 0) Message("Settlement " + s + " founded its Command Center.", Color.LightGray);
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
                Message("Lead your unit into a free stronghold (a grass area), then press \"Found Command Center\".", Color.Gold);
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
                int room = near[Math.Min(s - 1, near.Count - 1)];
                PointF c = r.Centres[room];
                Point target = r.Cells[room].OrderBy(p => Dist(c, p)).ThenBy(p => p.X).ThenBy(p => p.Y)
                    .FirstOrDefault(p => DXWorldGrid.IsCellAvailable(p, (uint)ZXBlockMask.All));
                TestRoom[s] = room;
                travel?.Execute(u, new ZXCommandTarget(new PointF(target.X + 0.5f, target.Y + 0.5f)));
                Log.Info("Founding: test sends settlement " + s + "'s unit #" + u.ID + " from " + u.Cell + " to the stronghold around " + Point.Round(c) + " (" + target + ")");
            }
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
            _button = new ZXButtonScreen("Found Command Center")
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
