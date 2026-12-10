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
    /// They Hunger's economy B for houses (design 6, user 2026-12-11: "upgrading a tent, like its gold upgrade, also has to
    /// bring more workers"). A tent, wooden house or stone house has a level from 1 up, without a limit (user 2026-12-11: buildings give only so much, levels are the way past it). Level L multiplies the house's
    /// workers, gold and food need by 1 + 0.5 × (L − 1) (×1, ×1.5, ×2, ×2.5, ×3); its colonists stay. Level L → L + 1 costs
    /// the house's building cost × L (gold, wood, stone, iron, oil) and applies at once. The game's own upgrade (tent →
    /// wooden house → stone house) keeps the level.
    ///
    /// Simulation: the button sends a lockstep order (InputCapture kind HouseLevel); every PC applies it at the same frame
    /// start, pays from the house's settlement and recomputes the house's supply. The levels are saved in the settlement
    /// sidecar file (resync, resumed games). The level only changes what GetResourcesAtAreaFor and TotalFoodNeeded give
    /// for that house, which every PC computes the same.
    /// </summary>
    internal static class HouseLevels
    {
        /// <summary>The test levels its house up to this (there is no limit in the game).</summary>
        private const int TestLevel = 7;

        private static readonly Dictionary<ulong, int> Levels = new Dictionary<ulong, int>();
        private static readonly object Gate = new object();
        private static ulong _tent, _cottage, _stone;

        public static void Reset()
        {
            lock (Gate) Levels.Clear();
            _test = null;
            _testSubmitted = 0;
            Remove();
        }

        public static float Factor(int level) => 1f + 0.5f * (Math.Max(1, level) - 1);

        public static int LevelOf(DXEntity e)
        {
            if (e == null) return 1;
            lock (Gate) return Levels.TryGetValue(e.ID, out int l) ? l : 1;
        }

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

        /// <summary>The price of level <paramref name="level"/> → level + 1: the house's building cost × level.</summary>
        public static ZXResourcesCost Cost(ZXEntity house, int level)
        {
            ZXEntityDefaultParams p = house.get_Params();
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

        /// <summary>v × level, held at int.MaxValue (no level limit: a very high level must not wrap round to a low price).</summary>
        private static int Times(int v, int level) => (int)Math.Min(int.MaxValue, (long)v * Math.Max(1, level));

        private static int Scale(int v, int level) => level <= 1 ? v : (int)Math.Min(int.MaxValue, Math.Round(v * (double)Factor(level)));

        // ---------------- the order ----------------

        /// <summary>UI: the local player levels this house up (from the level it sees now).</summary>
        public static void Submit(ulong house, int seenLevel)
        {
            Net.Lockstep.SubmitLocal(new InputCapture.InputEvent { Kind = InputCapture.Kind.HouseLevel, ObjEntity = house, Slot = seenLevel });
            Log.Info("HouseLevels: order sent for house #" + house + " at level " + seenLevel);
        }

        /// <summary>Lockstep order (every PC, frame start).</summary>
        public static void Apply(int player, ulong houseId, int seenLevel)
        {
            int s = Founding.SettlementOf(player);
            int own = Founding.SettlementOf(Net.Lockstep.LocalPlayer);
            void Tell(string text, Color color) { if (own == s) Message(text, color); }
            if (!Founding.Enabled || s <= 0) return;
            if (!(DXGame.Current.GetEntityByID(houseId) is Building house) || house.Disposed || !IsHouse(house)
                || (Settlements.Active && Settlements.OwnerOf(house) != s))
            {
                Log.Info("HouseLevels: house #" + houseId + " of settlement " + s + " cannot level up (gone, not a house, or not its own)");
                return;
            }
            if (house.GetComponent<CBuildable>() != null) { Tell("건설이나 업그레이드 중에는 레벨업할 수 없습니다.", Color.Orange); return; }
            int level = LevelOf(house);
            // Two clicks on the same level (the first order not back yet) level up once.
            if (level != seenLevel) { Log.Info("HouseLevels: house #" + houseId + " is at level " + level + " already (order for " + seenLevel + ")"); return; }
            ZXResourcesCost cost = Cost(house, level);
            int backContext = Settlements.Active ? Settlements.Swap(s) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                ZXLevelState st = ZXLevelState.get_Current();
                if (st == null) return;
                if (!st.CanPayResources(cost))
                {
                    Log.Info("HouseLevels: settlement " + s + " cannot pay " + CostText(cost) + " for house #" + houseId);
                    Tell("자원이 부족합니다: " + CostText(cost), Color.Orange);
                    return;
                }
                st.PayResources(cost);
                lock (Gate) Levels[house.ID] = level + 1;
                house.UpdateResources();
            }
            finally
            {
                if (Settlements.Active) { Settlements.Swap(backContext); Economy.Ensure(backEconomy); }
            }
            Log.Info("HouseLevels: settlement " + s + "'s " + house.Template?.Name + " #" + houseId + " level " + level + " -> " + (level + 1)
                     + " for " + CostText(cost) + " at tick " + DeterministicClock.Ticks + ": workers " + house.TotalWorkersSupply + ", gold " + house.TotalGoldSupply
                     + ", food need " + house.TotalFoodNeeded);
            Tell("집 레벨 " + (level + 1) + ": 일꾼 " + house.TotalWorkersSupply + ", 금 " + house.TotalGoldSupply + ", 식량 소비 " + house.TotalFoodNeeded, Color.YellowGreen);
        }

        private static void Message(string text, Color color)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, color, 6000); } catch { }
        }

        // ---------------- the house's numbers ----------------

        [HarmonyPatch(typeof(SysTerrainResources), nameof(SysTerrainResources.GetResourcesAtAreaFor))]
        private static class SupplyPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity entity, ref ZXResourcesCost __result)
            {
                if (entity == null || !Founding.Enabled || !IsHouse(entity)) return;
                int level = LevelOf(entity);
                if (level <= 1) return;
                __result.Workers = Scale(__result.Workers, level);
                __result.Gold = Scale(__result.Gold, level);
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

        /// <summary>The game's upgrade (tent → wooden house → stone house) keeps the level (simulation, before the new house is added).</summary>
        [HarmonyPatch(typeof(ZXEntity), nameof(ZXEntity.OnUpgradedTo))]
        private static class UpgradePatch
        {
            [HarmonyPostfix]
            private static void Postfix(ZXEntity __instance, ZXEntity entity)
            {
                if (entity == null || !IsHouse(__instance) || !IsHouse(entity)) return;
                int level = LevelOf(__instance);
                if (level <= 1) return;
                lock (Gate) Levels[entity.ID] = level;
                Log.Info("HouseLevels: " + __instance.Template?.Name + " #" + __instance.ID + " -> " + entity.Template?.Name + " #" + entity.ID + " keeps level " + level);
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
                catch (Exception ex) { Log.Error("HouseLevels: button failed", ex); Remove(); }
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
            Building house = null;
            if (gui != null && DeterminismTest.LevelReady && own > 0 && !Defeat.HasFallen(own)
                && CSelectable.get_CurrentEntitySelected() is Building b && !b.Disposed && IsHouse(b)
                && (!Settlements.Active || Settlements.OwnerOf(b) == own) && b.GetComponent<CBuildable>() == null)
                house = b;
            ulong show = house?.ID ?? 0;
            int lv = house == null ? 0 : LevelOf(house);
            if (show == _shownFor && lv == _shownLevel && (show == 0 || ReferenceEquals(_parent, gui))) return;
            Remove();
            _shownFor = show;
            _shownLevel = lv;
            if (show == 0) return;
            float unitSize = DXScene.ScreenVirtualUnit;
            string text = "집 레벨업 " + lv + " → " + (lv + 1) + " (" + CostText(Cost(house, lv)) + ")";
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
                catch (Exception ex) { Log.Error("HouseLevels: sending the order failed", ex); }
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

        private const int TestSettlement = 2; // the second player's (orders and new entities keep their owner)
        private static Structure _test;
        private static int _testSubmitted;
        private static long _testSubmittedAt;

        /// <summary>
        /// Logic tick, every PC: at the test tick a tent of settlement 2 with resources to spare; its player's window then
        /// levels it to 5 with real orders (TestSend), and 300 ticks later the game's own upgrade makes it a wooden house.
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
            if (cc == null) { Log.Info("HouseLevels test: no Command Center of settlement " + TestSettlement); return; }
            var tent = EntityTemplates.Buildings.get_TentHouse().CreateInstance() as Structure;
            for (int r = 3; r < 30; r++)
                for (int x = cc.Cell.X - r; x <= cc.Cell.X + r; x++)
                    for (int y = cc.Cell.Y - r; y <= cc.Cell.Y + r; y++)
                    {
                        if (Math.Max(Math.Abs(x - cc.Cell.X), Math.Abs(y - cc.Cell.Y)) != r || x < 0 || y < 0) continue;
                        tent.Cell = new Point(x, y);
                        if (!tent.CanBeBuiltAtCell(x, y)) continue;
                        int back = Settlements.Active ? Settlements.Swap(TestSettlement) : 0;
                        int backEconomy = Settlements.Active ? Economy.Loaded : 0;
                        try
                        {
                            tent.AddToScene();
                            ZXLevelState st = ZXLevelState.get_Current();
                            st.Wood += 1000; st.Stone += 1000; st.Iron += 1000; st.Gold += 10000;
                        }
                        finally { if (Settlements.Active) { Settlements.Swap(back); Economy.Ensure(backEconomy); } }
                        _test = tent;
                        Log.Info("HouseLevels test: tent #" + tent.ID + " at " + tent.Cell + ", owner " + Settlements.OwnerOf(tent) + ", cost of level 1 -> 2: " + CostText(Cost(tent, 1)));
                        return;
                    }
            Log.Info("HouseLevels test: no room for a tent near " + cc.Cell);
        }

        /// <summary>Test: every house above level 1, with what it gives (shows the levels survive a reload).</summary>
        private static void ReportAll(string when)
        {
            var parts = new List<string>();
            lock (Gate)
                foreach (var kv in Levels.OrderBy(k => k.Key))
                {
                    if (kv.Value <= 1 || !(DXGame.Current.GetEntityByID(kv.Key) is Building b) || b.Disposed) continue;
                    parts.Add(b.Template?.Name + " #" + b.ID + " level " + kv.Value + " workers " + b.TotalWorkersSupply + " gold " + b.TotalGoldSupply + " food need " + b.TotalFoodNeeded);
                }
            Log.Info("HouseLevels test " + when + ": " + parts.Count + " house(s) above level 1" + (parts.Count > 0 ? ": " + string.Join("; ", parts) : ""));
        }

        /// <summary>Houses with a level (read back from a sidecar file included).</summary>
        public static int Count { get { lock (Gate) return Levels.Count; } }

        private static Structure Current()
        {
            if (!_test.Disposed) return _test;
            Point cell = _test.Cell; // the upgraded house is larger: it covers the old one's cell
            _test = DXGame.Current.EntitiesOfType(typeof(Structure)).OfType<Structure>()
                .Where(s => !s.Disposed && s.CellArea.Contains(cell)).OrderBy(s => s.ID).FirstOrDefault() ?? _test;
            return _test;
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
                Log.Info("HouseLevels test " + when + ": " + h.Template?.Name + " #" + h.ID + " level " + LevelOf(h) + (h.Disposed ? " (gone)" : "")
                         + ", building " + (h.GetComponent<CBuildable>() != null) + ", workers " + (b?.TotalWorkersSupply ?? -1) + " gold " + (b?.TotalGoldSupply ?? -1)
                         + " food need " + (b?.TotalFoodNeeded ?? -1) + " | settlement colonists " + st._Colonists + " workers " + st._WorkersUsed + "/" + st._TotalWorkers
                         + " food " + st._FoodUsed + "/" + st._TotalFood + " gold " + st.Gold + " wood " + st.Wood);
            }
            finally { if (Settlements.Active) Economy.Ensure(before); }
        }

        private static void StartUpgrade()
        {
            Structure h = Current();
            Upgrade up = h.get_CCommandable()?.AvailableCommands?.OfType<Upgrade>().OrderBy(c => c.ID).FirstOrDefault();
            if (up == null) { Log.Info("HouseLevels test: " + h.Template?.Name + " has no upgrade"); return; }
            int back = Settlements.Active ? Settlements.Swap(TestSettlement) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                Log.Info("HouseLevels test: game upgrade of " + h.Template?.Name + " level " + LevelOf(h) + " (" + up.GetName(h) + ")");
                up.Execute(h, default(ZXCommandTarget));
            }
            finally { if (Settlements.Active) { Settlements.Swap(back); Economy.Ensure(backEconomy); } }
        }

        /// <summary>UI: the test house's own player levels it up, one order at a time, as with the button.</summary>
        private static void TestSend()
        {
            Structure h = _test;
            if (h == null || h.Disposed || Founding.SettlementOf(Net.Lockstep.LocalPlayer) != TestSettlement) return;
            if (_testSubmitted == 0 && h.get_CSelectable() != null) // show the button (local view only)
            {
                CSelectable.UnSelectAll();
                h.get_CSelectable().Selected = true;
                try { ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(h.Cell, 30); } catch { }
            }
            int level = LevelOf(h);
            if (level >= TestLevel || _testSubmitted >= level) return;
            if (DeterministicClock.Ticks < _testSubmittedAt + 30) return;
            _testSubmitted = level;
            _testSubmittedAt = DeterministicClock.Ticks;
            Submit(h.ID, level);
            if (level == 2) Submit(h.ID, level); // a double click: still one level
        }
    }
}
