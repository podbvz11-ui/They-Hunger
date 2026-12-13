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
    ///    gives (workers, gold, food, energy, wood, stone, iron, oil, storage; not a house's food need, user 2026-12-11) by
    ///    1 + <see cref="LevelStep"/> × (L − 1). Level L → L + 1 costs the building's cost × L and applies at once. Each
    ///    player's levels are their own buildings', paid by their own settlement (user 2026-12-11). The game's own
    ///    upgrades (tent → wooden house, quarry → advanced quarry, ...) keep the level.
    ///
    /// The numbers live here, not in an ini file: they are simulation rules and must be the same on every PC.
    ///
    /// Simulation: the button sends a lockstep order (InputCapture kind HouseLevel, its name from when only houses had
    /// levels); every PC applies it at the same frame start. Levels are saved next to the save (sidecar "hlevel" lines;
    /// a game of one player too). A and B only change what GetResourcesAtAreaFor and the storage total
    /// give, which every PC computes the same.
    /// </summary>
    internal static class BuildingLevels
    {
        /// <summary>Economy A: one resource cell = this many of the game's.</summary>
        public const int ResourceCellFactor = 4;
        /// <summary>Economy B: each level adds this much of the level-1 yield.</summary>
        public const double LevelStep = 0.4; // 0.5 before 2026-12-11 evening (user: "모든 업그레이드의 배율을 조금 낮춰도")
        /// <summary>The test levels its buildings up to this (there is no limit in the game).</summary>
        private const int TestLevel = 7;

        /// <summary>Level per settlement and kind of building ("settlement|kind", see <see cref="KindOf"/>).</summary>
        private static readonly Dictionary<string, int> Levels = new Dictionary<string, int>();
        /// <summary>Old saves (one level per building, "hlevel id level"): resolved to kinds at the first tick.</summary>
        private static readonly List<KeyValuePair<ulong, int>> OldLevels = new List<KeyValuePair<ulong, int>>();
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
            lock (Gate) { Levels.Clear(); OldLevels.Clear(); }
            WallLevels.Clear();
            WallRules.Clear();
            UnitLevels.Clear();
            UnitCards.Clear();
            _test = null;
            _testOthers.Clear();
            _testSubmitted.Clear();
            _testWall = null;
            _testTwin = null;
            _testCc = null;
            _testWallSent = 0;
            _testUnit = null;
            _testUnitSent = 0;
            _testDoorWall = null;
            _testDoorShown = false;
            GenerationTestPatch.Reset();
        }

        public static double Factor(int level) => 1 + LevelStep * (Math.Max(1, level) - 1);

        /// <summary>
        /// Buildings of one kind share their level (user 2026-12-11), per settlement: houses (tent, wooden house, stone
        /// house) are one kind, any other building its own type.
        /// </summary>
        public static string KindOf(DXEntity e) => IsHouse(e) ? "house" : e?.Template?.Name ?? "?";

        /// <summary>The settlement whose levels count for an entity (a game of one player: 1).</summary>
        public static int OwnerOf(DXEntity e) => Settlements.Active ? Settlements.OwnerOf(e) : 1;

        private static string Key(int s, string kind) => s.ToString(CultureInfo.InvariantCulture) + "|" + kind;

        public static int LevelOf(int s, string kind)
        {
            lock (Gate) return Levels.TryGetValue(Key(s, kind), out int l) ? l : 1;
        }

        public static int LevelOf(DXEntity e) => e == null ? 1 : LevelOf(OwnerOf(e), KindOf(e));

        /// <summary>Kinds with a level (read back from a sidecar file included).</summary>
        public static int Count { get { lock (Gate) return Levels.Count + OldLevels.Count; } }

        /// <summary>Settlement <paramref name="s"/>'s buildings of a kind, in ID order (finished ones: one being built has no supply yet).</summary>
        public static List<Building> OfKind(int s, string kind)
        {
            var list = new List<Building>();
            HashSet<DXEntity> all = DXGame.Current?.EntitiesOfTypeSet<Building>();
            if (all == null) return list;
            foreach (DXEntity e in all)
                if (e is Building b && !b.Disposed && b.Team == ZXTeamType.Player && IsLevelable(b) && KindOf(b) == kind && OwnerOf(b) == s)
                    list.Add(b);
            list.Sort((a, b) => a.ID.CompareTo(b.ID));
            return list;
        }

        /// <summary>
        /// The price of a kind's level L → L + 1: one building's cost × L, however many of the kind there are (user
        /// 2026-12-11: "건물수와 유닛수와 상관없이 일정한 업그레이드 비용"; before, every building of the kind paid). A kind with
        /// buildings of different costs (the houses) pays the cheapest one's, so the price does not depend on the one clicked.
        /// </summary>
        public static ZXResourcesCost KindCost(List<Building> group, Building one, int level) =>
            (group.Count > 0 ? group : new List<Building> { one })
                .Select(b => Cost(b, level))
                .OrderBy(c => (long)c.Gold + c.Wood + c.Stone + c.Iron + c.Oil)
                .First();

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

        /// <summary>The price of level <paramref name="level"/> → level + 1: the building's cost × level (oil: <see cref="OilShare"/>).</summary>
        public static ZXResourcesCost Cost(ZXEntity building, int level)
        {
            ZXEntityDefaultParams p = building.get_Params();
            return new ZXResourcesCost
            {
                Gold = Times(p.GoldCost, level),
                Wood = Times(p.WoodCost, level),
                Stone = Times(p.StoneCost, level),
                Iron = Times(p.IronCost, level),
                Oil = OilShare(Times(p.OilCost, level)),
            };
        }

        /// <summary>
        /// Level-ups and strengthening ask a fifth of the oil (user 2026-12-11 evening: "석유 필요량을 80프로 낮춰줘"),
        /// rounded up: whatever needs oil still needs some.
        /// </summary>
        public static int OilShare(int oil) => oil <= 0 ? 0 : (int)Math.Min(int.MaxValue, ((long)oil + 4) / 5);

        internal static string CostText(ZXResourcesCost c)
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

        /// <summary>
        /// A number at a level: v × <see cref="Factor"/>, rounded, and at least one more for every level above 1 (user
        /// 2026-12-12, a tent's 2 workers: +40 % is 0.8 a level, and the rounding gave levels 3 and 4 both 4 workers, a
        /// level-up that added nothing).
        /// </summary>
        internal static int Scale(int v, int level) =>
            level <= 1 || v <= 0 ? v : (int)Math.Min(int.MaxValue, Math.Max(Math.Round(v * Factor(level)), (double)v + (level - 1)));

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
            if (DXGame.Current.GetEntityByID(buildingId) is CommandCenter cc && !cc.Disposed)
            {
                // On the own Command Center the order strengthens the settlement's walls.
                if (Settlements.Active && Settlements.OwnerOf(cc) != s) { Log.Info("BuildingLevels: Command Center #" + buildingId + " is not settlement " + s + "'s"); return; }
                WallLevels.Apply(s, seenLevel, c => Pay(s, c, "walls", Tell), Tell);
                return;
            }
            if (DXGame.Current.GetEntityByID(buildingId) is HumanArmyUnit unit && !unit.Disposed)
            {
                // On an own soldier the order strengthens its kind of unit.
                if (Settlements.Active && Settlements.OwnerOf(unit) != s) { Log.Info("BuildingLevels: unit #" + buildingId + " is not settlement " + s + "'s"); return; }
                UnitLevels.Apply(s, unit, seenLevel, c => Pay(s, c, "units", Tell), Tell);
                return;
            }
            if (!(DXGame.Current.GetEntityByID(buildingId) is Building b) || b.Disposed || !IsLevelable(b)
                || (Settlements.Active && Settlements.OwnerOf(b) != s))
            {
                Log.Info("BuildingLevels: building #" + buildingId + " of settlement " + s + " cannot level up (gone, gives nothing, or not its own)");
                return;
            }
            string kind = KindOf(b);
            int level = LevelOf(s, kind);
            // Two clicks on the same level (the first order not back yet) level up once.
            if (level != seenLevel) { Log.Info("BuildingLevels: settlement " + s + "'s " + kind + " is at level " + level + " already (order for " + seenLevel + ")"); return; }
            List<Building> group = OfKind(s, kind);
            ZXResourcesCost cost = KindCost(group, b, level);
            if (!Pay(s, cost, kind, Tell)) return;
            lock (Gate) Levels[Key(s, kind)] = level + 1;
            int backContext = Settlements.Active ? Settlements.Swap(s) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try { foreach (Building one in group) one.UpdateResources(); }
            finally
            {
                if (Settlements.Active) { Settlements.Swap(backContext); Economy.Ensure(backEconomy); }
            }
            string effect = string.Join(", ", group.Take(1).Select(SupplyText));
            Log.Info("BuildingLevels: settlement " + s + "'s " + kind + " (" + group.Count + " building(s)) level " + level + " -> " + (level + 1)
                     + " for " + CostText(cost) + " at tick " + DeterministicClock.Ticks + ": each " + effect);
            Tell(KindName(b) + " " + group.Count + "개 레벨 " + (level + 1) + ": 하나당 " + effect, Color.YellowGreen);
        }

        /// <summary>A kind's name for the player.</summary>
        public static string KindName(DXEntity e) => IsHouse(e) ? "집" : (e as ZXEntity)?.get_Params()?.Name ?? e?.Template?.Name ?? "건물";

        /// <summary>Settlement <paramref name="s"/> pays <paramref name="cost"/> from its own stock (false: it cannot).</summary>
        internal static bool Pay(int s, ZXResourcesCost cost, string what, Action<string, Color> tell)
        {
            int backContext = Settlements.Active ? Settlements.Swap(s) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                ZXLevelState st = ZXLevelState.get_Current();
                if (st == null) return false;
                if (!st.CanPayResources(cost))
                {
                    Log.Info("BuildingLevels: settlement " + s + " cannot pay " + CostText(cost) + " for " + what);
                    tell("자원이 부족합니다: " + CostText(cost), Color.Orange);
                    return false;
                }
                st.PayResources(cost);
                return true;
            }
            finally
            {
                if (Settlements.Active) { Settlements.Swap(backContext); Economy.Ensure(backEconomy); }
            }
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
        // A level costs no food (user 2026-12-11): a house's food need stays the game's at every level (the FoodNeedPatch of
        // 2026-12-11 morning scaled it).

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
                lock (Gate) if (Levels.Count == 0) return;
                HashSet<DXEntity> all = DXGame.Current?.EntitiesOfTypeSet<Building>();
                if (all == null) return;
                long extra = 0;
                foreach (DXEntity e in all)
                {
                    // The settlement being counted: its buildings are the Player team's now.
                    if (!(e is Building b) || b.Disposed || b.Team != ZXTeamType.Player || b.DisabledManually || b.Infected || !b.CanSupplyResources) continue;
                    int storage = b.get_Params()?.ResourcesStorage ?? 0;
                    if (storage <= 0) continue;
                    int level = LevelOf(b);
                    if (level > 1) extra += Scale(storage, level) - storage;
                }
                if (extra > 0) __instance._TotalResourcesStorage = (int)Math.Min(int.MaxValue, __instance._TotalResourcesStorage + extra);
            }
        }

        // ---------------- sidecar ----------------

        public static void WriteSidecar(StringBuilder sb)
        {
            lock (Gate)
            {
                foreach (var kv in Levels.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (kv.Value <= 1) continue;
                    string[] sk = kv.Key.Split('|');
                    sb.Append("blevel ").Append(sk[0]).Append(' ').Append(sk[1]).Append(' ').Append(kv.Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
                }
                foreach (var kv in OldLevels) // not resolved yet (saved again before the first tick)
                    sb.Append("hlevel ").Append(kv.Key.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(kv.Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
            }
            WallLevels.WriteSidecar(sb);
            UnitLevels.WriteSidecar(sb);
            UnitCards.WriteSidecar(sb);
        }

        /// <summary>A sidecar line of the levels: "blevel" (a kind of building), "hlevel" (one building, older saves), "wlevel" (walls), "ulevel" (a kind of unit).</summary>
        public static bool IsSidecarLine(string key) => key == "blevel" || key == "hlevel" || key == "wlevel" || key == "ulevel" || UnitCards.IsSidecarLine(key);

        public static void ReadSidecarLine(string[] f)
        {
            if (f.Length == 0) return;
            if (f[0] == "wlevel") { WallLevels.ReadSidecarLine(f); return; }
            if (f[0] == "ulevel") { UnitLevels.ReadSidecarLine(f); return; }
            if (UnitCards.IsSidecarLine(f[0])) { UnitCards.ReadSidecarLine(f); return; }
            if (f[0] == "blevel" && f.Length == 4)
            {
                if (!int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) || s <= 0) return;
                if (!int.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int l)) return;
                lock (Gate) Levels[Key(s, f[2])] = Math.Max(1, l);
                return;
            }
            if (f[0] != "hlevel" || f.Length != 3) return;
            if (!ulong.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong id)) return;
            if (!int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int level)) return;
            lock (Gate) OldLevels.Add(new KeyValuePair<ulong, int>(id, Math.Max(1, level)));
        }

        /// <summary>
        /// An older save's per-building levels (first logic tick, every PC, the same sidecar): each kind takes the highest
        /// level one of its buildings had.
        /// </summary>
        private static void ResolveOldLevels()
        {
            List<KeyValuePair<ulong, int>> old;
            lock (Gate) { if (OldLevels.Count == 0) return; old = OldLevels.OrderBy(o => o.Key).ToList(); OldLevels.Clear(); }
            int n = 0;
            foreach (var o in old)
            {
                if (!(DXGame.Current.GetEntityByID(o.Key) is Building b) || b.Disposed || !IsLevelable(b)) continue;
                string key = Key(OwnerOf(b), KindOf(b));
                lock (Gate) if (!Levels.TryGetValue(key, out int have) || have < o.Value) Levels[key] = o.Value;
                n++;
            }
            Log.Info("BuildingLevels: " + n + " of " + old.Count + " per-building level(s) of an older save now count for their kind");
        }

        // ---------------- the button (UI only) ----------------

        /// <summary>
        /// The level-up / strengthening button sits in the game's command panel at the bottom (user 2026-12-11: "아래 건물
        /// 정보 ui에 있는 버튼칸에 추가"; before, a wide button above it hid the view): the first free slot of the 5 × 3
        /// grid, with the upgrade icon, the current level in its corner and the details in its tooltip. Clicking it sends
        /// the lockstep level order(s), as the old button did. UI only.
        /// </summary>
        private sealed class Offer
        {
            public string Title, Description, Key;
            public ZXResourcesCost Cost;
            public int Level;
            public bool Unit, Walls;
            public readonly List<KeyValuePair<ulong, int>> Orders = new List<KeyValuePair<ulong, int>>();
        }

        /// <summary>The Tag of our slot in the command panel.</summary>
        private static readonly object SlotTag = new object();
        private static Offer _shown;
        private static string _shownKey = "", _loggedKey = "";
        private static int _frame, _buttonLogs;

        /// <summary>
        /// What one level more gives, for the button: "일꾼 3→4, 금 12→16" (sums over <paramref name="group"/>). Each
        /// level multiplies by Factor(level), so the next level's number is this one's × Factor(L + 1) / Factor(L).
        /// </summary>
        private static string EffectText(List<Building> group)
        {
            var now = new Dictionary<string, long>();
            var next = new Dictionary<string, long>();
            var order = new List<string>();
            void Add(string name, int v, int level, bool exact = false, int baseValue = 0)
            {
                if (v <= 0 && !(exact && baseValue > 0)) return;
                if (!now.ContainsKey(name)) { now[name] = 0; next[name] = 0; order.Add(name); }
                now[name] += exact ? Scale(baseValue, level) : v;
                next[name] += exact ? Scale(baseValue, level + 1) : (long)Math.Round(v * Factor(level + 1) / Factor(level));
            }
            foreach (Building b in group)
            {
                int l = LevelOf(b);
                Add("일꾼", b.TotalWorkersSupply, l);
                Add("금", b.TotalGoldSupply, l);
                Add("식량", b.TotalFoodSupply, l);
                Add("에너지", b.TotalEnergySupply, l);
                Add("나무", b.TotalWoodSupply, l);
                Add("돌", b.TotalStoneSupply, l);
                Add("철", b.TotalIronSupply, l);
                Add("석유", b.TotalOilSupply, l);
                Add("저장", 0, l, exact: true, baseValue: b.get_Params()?.ResourcesStorage ?? 0);
            }
            return string.Join(", ", order.Select(k => k + " " + now[k] + "→" + next[k]));
        }

        private static ZXResourcesCost Sum(IEnumerable<ZXResourcesCost> costs)
        {
            var t = new ZXResourcesCost();
            foreach (ZXResourcesCost c in costs)
            {
                t.Gold = (int)Math.Min(int.MaxValue, (long)t.Gold + c.Gold);
                t.Wood = (int)Math.Min(int.MaxValue, (long)t.Wood + c.Wood);
                t.Stone = (int)Math.Min(int.MaxValue, (long)t.Stone + c.Stone);
                t.Iron = (int)Math.Min(int.MaxValue, (long)t.Iron + c.Iron);
                t.Oil = (int)Math.Min(int.MaxValue, (long)t.Oil + c.Oil);
            }
            return t;
        }

        /// <summary>The local player's selected buildings (UI only).</summary>
        private static List<Building> SelectedBuildings()
        {
            var list = new List<Building>();
            HashSet<CSelectable> set = CSelectable.AllSelected.GetObjectLocked();
            try { foreach (CSelectable c in set) if (c?.Entity is Building b && !b.Disposed) list.Add(b); }
            finally { CSelectable.AllSelected.ReleaseObjectLocked(); }
            list.Sort((a, b) => a.ID.CompareTo(b.ID));
            return list;
        }

        /// <summary>The button (and the orders it sends) for the local selection; null: none.</summary>
        private static Offer OfferFor(int own)
        {
            if (!Founding.Founded(own)) return null; // the starting unit shows "본부 건설" there; no upgrades before a Command Center
            bool Mine(Building b) => (!Settlements.Active || Settlements.OwnerOf(b) == own) && b.GetComponent<CBuildable>() == null;
            var o = new Offer();
            if (UnitLevels.ButtonShown && CSelectable.get_CurrentEntitySelected() is HumanArmyUnit unit && !unit.Disposed && unit.Team == ZXTeamType.Player
                && (!Settlements.Active || Settlements.OwnerOf(unit) == own))
            {
                // A soldier: its kind of unit, for the whole settlement.
                string uk = UnitLevels.KindOf(unit);
                int ul = UnitLevels.LevelOf(own, uk);
                o.Orders.Add(new KeyValuePair<ulong, int>(unit.ID, ul));
                o.Unit = true;
                o.Level = ul;
                o.Cost = UnitLevels.Cost(unit, ul);
                o.Title = UnitLevels.KindName(unit) + " 강화 " + ul + " → " + (ul + 1) + "단계";
                o.Description = "모든 " + UnitLevels.KindName(unit) + "\n공격력 " + UnitLevels.AttackPercent(uk, ul) + "% → " + UnitLevels.AttackPercent(uk, ul + 1)
                                + "%\n체력 " + UnitLevels.LifePercent(uk, ul) + "% → " + UnitLevels.LifePercent(uk, ul + 1) + "%";
                o.Key = "unit " + uk + " " + ul + " " + CostText(o.Cost);
                return o;
            }
            Building first = CSelectable.get_CurrentEntitySelected() as Building;
            List<Building> selected = SelectedBuildings();
            if (first == null || first.Disposed) first = selected.FirstOrDefault();
            if (first == null || !Mine(first)) return null;
            if (first is CommandCenter)
            {
                int wl = WallLevels.LevelOf(own);
                o.Orders.Add(new KeyValuePair<ulong, int>(first.ID, wl));
                o.Walls = true;
                o.Level = wl;
                o.Cost = WallLevels.Cost(wl);
                o.Title = "벽 강화 " + wl + " → " + (wl + 1) + "단계";
                o.Description = "모든 벽과 성문\n내구도 " + WallLevels.Percent(wl) + "% → " + WallLevels.Percent(wl + 1) + "%";
                o.Key = "walls " + wl + " " + CostText(o.Cost);
                return o;
            }
            if (!IsLevelable(first)) return null;
            // The level belongs to the kind: every own building of it levels up together.
            string kind = KindOf(first);
            int lv = LevelOf(own, kind);
            List<Building> group = OfKind(own, kind);
            o.Orders.Add(new KeyValuePair<ulong, int>(first.ID, lv));
            o.Level = lv;
            o.Cost = KindCost(group, first, lv);
            string effect = EffectText(group.Where(b => b.GetComponent<CBuildable>() == null).ToList());
            o.Title = KindName(first) + " 레벨업 " + lv + " → " + (lv + 1);
            o.Description = KindName(first) + " " + group.Count + "개 모두" + (effect.Length > 0 ? "\n" + effect.Replace(", ", "\n") : "");
            o.Key = "building " + kind + " " + lv + " " + group.Count + " " + effect + " " + CostText(o.Cost);
            return o;
        }

        /// <summary>The button's text as the old floating button had it (logs and tests).</summary>
        private static string TextOf(Offer o) => o.Title + " (" + CostText(o.Cost) + ") · " + o.Description.Replace("\n", ", ");

        /// <summary>Every few frames: when the button would change (a level, a cost, the selection), the panel is refreshed.</summary>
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
            if (!Founding.Enabled) { _shown = null; _shownKey = ""; return; }
            TestSend();
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            if (level == null || !DeterminismTest.LevelReady) return;
            Offer o = LocalOffer();
            string key = o?.Key ?? "";
            if (key == _shownKey) return;
            try { level.UpdateCommands(); } // the postfix below puts the new button in
            catch (Exception ex) { Log.Error("BuildingLevels: refreshing the command panel failed", ex); }
        }

        private static Offer LocalOffer()
        {
            int own = Founding.SettlementOf(Net.Lockstep.LocalPlayer);
            if (own <= 0 || Defeat.HasFallen(own)) return null;
            return OfferFor(own);
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.UpdateCommands))]
        private static class PanelPatch
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.Low)] // after the view-only patch has emptied someone else's panel
            private static void Postfix(ZXSystem_GameLevel __instance)
            {
                try { Fill(__instance); }
                catch (Exception ex) { Log.Error("BuildingLevels: the command panel button failed", ex); _shown = null; }
            }
        }

        private static void Fill(ZXSystem_GameLevel level)
        {
            _shown = null;
            _shownKey = "";
            if (!Founding.Enabled || !DeterminismTest.LevelReady || level._CommandsControl == null) return;
            Offer o = LocalOffer();
            if (o == null) return;
            _shownKey = o.Key; // also when not shown below: no refresh until something changes
            if (level._CurrentCommand != null || level._SelectedCommandCategory != ZXCommandCategory.None) return; // a target to pick, or a build menu tab
            ZXControlCommand slot = null;
            for (int y = 0; y < 3 && slot == null; y++) // the first free slot, row by row
                for (int x = 0; x < 5 && slot == null; x++)
                    if (!level._CommandsControl[x, y].Visible) slot = level._CommandsControl[x, y];
            if (slot == null) { if (_buttonLogs++ < 30) Log.Info("BuildingLevels: no free slot in the command panel for \"" + o.Title + "\""); return; }
            slot.Reset();
            slot.Text = o.Walls ? "벽 강화" : o.Unit ? "강화" : "레벨업";
            slot.Image = o.Walls ? Images.Icons.get__IconRepair() : Images.Icons.get__IconUpgrade();
            slot.Help = new ZXHelp(o.Title, o.Description, null, null, null, level._PlaceHelpCommands) { ResourcesCost = o.Cost };
            slot.Tag = SlotTag;
            slot.ShowCount = true;
            slot.Count = o.Level;
            slot.Visible = true;
            slot.Enabled = true;
            slot.Update();
            _shown = o;
            if (o.Key != _loggedKey && _buttonLogs++ < 30) Log.Info("BuildingLevels: button \"" + TextOf(o) + "\"");
            _loggedKey = o.Key;
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel._CommandsManager_OnOptionActivated))]
        private static class ClickPatch
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(ZXControlCommand cc)
            {
                if (cc?.Tag != SlotTag) return true;
                try
                {
                    Offer o = _shown;
                    if (o != null) foreach (var order in o.Orders) Submit(order.Key, order.Value);
                }
                catch (Exception ex) { Log.Error("BuildingLevels: sending the order failed", ex); }
                return false;
            }
        }

        /// <summary>The level load: nothing of the last game's button stays.</summary>
        private static void Remove()
        {
            _shown = null;
            _shownKey = "";
        }

        // ---------------- test (TestHouseUpgradeAtTick) ----------------

        /// <summary>The second player's (orders and new entities keep their owner); a game of one: the only one.</summary>
        private static int TestSettlement => Settlements.Active ? 2 : 1;
        private static Structure _test, _testTwin;
        private static readonly List<Structure> _testOthers = new List<Structure>();
        private static readonly Dictionary<string, int> _testSubmitted = new Dictionary<string, int>();
        private static HumanArmyUnit _testUnit;
        private static int _testUnitSent;
        private static Structure _testDoorWall;
        private static bool _testDoorShown;
        private static long _testSubmittedAt;

        /// <summary>
        /// Logic tick, every PC: at the test tick a tent and a sawmill (by the most trees) of the test settlement, with
        /// resources to spare; its player's window then levels both to <see cref="TestLevel"/> with real orders (TestSend),
        /// and 300 ticks later the game's own upgrade makes the tent a wooden house.
        /// </summary>
        public static void OnTickEnd(long tick, long at)
        {
            ResolveOldLevels(); // an older save's lines, once (nothing to do afterwards)
            UnitCards.OnTickEnd(tick, at);
            if (at <= 0 || tick < at) return;
            long t = tick - at;
            if (t == 0) Place();
            if (t > 0 && t % 150 == 0) ReportAll("t+" + t); // also after a resync or rejoin, which starts the test over
            if (_test == null) return;
            if (t % 30 == 0 && t <= 450) Report("t+" + t);
            if (t == 300) StartUpgrade();
            if (t == 310) { CBuildable b = Current().GetComponent<CBuildable>(); if (b != null) b.BuildingFactor = 0.99f; }
            if (t == 600)
            {
                // The zombies' attack as on day 50 (+71 %, in the test +50 %): the blows of the zombies below are logged
                // with what their target really loses (user 2026-12-13: applied to the units, not only shown).
                WallLevels.TestZombieAttack = 50;
                WallLevels.TestZombieLogs = 4;
                WallTest();
                UnitTest();
                UnitCards.Test(_testUnit);
            }
            if (t > 600 && t <= 900 && t % 60 == 0) WallReport("t+" + t);
        }

        /// <summary>The test raises its settlement's walls to this level (level 3 costs more wood than a 50 storage holds).</summary>
        private const int TestWallLevel = 2;
        private static Structure _testWall;
        private static CommandCenter _testCc;
        private static int _testWallSent;
        private static int _testWallLife;

        /// <summary>
        /// Test (t+600): the test settlement's walls are at <see cref="TestWallLevel"/> by now (TestSend). A blow of 100
        /// must take 100 / 1.5 = 67; a zombie next to the wall must not stop a repair; the repair then runs 1.5 times the
        /// game's speed (WallReport).
        /// </summary>
        /// <summary>The test wall, or what stands on its cell now (the game may swap a wall for another piece).</summary>
        private static Structure TestWallNow()
        {
            if (_testWall == null || !_testWall.Disposed) return _testWall;
            Point cell = _testWall.Cell;
            Structure now = DXGame.Current.EntitiesOfType(typeof(Structure)).OfType<Structure>()
                .Where(s => !s.Disposed && s.CellArea.Contains(cell)).OrderBy(s => s.ID).FirstOrDefault();
            Log.Info("WallLevels test: the wall #" + _testWall.ID + " at " + cell + " is gone; there now: " + (now == null ? "nothing" : now.Template?.Name + " #" + now.ID + ", a wall " + WallLevels.IsWall(now)));
            if (now != null) _testWall = now;
            return now;
        }

        private static void WallTest()
        {
            Structure w = TestWallNow();
            if (w == null || w.Disposed || !(w.get_CLife() is CLife life)) { Log.Info("WallLevels test: no wall"); return; }
            int s = TestSettlement, level = WallLevels.LevelOf(s), pct = WallLevels.WallPercent(w);
            int before = life.Life;
            life.AddDamage(100, false, ZXDamageType.None);
            life.Entity_EventOnUpdate(); // the blow lands now (CLife applies its offset in its update)
            int took = before - life.Life;
            Log.Info("WallLevels test: settlement " + s + " walls level " + level + " (" + pct + "%): a blow of 100 took " + took + " (expected " + (100 * 100 + pct / 2) / pct + ")"
                     + "; zombies today " + WallLevels.ZombiePercent() + "% (day " + (ZXLevelState.get_Current()?.ColonyDays ?? 0) + ")");
            life.AddDamage(life.Life / 2 * pct / 100, false, ZXDamageType.None);
            life.Entity_EventOnUpdate();
            // A zombie right next to it.
            Point cell = w.CellArea.GetAdjacentCells().FirstOrDefault(c => DXWorldGrid.EntitiesAtCell(c.X, c.Y, uint.MaxValue).Count == 0);
            if (EntityTemplates.Zombies.get_ZombieWeakA().CreateInstance() is Zombie z && cell != Point.Empty)
            {
                z.Cell = cell;
                z.AddToScene();
                Log.Info("WallLevels test: zombie #" + z.ID + " at " + cell + " next to the wall at " + w.Cell);
            }
            Repair repair = w.get_CCommandable()?.AvailableCommands?.OfType<Repair>().FirstOrDefault();
            if (repair == null) { Log.Info("WallLevels test: the wall has no repair command"); return; }
            int back = Settlements.Active ? Settlements.Swap(s) : 0;
            int backEconomy = Settlements.Active ? Economy.Loaded : 0;
            try
            {
                ZXLevelState st = ZXLevelState.get_Current(); // the level-ups spent the stock: enough for the repair
                st.Gold += 1000; st.Wood += 50; st.Stone += 50; st.Iron += 50;
                bool near = w.HasNearEnemies, enabled = repair.IsEnabledFor((ZXEntity)w);
                Log.Info("WallLevels test: wall life " + life.Life + "/" + w.get_Params().Life + ", enemies near " + near + ", repair allowed " + enabled
                         + (enabled ? "" : " (" + repair.MessageReasonNotEnabled + ")") + "; the game repairs " + Math.Max(1, w.get_Params().Life / Math.Max(1, w.get_Params().BuildingTime))
                         + " a second, at this level " + Math.Max(1, w.get_Params().Life / Math.Max(1, w.get_Params().BuildingTime)) * pct / 100);
                if (enabled) repair.Execute((ZXEntity)w, default(ZXCommandTarget));
            }
            finally { if (Settlements.Active) { Settlements.Swap(back); Economy.Ensure(backEconomy); } }
            _testWallLife = life.Life;
        }

        private static void WallReport(string when)
        {
            Structure w = TestWallNow();
            if (w == null || w.Disposed || !(w.get_CLife() is CLife life)) { Log.Info("WallLevels test " + when + ": no wall"); return; }
            if (_testDoorWall != null && !_testDoorWall.Disposed && when == "t+720")
                Log.Info("EntranceWallMeters test " + when + ": entrance wall #" + _testDoorWall.ID + " life bar shown " + (_testDoorWall.get_CLife()?._OLifeMeter is var m && m != null && !m.Suppressed)
                         + ", under the mouse " + ReferenceEquals(ZXSystem_GameLevel.get_Current()?.MouseEntity, _testDoorWall) + "; the other test wall's " + (_testWall?.get_CLife()?._OLifeMeter is var m2 && m2 != null && !m2.Suppressed));
            Log.Info("WallLevels test " + when + ": wall life " + life.Life + "/" + w.get_Params().Life + " (+" + (life.Life - _testWallLife) + " since t+600), repairing "
                     + (w is Structure st && st.IsBeingRepaired) + ", walls level " + WallLevels.LevelOf(TestSettlement));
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
                Structure Put(DXEntityTemplate template, Func<Structure, int> score, bool gameCheck = true)
                {
                    var s = template.CreateInstance() as Structure;
                    Point best = Point.Empty;
                    int bestScore = int.MinValue;
                    for (int x = cc.Cell.X - 40; x <= cc.Cell.X + 40; x++)
                        for (int y = cc.Cell.Y - 40; y <= cc.Cell.Y + 40; y++)
                        {
                            if (x < 0 || y < 0) continue;
                            s.Cell = new Point(x, y);
                            if (!InRoom(s) || (gameCheck && !s.CanBeBuiltAtCell(x, y)) || !Clear(s)) continue;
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
                // A farm (user 2026-12-12: "농장을 레벨업해도 어느순간 식량이 늘지 않는 버그"): its food must follow its level.
                Structure farm = Put(EntityTemplates.Buildings.get_Farm(), Near);
                if (farm != null) _testOthers.Add(farm);
                // Every other kind that gives something (user 2026-12-12: "모든 건물 레벨업이 자원획득 표시에 제대로 표기되는지"):
                // stone and iron, energy, hunted food.
                Structure quarry = Put(EntityTemplates.Buildings.get_Quarry(), s => terrain.GetResourcesAtAreaFor(s.CellArea, s).Stone * 1000 + Near(s));
                if (quarry != null) _testOthers.Add(quarry);
                Structure mill2 = Put(EntityTemplates.Buildings.get_MillWood(), Near);
                if (mill2 != null) _testOthers.Add(mill2);
                Structure hunter = Put(EntityTemplates.Buildings.get_HunterCottage(), s => terrain.GetResourcesAtAreaFor(s.CellArea, s).Food * 1000 + Near(s));
                if (hunter != null) _testOthers.Add(hunter);
                UI.DevMode.AddTestStorage(TestSettlement, 20000); // the level prices outgrow a small warehouse
                _test = Put(EntityTemplates.Buildings.get_TentHouse(), Near);
                _testTwin = Put(EntityTemplates.Buildings.get_TentHouse(), Near); // levels with _test: two selected tents, one click
                _testWall =Put(EntityTemplates.Buildings.get_WallStone(), Near, gameCheck: false);
                Log.Info("WallLevels test: " + (_testWall == null ? "no wall placed" : "wall #" + _testWall.ID + " (" + _testWall.GetType().Name + ") at " + _testWall.Cell + ", a wall " + WallLevels.IsWall(_testWall)
                                                + ", life " + (_testWall.get_CLife()?.Life.ToString() ?? "none")));
                _testCc = cc;
                // A wall at an entrance: its life bar always shows (EntranceWallMeters).
                Point door = Founding.EntranceCellsOf(cc.Cell).Where(c => DXWorldGrid.EntitiesAtCell(c.X, c.Y, uint.MaxValue).Count == 0)
                    .OrderBy(c => Math.Abs(c.X - cc.Cell.X) + Math.Abs(c.Y - cc.Cell.Y)).ThenBy(c => c.X).ThenBy(c => c.Y).FirstOrDefault();
                if (door != Point.Empty && EntityTemplates.Buildings.get_WallStone().CreateInstance() is Structure dw)
                {
                    dw.Cell = door;
                    dw.AddToScene();
                    _testDoorWall = dw;
                }
                Log.Info("EntranceWallMeters test: " + (_testDoorWall == null ? "no wall placed" : "wall #" + _testDoorWall.ID + " at " + _testDoorWall.Cell + ", near an entrance " + Founding.NearEntrance(_testDoorWall.Cell))
                         + "; the other test wall near an entrance " + (_testWall != null && Founding.NearEntrance(_testWall.Cell)));
                // A ranger of the test settlement, next to the Command Center (unit strengthening).
                Point free = cc.CellArea.GetAdjacentCells().Where(c => DXWorldGrid.EntitiesAtCell(c.X, c.Y, uint.MaxValue).Count == 0)
                    .OrderBy(c => c.Y).ThenBy(c => c.X).FirstOrDefault();
                if (free != Point.Empty && EntityTemplates.Units.get_Ranger().CreateInstance() is HumanArmyUnit ranger)
                {
                    ranger.Cell = free;
                    ranger.AddToScene();
                    _testUnit = ranger;
                    Log.Info("UnitLevels test: ranger #" + ranger.ID + " at " + free + ", owner " + OwnerOf(ranger) + ", cost of level 1 -> 2: " + CostText(UnitLevels.Cost(ranger, 1)));
                }
                else Log.Info("UnitLevels test: no ranger placed");
                ZXLevelState st = ZXLevelState.get_Current();
                st.UpdateResourcesStats(); // the warehouse's storage, before the stock that fills it
                st.Wood += 5000; st.Stone += 5000; st.Iron += 5000; st.Gold += 50000; st.Oil += 500; // oil: the unit cards' reroll
                if (_test != null) Log.Info("BuildingLevels test: tent #" + _test.ID + " at " + _test.Cell + ", owner " + Settlements.OwnerOf(_test) + ", cost of level 1 -> 2: " + CostText(Cost(_test, 1))
                                            + "; " + string.Join(", ", _testOthers.Select(o => o.Template?.Name + " #" + o.ID + " at " + o.Cell)));
            }
            finally { if (Settlements.Active) { Settlements.Swap(back); Economy.Ensure(backEconomy); } }
        }

        /// <summary>
        /// Test: what a test building's resource generation really adds to its settlement's stock (CResourceGenerator,
        /// every 28 s, with the entity's own settlement loaded) next to the supply its panel and the top bar show (user
        /// 2026-12-13: the levels must count, not only show). The Command Center adds the settlement's gold income.
        /// </summary>
        [HarmonyPatch(typeof(CResourceGenerator), nameof(CResourceGenerator.Entity_EventOnUpdate))]
        private static class GenerationTestPatch
        {
            private static int _logs;

            private static bool Watched(CResourceGenerator g) =>
                g?.Entity is Building b && (b == _testCc || b == _test || _testOthers.Contains(b));

            [HarmonyPrefix]
            private static void Prefix(CResourceGenerator __instance, out long[] __state)
            {
                __state = null;
                if (_test == null || _logs >= 20 || !Watched(__instance)) return;
                ZXLevelState st = ZXLevelState.get_Current();
                if (st != null) __state = new long[] { st.Wood, st.Stone, st.Iron, st.Oil, st.Gold };
            }

            [HarmonyPostfix]
            private static void Postfix(CResourceGenerator __instance, long[] __state)
            {
                if (__state == null) return;
                ZXLevelState st = ZXLevelState.get_Current();
                if (st == null) return;
                long[] now = { st.Wood, st.Stone, st.Iron, st.Oil, st.Gold };
                if (now.SequenceEqual(__state)) return;
                _logs++;
                var b = (Building)__instance.Entity;
                string[] names = { "wood", "stone", "iron", "oil", "gold" };
                int[] supply = { b.TotalWoodSupply, b.TotalStoneSupply, b.TotalIronSupply, b.TotalOilSupply, b is CommandCenter ? st.GoldGeneratedByCommandCenter : b.TotalGoldSupply };
                Log.Info("BuildingLevels test: " + b.Template?.Name + " #" + b.ID + " level " + LevelOf(b) + " generated at tick " + DeterministicClock.Ticks + ": "
                         + string.Join(", ", Enumerable.Range(0, 5).Where(i => now[i] != __state[i] || supply[i] != 0)
                             .Select(i => names[i] + " +" + (now[i] - __state[i]) + " (" + (b is CommandCenter && i == 4 ? "income " : "supply ") + supply[i] + ")"))
                         + " | top bar income wood " + st.WoodProduction + " stone " + st.StoneProduction + " gold " + st.GoldProduction);
            }

            internal static void Reset() => _logs = 0;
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
            List<KeyValuePair<string, int>> levels;
            lock (Gate) levels = Levels.OrderBy(k => k.Key, StringComparer.Ordinal).ToList();
            foreach (var kv in levels)
            {
                if (kv.Value <= 1) continue;
                string[] sk = kv.Key.Split('|');
                List<Building> group = OfKind(int.Parse(sk[0], CultureInfo.InvariantCulture), sk[1]);
                parts.Add("settlement " + sk[0] + " " + sk[1] + " level " + kv.Value + " (" + group.Count + " building(s)" + (group.Count > 0 ? ", each " + SupplyText(group[0]) : "") + ")");
            }
            Log.Info("BuildingLevels test " + when + ": " + parts.Count + " kind(s) above level 1" + (parts.Count > 0 ? ": " + string.Join("; ", parts) : "")
                     + "; walls " + WallLevels.Count + ", unit kinds " + UnitLevels.Count);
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
                         + " food " + st._FoodUsed + "/" + st._TotalFood + " storage " + st._TotalResourcesStorage + " gold " + st.Gold + " wood " + st.Wood
                         // The top bar's income (UpdateResourcesStats) and the house's own numbers (user 2026-12-12: do the
                         // levels show in the income?).
                         + " | income wood " + st.WoodProduction + " stone " + st.StoneProduction + " iron " + st.IronProduction + " oil " + st.OilProduction
                         + " gold " + st.GoldProduction + " energy " + st._EnergyUsed + "/" + st._TotalEnergy
                         + (h.get_Params() is ZXEntityDefaultParams hp ? " | house params colonists " + hp.Colonists + " workers " + hp.WorkersSupply + " gold " + hp.GoldGen + " gold/colonist " + hp.GoldGenPerColonist : ""));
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
                if (_testTwin != null && !_testTwin.Disposed && _testTwin.get_CSelectable() != null) _testTwin.get_CSelectable().Selected = true; // "집 레벨업 2개 ..."
                try { ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(_test.Cell, 30); } catch { }
            }
            // Once the levels are done, the camera on the entrance wall (its life bar shows without the mouse).
            if (!_testDoorShown && _testDoorWall != null && !_testDoorWall.Disposed && _testSubmitted.Count > 0 && DeterministicClock.Ticks > _testSubmittedAt + 150)
            {
                _testDoorShown = true;
                CSelectable.UnSelectAll();
                try { ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(_testDoorWall.Cell, 30); } catch { }
            }
            if (DeterministicClock.Ticks < _testSubmittedAt + 30) return;
            // The walls first (on the Command Center, to TestWallLevel), before the buildings spend the gold.
            int walls = WallLevels.LevelOf(TestSettlement);
            if (_testCc != null && !_testCc.Disposed && walls < TestWallLevel && _testWallSent < walls)
            {
                _testWallSent = walls;
                _testSubmittedAt = DeterministicClock.Ticks;
                Submit(_testCc.ID, walls);
                return;
            }
            // The ranger's kind to level 2 (one order on the soldier).
            if (UnitLevels.ButtonShown && _testUnit != null && !_testUnit.Disposed && _testUnitSent == 0)
            {
                _testUnitSent = 1;
                _testSubmittedAt = DeterministicClock.Ticks;
                Submit(_testUnit.ID, UnitLevels.LevelOf(TestSettlement, UnitLevels.KindOf(_testUnit)));
                return;
            }
            foreach (Structure h in new[] { _test }.Concat(_testOthers))
            {
                if (h == null || h.Disposed) continue;
                string kind = KindOf(h);
                int level = LevelOf(h);
                _testSubmitted.TryGetValue(kind, out int sent);
                if (level >= TestLevel || sent >= level) continue;
                _testSubmitted[kind] = level;
                _testSubmittedAt = DeterministicClock.Ticks;
                Submit(h.ID, level);
                if (level == 2 && h == _test) Submit(h.ID, level); // a double click: still one level
                // The other tent's order for the same level (another window's click): the kind is past it, no second payment.
                if (h == _test && _testTwin != null && !_testTwin.Disposed) Submit(_testTwin.ID, level);
            }
        }

        /// <summary>
        /// Test (t+600): the ranger's kind is at level 2 (125%): a blow of 100 takes 80, and the ranger's attacks carry
        /// 1.25 times their damage; the twin tent shares the tents' level.
        /// </summary>
        private static void UnitTest()
        {
            if (_testTwin != null && _test != null)
                Log.Info("BuildingLevels test: tents share the level: #" + _test.ID + " level " + LevelOf(Current()) + ", #" + _testTwin.ID + " level " + LevelOf(_testTwin));
            HumanArmyUnit u = _testUnit;
            if (u == null || u.Disposed || !(u.get_CLife() is CLife life)) { Log.Info("UnitLevels test: no ranger"); return; }
            int pct = UnitLevels.LifePercentOf(u);
            UnitLevels.TestWatch = u.ID; // its shots at the wall test's zombie are logged (UnitLevels.AttackPatch)
            string shot = "its shots: see \"UnitLevels test: attack\"";
            int before = life.Life; // a ranger has about 60 life: a blow of 40
            life.AddDamage(40, false, ZXDamageType.None);
            life.Entity_EventOnUpdate();
            Log.Info("UnitLevels test: settlement " + TestSettlement + "'s " + UnitLevels.KindOf(u) + " level " + UnitLevels.LevelOf(TestSettlement, UnitLevels.KindOf(u)) + " (" + pct + "%): a blow of 40 took "
                     + (before - life.Life) + " of " + before + " (expected " + (pct > 100 ? (40 * 100 + pct / 2) / pct : 40) + "); " + shot + "; units of other settlements "
                     + string.Join(", ", Enumerable.Range(1, 2).Where(o => o != TestSettlement).Select(o => o + ": level " + UnitLevels.LevelOf(o, UnitLevels.KindOf(u)))));
        }
    }
}
