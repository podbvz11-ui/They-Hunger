using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;
using ZX.Systems;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's economy (design 6, user 2026-12-10/11), only in a They Hunger game:
    ///
    /// A. Concentrated resources: a tree, stone or iron cell next to a gathering building (sawmill, quarry) yields
    ///    <see cref="ResourceCellFactor"/> times what it yields in the game; every stronghold has the same small wood and
    ///    deposits, enough for a start. Not for food or houses.
    ///
    /// B. Building levels: every economy building (houses, sawmills, quarries, farms, hunters, fishermen, mills and power
    ///    plants, oil platforms, warehouses; not the Command Center) has a level from 1 up, without a limit (user
    ///    2026-12-11: more buildings give only so much, levels are the way past it). Level L multiplies what the building
    ///    gives (workers, gold, food, energy, wood, stone, iron, oil, storage; a house's food need too) by
    ///    1 + <see cref="LevelStep"/> × (L − 1). Level L → L + 1 costs the building's cost × L and applies at once. Each
    ///    player's levels are their own buildings', paid by their own settlement (user 2026-12-11). The game's own
    ///    upgrades (tent → wooden house, quarry → advanced quarry, ...) keep the level.
    ///
    /// The numbers live here, not in an ini file: they are simulation rules and must be the same on every PC.
    ///
    /// Simulation: the button sends a lockstep order (InputCapture kind HouseLevel, its name from when only houses had
    /// levels); every PC applies it at the same frame start. Levels are saved next to the save (sidecar "hlevel" lines;
    /// a game of one player too). A and B only change what GetResourcesAtAreaFor, TotalFoodNeeded and the storage total
    /// give, which every PC computes the same.
    /// </summary>
    internal static class BuildingLevels
    {
        /// <summary>Economy A: one resource cell = this many of the game's.</summary>
        public const int ResourceCellFactor = 4;
        /// <summary>Economy B: each level adds this much of the level-1 yield.</summary>
        public const double LevelStep = 0.5;
        /// <summary>The test levels its buildings up to this (there is no limit in the game).</summary>
        private const int TestLevel = 7;

        private static readonly Dictionary<ulong, int> Levels = new Dictionary<ulong, int>();
        private static readonly object Gate = new object();
        private static ulong _tent, _cottage, _stone;

        public static void Reset()
        {
            ClearLevels();
            Remove();
        }

        /// <summary>The levels and the test, not the button (any thread: a level load calls it).</summary>
        public static void ClearLevels()
        {
            lock (Gate) Levels.Clear();
            _test = null;
            _testOthers.Clear();
            _testSubmitted.Clear();
        }

        public static double Factor(int level) => 1 + LevelStep * (Math.Max(1, level) - 1);

        public static int LevelOf(DXEntity e)
        {
            if (e == null) return 1;
            lock (Gate) return Levels.TryGetValue(e.ID, out int l) ? l : 1;
        }

        /// <summary>Houses with a level (read back from a sidecar file included).</summary>
        public static int Count { get { lock (Gate) return Levels.Count; } }

        public static bool IsHouse(DXEntity e)
        {
            if (_tent == 0)
            {
                _tent = EntityTemplates.Buildings.get_TentHouse()?.ID ?? 0;
                _cottage = EntityTemplates.Buildings.get_CottageHouse()?.ID ?? 0;
                _stone = EntityTemplates.Buildings.get_StoneHouse()?.ID ?? 0;
            }
            ulong id = e?.Template?.ID ?? 0;
            return id != 0 && (id == _tent || id == _cottage || id == _stone);
        }

        /// <summary>A building that gives something (not the Command Center): it can level up.</summary>
        public static bool IsLevelable(DXEntity e)
        {
            if (!(e is Building b) || b is CommandCenter) return false;
            if (IsHouse(b)) return true;
            ZXEntityDefaultParams p = b.get_Params();
            if (p == null) return false;
            return p.ResourceCollectionType != ZXResourceActivityType.None || p.EnergySupply > 0 || p.ResourcesStorage > 0
                   || p.WoodGen > 0 || p.StoneGen > 0 || p.IronGen > 0 || p.OilGen > 0 || p.GoldGen > 0 || p.FoodSupply > 0 || p.WorkersSupply > 0;
        }

        /// <summary>The price of level <paramref name="level"/> → level + 1: the building's cost × level.</summary>
        public static ZXResourcesCost Cost(ZXEntity building, int level)
        {
            ZXEntityDefaultParams p = building.get_Params();
            return new ZXResourcesCost
            {
                Gold = Times(p.GoldCost, level),
                Wood = Times(p.WoodCost, level),
                Stone = Times(p.StoneCost, level),
                Iron = Times(p.IronCost, level),
                Oil = Times(p.OilCost, level),
            };
        }

        private static string CostText(ZXResourcesCost c)
        {
            var parts = new List<string>();
            if (c.Gold > 0) parts.Add("금 " + c.Gold);
            if (c.Wood > 0) parts.Add("나무 " + c.Wood);
            if (c.Stone > 0) parts.Add("돌 " + c.Stone);
            if (c.Iron > 0) parts.Add("철 " + c.Iron);
            if (c.Oil > 0) parts.Add("석유 " + c.Oil);
            return parts.Count == 0 ? "무료" : string.Join(", ", parts);
        }

        /// <summary>What the building gives now, for the player.</summary>
        private static string SupplyText(Building b)
        {
            var parts = new List<string>();
            void Add(string name, int v) { if (v > 0) parts.Add(name + " " + v); }
            Add("일꾼", b.TotalWorkersSupply);
            Add("금", b.TotalGoldSupply);
            Add("식량", b.TotalFoodSupply);
            Add("에너지", b.TotalEnergySupply);
            Add("나무", b.TotalWoodSupply);
            Add("돌", b.TotalStoneSupply);
            Add("철", b.TotalIronSupply);
            Add("석유", b.TotalOilSupply);
            Add("저장", Scale(b.get_Params()?.ResourcesStorage ?? 0, LevelOf(b)));
            if (IsHouse(b)) Add("식량 소비", b.TotalFoodNeeded);
            return string.Join(", ", parts);
        }

        /// <summary>v × level, held at int.MaxValue (no level limit: a very high level must not wrap round to a low price).</summary>
        private static int Times(int v, int level) => (int)Math.Min(int.MaxValue, (long)v * Math.Max(1, level));

        private static int Scale(int v, int level) => level <= 1 || v <= 0 ? v : (int)Math.Min(int.MaxValue, Math.Round(v * Factor(level)));

        // ---------------- the order ----------------

        /// <summary>UI: the local player levels this building up (from the level it sees now).</summary>
        public static void Submit(ulong building, int seenLevel)
        {
            Net.Lockstep.SubmitLocal(new InputCapture.InputEvent { Kind = InputCapture.Kind.HouseLevel, ObjEntity = building, Slot = seenLevel });
            Log.Info("BuildingLevels: order sent for building #" + building + " at level " + seenLevel);
        }

        /// <summary>Lockstep order (every PC, frame start).</summary>
        public static void Apply(int player, ulong buildingId, int seenLevel)
        {
            int s = Founding.SettlementOf(player);
            int own = Founding.SettlementOf(Net.Lockstep.LocalPlayer);
            void Tell(string text, Color color) { if (own == s) Message(text, color); }
            if (!Founding.Enabled || s <= 0) return;
            if (!(DXGame.Current.GetEntityByID(buildingId) is Building b) || b.Disposed || !IsLevelable(b)
                || (Settlements.Active && Settlements.OwnerOf(b) != s))
            {
                Log.Info("BuildingLevels: building #" + buildingId + " of settlement " + s + " cannot level up (gone, gives nothing, or not its own)");
                return;
            }
            if (b.GetComponent<CBuildable>() != null) { Tell("건설이나 업그레이드 중에는 레벨업할 수 없습니다.", Color.Orange); return; }
            int level = LevelOf(b);
            // Two clicks on the same level (the first order not back yet) level up once.
            if (level != seenLevel) { Log.Info("BuildingLevels: building #" + buildingId + " is at level " + level + " already (order for " + seenLevel + ")"); return; }
            ZXResourcesCost cost = Cost(b, level);
            int backContext = Settlements.Active ? Settlements.Swap(s) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                ZXLevelState st = ZXLevelState.get_Current();
                if (st == null) return;
                if (!st.CanPayResources(cost))
                {
                    Log.Info("BuildingLevels: settlement " + s + " cannot pay " + CostText(cost) + " for building #" + buildingId);
                    Tell("자원이 부족합니다: " + CostText(cost), Color.Orange);
                    return;
                }
                st.PayResources(cost);
                lock (Gate) Levels[b.ID] = level + 1;
                b.UpdateResources();
            }
            finally
            {
                if (Settlements.Active) { Settlements.Swap(backContext); Economy.Ensure(backEconomy); }
            }
            string supply = SupplyText(b);
            Log.Info("BuildingLevels: settlement " + s + "'s " + b.Template?.Name + " #" + buildingId + " level " + level + " -> " + (level + 1)
                     + " for " + CostText(cost) + " at tick " + DeterministicClock.Ticks + ": " + supply);
            Tell("레벨 " + (level + 1) + ": " + supply, Color.YellowGreen);
        }

        private static void Message(string text, Color color)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, color, 6000); } catch { }
        }

        // ---------------- the building's numbers ----------------

        /// <summary>The part of a yield that comes from resource cells, times <see cref="ResourceCellFactor"/>.</summary>
        private static int Concentrate(int total, int fixedPart)
        {
            int cells = total - Math.Max(0, fixedPart);
            return cells <= 0 ? total : (int)Math.Min(int.MaxValue, total + (long)cells * (ResourceCellFactor - 1));
        }

        [HarmonyPatch(typeof(SysTerrainResources), nameof(SysTerrainResources.GetResourcesAtAreaFor))]
        private static class SupplyPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity entity, ref ZXResourcesCost __result)
            {
                if (entity == null || entity is CommandCenter || !Founding.Enabled) return;
                ZXEntityDefaultParams p = entity.get_Params();
                if (p == null) return;
                if (p.ResourceCollectionType == ZXResourceActivityType.WoodCutting)
                    __result.Wood = Concentrate(__result.Wood, p.WoodGen);
                else if (p.ResourceCollectionType == ZXResourceActivityType.Mining)
                {
                    __result.Stone = Concentrate(__result.Stone, p.StoneGen);
                    __result.Iron = Concentrate(__result.Iron, p.IronGen);
                    __result.Gold = Concentrate(__result.Gold, p.GoldGen);
                }
                if (!IsLevelable(entity)) return;
                int level = LevelOf(entity);
                if (level <= 1) return;
                __result.Workers = Scale(__result.Workers, level);
                __result.Food = Scale(__result.Food, level);
                __result.Energy = Scale(__result.Energy, level);
                __result.Gold = Scale(__result.Gold, level);
                __result.Wood = Scale(__result.Wood, level);
                __result.Stone = Scale(__result.Stone, level);
                __result.Iron = Scale(__result.Iron, level);
                __result.Oil = Scale(__result.Oil, level);
            }
        }

        [HarmonyPatch(typeof(Building), nameof(Building.TotalFoodNeeded), MethodType.Getter)]
        private static class FoodNeedPatch
        {
            [HarmonyPostfix]
            private static void Postfix(Building __instance, ref int __result)
            {
                if (__result <= 0 || !Founding.Enabled || !IsHouse(__instance)) return;
                int level = LevelOf(__instance);
                if (level > 1) __result = Scale(__result, level);
            }
        }

        /// <summary>
        /// Warehouses (and anything else that stores): the game adds each building type's storage to the total
        /// (UpdateResourcesStats, once per settlement with the others' entities hidden), so the levels' extra comes after.
        /// Before ResourceBoost's factor (higher priority runs first).
        /// </summary>
        [HarmonyPatch(typeof(ZXLevelState), nameof(ZXLevelState.UpdateResourcesStats))]
        private static class StoragePatch
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.High)]
            private static void Postfix(ZXLevelState __instance, bool __runOriginal)
            {
                if (!__runOriginal || !Founding.Enabled) return;
                long extra = 0;
                lock (Gate)
                {
                    if (Levels.Count == 0) return;
                    foreach (var kv in Levels)
                    {
                        if (kv.Value <= 1 || !(DXGame.Current.GetEntityByID(kv.Key) is Building b) || b.Disposed || b.Team != ZXTeamType.Player
                            || b.DisabledManually || b.Infected || !b.CanSupplyResources) continue;
                        int storage = b.get_Params()?.ResourcesStorage ?? 0;
                        if (storage > 0) extra += Scale(storage, kv.Value) - storage;
                    }
                }
                if (extra > 0) __instance._TotalResourcesStorage = (int)Math.Min(int.MaxValue, __instance._TotalResourcesStorage + extra);
            }
        }

        /// <summary>The game's upgrades (tent → wooden house, quarry → advanced quarry, ...) keep the level (simulation, before the new building is added).</summary>
        [HarmonyPatch(typeof(ZXEntity), nameof(ZXEntity.OnUpgradedTo))]
        private static class UpgradePatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity __instance, ZXEntity entity)
            {
                if (entity == null || !IsLevelable(__instance) || !IsLevelable(entity)) return;
                int level = LevelOf(__instance);
                if (level <= 1) return;
                lock (Gate) Levels[entity.ID] = level;
                Log.Info("BuildingLevels: " + __instance.Template?.Name + " #" + __instance.ID + " -> " + entity.Template?.Name + " #" + entity.ID + " keeps level " + level);
            }
        }

        // ---------------- sidecar ----------------

        public static void WriteSidecar(StringBuilder sb)
        {
            lock (Gate)
                foreach (var kv in Levels.OrderBy(k => k.Key))
                {
                    DXEntity e = DXGame.Current?.GetEntityByID(kv.Key);
                    if (e == null || e.Disposed || kv.Value <= 1) continue;
                    sb.Append("hlevel ").Append(kv.Key.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(kv.Value).AppendLine();
                }
        }

        public static void ReadSidecarLine(string[] f)
        {
            if (f.Length != 3) return;
            if (!ulong.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong id)) return;
            if (!int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int level)) return;
            lock (Gate) Levels[id] = Math.Max(1, level);
        }

        // ---------------- the button (UI only) ----------------

        private static ZXButtonScreen _button;
        private static DXObject _parent;
        private static ulong _shownFor;
        private static int _shownLevel;
        private static int _frame;

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class ButtonPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { Frame(); }
                catch (Exception ex) { Log.Error("BuildingLevels: button failed", ex); Remove(); }
            }
        }

        private static void Frame()
        {
            if (++_frame % 6 != 0) return;
            if (!Founding.Enabled) { if (_button != null) Remove(); return; }
            TestSend();
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            DXObject gui = level?._OGUI;
            int own = Founding.SettlementOf(Net.Lockstep.LocalPlayer);
            Building building = null;
            if (gui != null && DeterminismTest.LevelReady && own > 0 && !Defeat.HasFallen(own)
                && CSelectable.get_CurrentEntitySelected() is Building b && !b.Disposed && IsLevelable(b)
                && (!Settlements.Active || Settlements.OwnerOf(b) == own) && b.GetComponent<CBuildable>() == null)
                building = b;
            ulong show = building?.ID ?? 0;
            int lv = building == null ? 0 : LevelOf(building);
            if (show == _shownFor && lv == _shownLevel && (show == 0 || ReferenceEquals(_parent, gui))) return;
            Remove();
            _shownFor = show;
            _shownLevel = lv;
            if (show == 0) return;
            float unitSize = DXScene.ScreenVirtualUnit;
            string text = (IsHouse(building) ? "집 레벨업 " : "레벨업 ") + lv + " → " + (lv + 1) + " (" + CostText(Cost(building, lv)) + ")";
            _button = new ZXButtonScreen(text)
            {
                TextRenderer = TextTemplates.Interface.get_ButtonGreen(),
                Height = unitSize * 24f,
                Width = unitSize * 260f,
            };
            _button.Update();
            _button.Location = new PointF(gui.Width * 0.5f - _button.Width / 2f, gui.Height - unitSize * 250f);
            ulong id = show;
            _button.Activated += _ =>
            {
                try { Submit(id, lv); }
                catch (Exception ex) { Log.Error("BuildingLevels: sending the order failed", ex); }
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
            _shownLevel = 0;
        }

        // ---------------- test (TestHouseUpgradeAtTick) ----------------

        /// <summary>The second player's (orders and new entities keep their owner); a game of one: the only one.</summary>
        private static int TestSettlement => Settlements.Active ? 2 : 1;
        private static Structure _test;
        private static readonly List<Structure> _testOthers = new List<Structure>();
        private static readonly Dictionary<ulong, int> _testSubmitted = new Dictionary<ulong, int>();
        private static long _testSubmittedAt;

        /// <summary>
        /// Logic tick, every PC: at the test tick a tent and a sawmill (by the most trees) of the test settlement, with
        /// resources to spare; its player's window then levels both to <see cref="TestLevel"/> with real orders (TestSend),
        /// and 300 ticks later the game's own upgrade makes the tent a wooden house.
        /// </summary>
        public static void OnTickEnd(long tick, long at)
        {
            if (at <= 0 || tick < at) return;
            long t = tick - at;
            if (t == 0) Place();
            if (t > 0 && t % 150 == 0) ReportAll("t+" + t); // also after a resync or rejoin, which starts the test over
            if (_test == null) return;
            if (t % 30 == 0 && t <= 450) Report("t+" + t);
            if (t == 300) StartUpgrade();
            if (t == 310) { CBuildable b = Current().GetComponent<CBuildable>(); if (b != null) b.BuildingFactor = 0.99f; }
        }

        private static void Place()
        {
            CommandCenter cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OfType<CommandCenter>()
                .Where(c => !c.Disposed && (!Settlements.Active || Settlements.OwnerOf(c) == TestSettlement)).OrderBy(c => c.ID).FirstOrDefault();
            if (cc == null) { Log.Info("BuildingLevels test: no Command Center of settlement " + TestSettlement); return; }
            int back = Settlements.Active ? Settlements.Swap(TestSettlement) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                // Only inside the Command Center's own stronghold (out in the corridors zombies wander).
                int room = Founding.StrongholdAt(cc.Cell);
                bool InRoom(Structure s)
                {
                    Rectangle a = s.CellArea;
                    return room >= 0 && Founding.StrongholdAt(new Point(a.Left, a.Top)) == room && Founding.StrongholdAt(new Point(a.Right - 1, a.Top)) == room
                           && Founding.StrongholdAt(new Point(a.Left, a.Bottom - 1)) == room && Founding.StrongholdAt(new Point(a.Right - 1, a.Bottom - 1)) == room;
                }
                // CanBeBuiltAtCell does not look at other buildings, and buildings added here appear later: keep a cell
                // free of anything (and of what this test put down) around each one.
                var taken = new List<Rectangle> { cc.CellArea };
                bool Clear(Structure s)
                {
                    Rectangle a = s.CellArea;
                    a.Inflate(1, 1);
                    if (taken.Any(t => t.IntersectsWith(a))) return false;
                    for (int x = a.Left; x < a.Right; x++)
                        for (int y = a.Top; y < a.Bottom; y++)
                        {
                            if (x < 0 || y < 0 || DXWorldGrid.EntitiesAtCell(x, y, uint.MaxValue).Count > 0) return false;
                            // A building on a tree, rock or water cell loses 6% of its life every 30 ticks (CLife);
                            // the margin around it may be trees.
                            if (!s.CellArea.Contains(x, y)) continue;
                            ZXTerrainResourceType t = DXSystem.Get<SysTerrainResources>().TerrainResourceCells[x, y];
                            if (t == ZXTerrainResourceType.Wood || t == ZXTerrainResourceType.Mountain || t == ZXTerrainResourceType.Sea) return false;
                        }
                    return true;
                }
                // Score: the sawmill where the most wood comes in; the others nearest the Command Center.
                Structure Put(DXEntityTemplate template, Func<Structure, int> score)
                {
                    var s = template.CreateInstance() as Structure;
                    Point best = Point.Empty;
                    int bestScore = int.MinValue;
                    for (int x = cc.Cell.X - 40; x <= cc.Cell.X + 40; x++)
                        for (int y = cc.Cell.Y - 40; y <= cc.Cell.Y + 40; y++)
                        {
                            if (x < 0 || y < 0) continue;
                            s.Cell = new Point(x, y);
                            if (!InRoom(s) || !s.CanBeBuiltAtCell(x, y) || !Clear(s)) continue;
                            int sc = score(s);
                            if (sc > bestScore) { bestScore = sc; best = new Point(x, y); }
                        }
                    if (bestScore == int.MinValue) { Log.Info("BuildingLevels test: no place for a " + template.Name + " in stronghold " + room); return null; }
                    s.Cell = best;
                    s.AddToScene();
                    taken.Add(s.CellArea);
                    return s;
                }
                int Near(Structure s) => -(Math.Abs(s.Cell.X - cc.Cell.X) + Math.Abs(s.Cell.Y - cc.Cell.Y));
                SysTerrainResources terrain = DXSystem.Get<SysTerrainResources>();
                Structure mill = Put(EntityTemplates.Buildings.get_Sawmill(), s => terrain.GetResourcesAtAreaFor(s.CellArea, s).Wood * 1000 + Near(s));
                if (mill != null)
                {
                    int wood = ((Building)mill).TotalWoodSupply, gen = mill.get_Params().WoodGen;
                    Log.Info("BuildingLevels test: sawmill #" + mill.ID + " at " + mill.Cell + ", wood " + wood + " (economy A x" + ResourceCellFactor
                             + "; the game alone: " + (gen + (wood - gen) / ResourceCellFactor) + ")");
                    _testOthers.Add(mill);
                }
                Structure store = Put(EntityTemplates.Buildings.get_WareHouse(), Near);
                if (store != null) _testOthers.Add(store);
                _test = Put(EntityTemplates.Buildings.get_TentHouse(), Near);
                ZXLevelState st = ZXLevelState.get_Current();
                st.UpdateResourcesStats(); // the warehouse's storage, before the stock that fills it
                st.Wood += 5000; st.Stone += 5000; st.Iron += 5000; st.Gold += 50000;
                if (_test != null) Log.Info("BuildingLevels test: tent #" + _test.ID + " at " + _test.Cell + ", owner " + Settlements.OwnerOf(_test) + ", cost of level 1 -> 2: " + CostText(Cost(_test, 1))
                                            + "; " + string.Join(", ", _testOthers.Select(o => o.Template?.Name + " #" + o.ID + " at " + o.Cell)));
            }
            finally { if (Settlements.Active) { Settlements.Swap(back); Economy.Ensure(backEconomy); } }
        }

        private static Structure Current()
        {
            if (!_test.Disposed) return _test;
            Point cell = _test.Cell; // the upgraded house is larger: it covers the old one's cell
            _test = DXGame.Current.EntitiesOfType(typeof(Structure)).OfType<Structure>()
                .Where(s => !s.Disposed && s.CellArea.Contains(cell)).OrderBy(s => s.ID).FirstOrDefault() ?? _test;
            return _test;
        }

        /// <summary>Test: every building above level 1, with what it gives (shows the levels survive a reload).</summary>
        private static void ReportAll(string when)
        {
            var parts = new List<string>();
            lock (Gate)
                foreach (var kv in Levels.OrderBy(k => k.Key))
                {
                    if (kv.Value <= 1 || !(DXGame.Current.GetEntityByID(kv.Key) is Building b) || b.Disposed) continue;
                    parts.Add(b.Template?.Name + " #" + b.ID + " level " + kv.Value + ": " + SupplyText(b));
                }
            Log.Info("BuildingLevels test " + when + ": " + parts.Count + " building(s) above level 1" + (parts.Count > 0 ? ": " + string.Join("; ", parts) : ""));
        }

        private static void Report(string when)
        {
            Structure h = Current();
            var b = h as Building;
            int before = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                if (Settlements.Active) Economy.Ensure(TestSettlement);
                ZXLevelState st = ZXLevelState.get_Current();
                Log.Info("BuildingLevels test " + when + ": " + h.Template?.Name + " #" + h.ID + " level " + LevelOf(h) + (h.Disposed ? " (gone)" : "")
                         + ", building " + (h.GetComponent<CBuildable>() != null) + ", " + (b == null ? "" : SupplyText(b))
                         + string.Concat(_testOthers.OfType<Building>().Select(m => " | " + m.Template?.Name + " level " + LevelOf(m) + ": "
                             + (m.Disposed ? "GONE (life " + (m.get_CLife()?.Life.ToString() ?? "-") + ", infected " + m.Infected + ", enabled " + m.Enabled + ")" : SupplyText(m)
                                + (m.get_CLife() is CLife life && life.Damage > 0 ? " damage " + life.Damage + " life " + life.Life : ""))))
                         + " | settlement colonists " + st._Colonists + " workers " + st._WorkersUsed + "/" + st._TotalWorkers
                         + " food " + st._FoodUsed + "/" + st._TotalFood + " storage " + st._TotalResourcesStorage + " gold " + st.Gold + " wood " + st.Wood);
            }
            finally { if (Settlements.Active) Economy.Ensure(before); }
        }

        private static void StartUpgrade()
        {
            Structure h = Current();
            Upgrade up = h.get_CCommandable()?.AvailableCommands?.OfType<Upgrade>().OrderBy(c => c.ID).FirstOrDefault();
            if (up == null) { Log.Info("BuildingLevels test: " + h.Template?.Name + " has no upgrade"); return; }
            int back = Settlements.Active ? Settlements.Swap(TestSettlement) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                Log.Info("BuildingLevels test: game upgrade of " + h.Template?.Name + " level " + LevelOf(h) + " (" + up.GetName(h) + ")");
                up.Execute(h, default(ZXCommandTarget));
            }
            finally { if (Settlements.Active) { Settlements.Swap(back); Economy.Ensure(backEconomy); } }
        }

        /// <summary>UI: the test buildings' own player levels them up, one order at a time each, as with the button.</summary>
        private static void TestSend()
        {
            if (_test == null || Founding.SettlementOf(Net.Lockstep.LocalPlayer) != TestSettlement) return;
            if (_testSubmitted.Count == 0 && !_test.Disposed && _test.get_CSelectable() != null) // show the button (local view only)
            {
                CSelectable.UnSelectAll();
                _test.get_CSelectable().Selected = true;
                try { ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(_test.Cell, 30); } catch { }
            }
            if (DeterministicClock.Ticks < _testSubmittedAt + 30) return;
            foreach (Structure h in new[] { _test }.Concat(_testOthers))
            {
                if (h == null || h.Disposed) continue;
                int level = LevelOf(h);
                _testSubmitted.TryGetValue(h.ID, out int sent);
                if (level >= TestLevel || sent >= level) continue;
                _testSubmitted[h.ID] = level;
                _testSubmittedAt = DeterministicClock.Ticks;
                Submit(h.ID, level);
                if (level == 2 && h == _test) Submit(h.ID, level); // a double click: still one level
            }
        }
    }
}
