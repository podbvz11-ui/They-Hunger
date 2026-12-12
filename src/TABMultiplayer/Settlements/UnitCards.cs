using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;
using ZX.Behaviours;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// They Hunger's unit cards (user 2026-12-12), in place of the unit strengthening (UnitLevels): the Command Center's
    /// "카드 뽑기" button costs gold, more with every draw, and offers three random cards in the game's mayor window. A
    /// card strengthens one kind of soldier of the settlement (ranger, soldier, sniper, Lucifer, Thanatos, Titan,
    /// mutant) in attack, attack speed or, rarely, range, by its rarity: common (white), uncommon (green), rare (blue),
    /// epic (purple), unique (yellow), legendary (red). Any kind can come, also one the player does not use: "원하는
    /// 카드가 나오지 않고 다른카드가 나오는것이 도파민의 요소". A reroll costs wood, stone, iron and oil, doubling with each
    /// reroll of the same draw; picking a card starts the next draw's rerolls at the first price. No life: a soldier
    /// that needs life means the walls are broken already. The game does not stop while the window is open.
    ///
    ///  - attack: ZXCommand.PerformAttackEffectOnTarget (melee, shots and projectiles), as UnitLevels;
    ///  - attack speed: the waits of the attack in the behaviour tree (prepare, before, during and after the shot) are
    ///    divided by it (SpeedPatch);
    ///  - range: the game's own range bonus of a unit (ZXEntity.RangeBonus, a whole number of cells, which towers use
    ///    too): the card's percent of the unit's attack range, rounded down, set every second (SyncRange). At most
    ///    <see cref="RangeCap"/> % (user: a long range would break the defence feel), and range cards are rare.
    ///
    /// Simulation: draws, rerolls and picks are lockstep orders (InputCapture kind Card) applied on every PC at the same
    /// tick; the cards come from a random generator seeded by the settlement, the draw, the reroll and the tick. The
    /// bonuses are read through a snapshot replaced whole on a change (attacks and behaviours run on several threads).
    /// Saves keep everything in the sidecar ("ucard", "udraw", "uoffer").
    /// </summary>
    internal static class UnitCards
    {
        public enum Stat { Attack = 0, Speed = 1, Range = 2 }

        public sealed class Card
        {
            public string Kind;
            public Stat Stat;
            public int Rarity, Value;
        }

        // ---------------- the tables (Claude 2026-12-12; tune with play) ----------------

        /// <summary>The kinds a card can strengthen (Template names, as UnitLevels).</summary>
        public static readonly string[] Kinds = { "Ranger", "SoldierRegular", "Sniper", "Lucifer", "Thanatos", "Titan", "Mutant" };

        public static readonly string[] RarityNames = { "커먼", "언커먼", "레어", "에픽", "유니크", "레전더리" };

        public static readonly Color[] RarityColors =
        {
            Color.FromArgb(235, 235, 235), Color.FromArgb(70, 220, 70), Color.FromArgb(70, 150, 255),
            Color.FromArgb(190, 90, 255), Color.FromArgb(255, 210, 40), Color.FromArgb(255, 60, 50),
        };

        /// <summary>Chance of each rarity, per mille (sums to 1000).</summary>
        public static readonly int[] RarityPermille = { 400, 280, 170, 90, 45, 15 };

        /// <summary>Chance of each stat, per mille: attack, attack speed, range (rare).</summary>
        public static readonly int[] StatPermille = { 550, 400, 50 };

        /// <summary>What a card adds, in percent, per stat and rarity.</summary>
        public static readonly int[][] Values =
        {
            new[] { 4, 6, 9, 13, 18, 25 },  // attack
            new[] { 3, 5, 7, 10, 14, 20 },  // attack speed
            new[] { 5, 7, 10, 13, 17, 22 }, // range
        };

        /// <summary>A kind's range bonus stops here, in percent of its attack range.</summary>
        public const int RangeCap = 30;

        /// <summary>Draw n (0-based) costs DrawGoldBase + n × DrawGoldStep gold.</summary>
        public const int DrawGoldBase = 300, DrawGoldStep = 150;

        /// <summary>The first reroll of a draw: wood, stone, iron, oil; each further reroll of it doubles.</summary>
        public static readonly int[] RerollBase = { 40, 40, 20, 5 };

        public static string StatName(Stat s) => s == Stat.Attack ? "공격력" : s == Stat.Speed ? "공격 속도" : "사거리";

        // ---------------- state ----------------

        private sealed class State
        {
            public int Draws, Rerolls;
            public Card[] Offer;
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();
        private static readonly Dictionary<string, int[]> Bonus = new Dictionary<string, int[]>(StringComparer.Ordinal);
        /// <summary>Read on many threads: replaced whole on a change, never changed in place.</summary>
        private static volatile Dictionary<string, int[]> _bonus = new Dictionary<string, int[]>(StringComparer.Ordinal);
        private static volatile bool _anyRange;

        public static void Clear()
        {
            lock (Gate)
            {
                States.Clear();
                Bonus.Clear();
                Publish();
            }
            while (Ui.TryDequeue(out _)) { }
            _testStep = 0;
            _testAt = 0;
            _testWaitLogs = 0;
            _testDamageLogs = 0;
            TestWatch = 0;
        }

        /// <summary>Under Gate: the threads' copy.</summary>
        private static void Publish()
        {
            _bonus = Bonus.ToDictionary(k => k.Key, k => (int[])k.Value.Clone(), StringComparer.Ordinal);
            _anyRange = Bonus.Values.Any(b => b[(int)Stat.Range] > 0);
        }

        private static string Key(int s, string kind) => s.ToString(CultureInfo.InvariantCulture) + "|" + kind;

        public static string KindOf(DXEntity e) => e?.Template?.Name ?? "?";

        /// <summary>A kind's bonus in a settlement, in percent.</summary>
        public static int BonusOf(int s, string kind, Stat stat) => _bonus.TryGetValue(Key(s, kind), out int[] b) ? b[(int)stat] : 0;

        /// <summary>A player's soldier's bonus, in percent (0: none, or not a player's soldier).</summary>
        public static int BonusOf(DXEntity e, Stat stat)
        {
            if (_bonus.Count == 0 || !(e is HumanArmyUnit u) || u.Team != ZXTeamType.Player) return 0;
            return BonusOf(BuildingLevels.OwnerOf(u), KindOf(u), stat);
        }

        public static int Draws(int s) { lock (Gate) return States.TryGetValue(s, out State st) ? st.Draws : 0; }

        public static bool HasOffer(int s) { lock (Gate) return States.TryGetValue(s, out State st) && st.Offer != null; }

        public static ZXResourcesCost DrawCost(int draws) =>
            new ZXResourcesCost { Gold = (int)Math.Min(int.MaxValue, DrawGoldBase + (long)DrawGoldStep * Math.Max(0, draws)) };

        public static ZXResourcesCost RerollCost(int rerolls)
        {
            long f = 1L << Math.Min(20, Math.Max(0, rerolls));
            int T(int v) => (int)Math.Min(int.MaxValue, v * f);
            return new ZXResourcesCost { Wood = T(RerollBase[0]), Stone = T(RerollBase[1]), Iron = T(RerollBase[2]), Oil = T(RerollBase[3]) };
        }

        private static long OfferKey(State st) => (long)st.Draws * 1000 + st.Rerolls;

        // ---------------- the cards ----------------

        /// <summary>Three cards (no two of the same kind and stat if it can be helped), the same on every PC.</summary>
        private static Card[] Generate(int s, int draws, int rerolls, long tick)
        {
            uint h = 2166136261;
            foreach (char c in "card|" + s + "|" + draws + "|" + rerolls + "|" + tick) { h ^= c; h *= 16777619; }
            var r = new Random((int)(h & 0x7fffffff));
            var cards = new List<Card>();
            for (int i = 0; i < 3; i++)
            {
                Card card = null;
                for (int tries = 0; tries < 20; tries++)
                {
                    card = One(s, r);
                    if (!cards.Any(o => o.Kind == card.Kind && o.Stat == card.Stat)) break;
                }
                cards.Add(card);
            }
            return cards.ToArray();
        }

        private static Card One(int s, Random r)
        {
            string kind = Kinds[r.Next(Kinds.Length)];
            int p = r.Next(1000);
            Stat stat = p < StatPermille[0] ? Stat.Attack : p < StatPermille[0] + StatPermille[1] ? Stat.Speed : Stat.Range;
            int range = BonusOf(s, kind, Stat.Range);
            if (stat == Stat.Range && range >= RangeCap) stat = r.Next(2) == 0 ? Stat.Attack : Stat.Speed;
            int q = r.Next(1000), rarity = 0;
            for (int acc = RarityPermille[0]; rarity < RarityPermille.Length - 1 && q >= acc; acc += RarityPermille[++rarity]) { }
            int value = Values[(int)stat][rarity];
            if (stat == Stat.Range) value = Math.Max(1, Math.Min(value, RangeCap - range));
            return new Card { Kind = kind, Stat = stat, Rarity = rarity, Value = value };
        }

        private static string Text(Card c) => "[" + RarityNames[c.Rarity] + "] " + KindName(c.Kind) + " " + StatName(c.Stat) + " +" + c.Value + "%";

        private static string LogText(Card c) => c.Kind + " " + c.Stat + " +" + c.Value + "% (" + RarityNames[c.Rarity] + ")";

        // ---------------- the orders (lockstep, every PC, frame start) ----------------

        public const int Draw = 0, Pick = 1, Reroll = 2;

        /// <summary>UI: the local player's order.</summary>
        public static void Submit(int action, long key, int index = -1)
        {
            Net.Lockstep.SubmitLocal(new InputCapture.InputEvent { Kind = InputCapture.Kind.Card, Slot = action, ObjEntity = (ulong)Math.Max(0, key), CommandId = index });
            Log.Info("UnitCards: order " + (action == Draw ? "draw" : action == Pick ? "pick " + index : "reroll") + " sent for " + key);
        }

        public static void Apply(int player, int action, long key, int index)
        {
            int s = Founding.SettlementOf(player);
            if (!Founding.Enabled || s <= 0 || !Founding.Founded(s) || Defeat.HasFallen(s)) return;
            bool own = Founding.SettlementOf(Net.Lockstep.LocalPlayer) == s;
            void Tell(string text, Color color) { if (own) Message(text, color); }
            State st;
            lock (Gate) { if (!States.TryGetValue(s, out st)) States[s] = st = new State(); }
            long tick = DeterministicClock.Ticks;
            switch (action)
            {
                case Draw:
                {
                    if (st.Offer != null) { if (own) Ui.Enqueue(() => ShowWindow(s)); return; } // the cards wait for a pick
                    if (key != st.Draws) { Log.Info("UnitCards: settlement " + s + " drew " + st.Draws + " already (order for " + key + ")"); return; }
                    ZXResourcesCost cost = DrawCost(st.Draws);
                    if (!BuildingLevels.Pay(s, cost, "a card draw", Tell)) return;
                    lock (Gate) { st.Draws++; st.Rerolls = 0; st.Offer = Generate(s, st.Draws, 0, tick); }
                    Log.Info("UnitCards: settlement " + s + " draw " + st.Draws + " for " + cost.Gold + " gold at tick " + tick + ": " + string.Join(", ", st.Offer.Select(LogText)));
                    if (own) Ui.Enqueue(() => ShowWindow(s));
                    return;
                }
                case Reroll:
                {
                    if (st.Offer == null || key != OfferKey(st)) { Log.Info("UnitCards: settlement " + s + " reroll for " + key + " ignored (offer " + (st.Offer == null ? "none" : OfferKey(st).ToString(CultureInfo.InvariantCulture)) + ")"); return; }
                    ZXResourcesCost cost = RerollCost(st.Rerolls);
                    if (!BuildingLevels.Pay(s, cost, "a card reroll", Tell)) return;
                    lock (Gate) { st.Rerolls++; st.Offer = Generate(s, st.Draws, st.Rerolls, tick); }
                    Log.Info("UnitCards: settlement " + s + " reroll " + st.Rerolls + " of draw " + st.Draws + " at tick " + tick + ": " + string.Join(", ", st.Offer.Select(LogText)));
                    if (own) Ui.Enqueue(() => ShowWindow(s));
                    return;
                }
                case Pick:
                {
                    if (st.Offer == null || key != OfferKey(st) || index < 0 || index >= st.Offer.Length) { Log.Info("UnitCards: settlement " + s + " pick " + index + " for " + key + " ignored"); return; }
                    Card c = st.Offer[index];
                    int total;
                    lock (Gate)
                    {
                        string k = Key(s, c.Kind);
                        if (!Bonus.TryGetValue(k, out int[] b)) Bonus[k] = b = new int[3];
                        b[(int)c.Stat] = (int)Math.Min(int.MaxValue, (long)b[(int)c.Stat] + c.Value);
                        total = b[(int)c.Stat];
                        st.Offer = null;
                        st.Rerolls = 0;
                        Publish();
                    }
                    if (c.Stat == Stat.Range) SyncRange();
                    Log.Info("UnitCards: settlement " + s + " picked " + LogText(c) + " at tick " + tick + ", now " + c.Kind + " " + c.Stat + " +" + total + "%");
                    Tell(Text(c) + " (합계 +" + total + "%)", RarityColors[c.Rarity]);
                    if (own) Ui.Enqueue(CloseWindow);
                    return;
                }
            }
        }

        private static void Message(string text, Color color)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, color, 8000); } catch { }
        }

        // ---------------- range (logic tick) ----------------

        /// <summary>BuildingLevels.OnTickEnd (They Hunger, logic tick): the range bonus every second; the card test.</summary>
        public static void OnTickEnd(long tick, long testAt)
        {
            if (tick % 30 == 0) SyncRange();
            if (testAt > 0 && tick >= testAt) TestTick(tick - testAt);
        }

        /// <summary>The cells a unit's range card gives: its percent of the attack range, rounded down.</summary>
        public static int Cells(ZXEntity u)
        {
            int pct = BonusOf(u, Stat.Range);
            if (pct <= 0) return 0;
            float range = (u as ZXEntity)?.DefaultAttackCommand?.get_Params()?.ActionRange ?? 0f;
            return Math.Max(0, (int)Math.Floor(range * pct / 100f + 0.0001f));
        }

        /// <summary>
        /// Every soldier's range bonus: the tower's own (CUnitsHolder sets it when the soldier goes in, 0 when it comes
        /// out) plus its range card's cells. Each soldier only gets its own value: no order matters. Nothing is touched
        /// until some settlement has a range card.
        /// </summary>
        private static void SyncRange()
        {
            if (!_anyRange || DXGame.Current == null) return;
            var inside = new HashSet<ulong>();
            foreach (CUnitsHolder h in DXGame.Current.ComponentsOfType<CUnitsHolder>())
            {
                if (h?.Entity == null || h.Entity.Disposed || h._Slots == null) continue;
                int towerBonus = (h.Entity as ZXEntity)?.get_Params()?.RangeBonus ?? 0;
                foreach (DXEntityRef slot in h._Slots)
                    if (slot.Entity is HumanArmyUnit u && !u.Disposed) { inside.Add(u.ID); Set(u, towerBonus + Cells(u)); }
            }
            foreach (HumanArmyUnit u in DXGame.Current.EntitiesOfType<HumanArmyUnit>())
                if (u != null && !u.Disposed && !inside.Contains(u.ID) && u.GetComponent<CInsideBuilding>() == null) Set(u, Cells(u));
        }

        private static void Set(ZXEntity u, int bonus)
        {
            if (u.RangeBonus == bonus) return;
            u.RangeBonus = bonus;
            try { u.get_CMapWatcher()?.UpdateWatchRange(); } catch { }
        }

        // ---------------- attack and attack speed ----------------

        [HarmonyPatch(typeof(ZXCommand), nameof(ZXCommand.PerformAttackEffectOnTarget))]
        private static class AttackPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ZXEntity actor, ZXEntity zxEntity, ref int damage)
            {
                if (damage <= 0 || _bonus.Count == 0 || !Founding.Enabled) return;
                int bonus = BonusOf(actor, Stat.Attack);
                if (bonus <= 0) return;
                int was = damage;
                damage = (int)Math.Min(int.MaxValue, ((long)damage * (100 + bonus) + 50) / 100);
                if (TestWatch != 0 && actor != null && actor.ID == TestWatch && _testDamageLogs < 3)
                {
                    _testDamageLogs++;
                    WallLevels._testBlowTarget = zxEntity?.ID ?? 0; // what the target really loses is logged too
                    Log.Info("UnitCards test: attack of " + actor.Template?.Name + " #" + actor.ID + " (+" + bonus + "%): damage " + was + " -> " + damage);
                }
            }
        }

        /// <summary>
        /// The attack's waits (ZXBehaviour's nodes that set a wait from the attack command's TimeLoad, TimePreAction,
        /// TimeAction, TimePostAction or TimeUnload) are divided by the soldier's attack speed. The nodes are lambdas of
        /// ZXBehaviour's static initialiser, found by what they read (as ColonistFarmFix finds its node), without running it.
        /// </summary>
        [HarmonyPatch]
        private static class SpeedPatch
        {
            private static readonly string[] Times = { "get_TimeLoad", "get_TimePreAction", "get_TimeAction", "get_TimePostAction", "get_TimeUnload" };

            private static List<MethodBase> _found;

            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (_found != null) return _found;
                var found = _found = new List<MethodBase>();
                foreach (Type nested in typeof(ZXBehaviour).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                    foreach (MethodInfo m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    {
                        if (m.ReturnType != typeof(IARes) || m.GetParameters().Length != 1 || m.GetParameters()[0].ParameterType != typeof(BData)) continue;
                        List<KeyValuePair<System.Reflection.Emit.OpCode, object>> il;
                        try { il = PatchProcessor.ReadMethodBody(m).ToList(); }
                        catch { continue; }
                        bool waits = il.Any(i => i.Value is MethodInfo mi && mi.Name == "set_WaitDuration");
                        bool attackTime = il.Any(i => i.Value is MethodInfo mi && mi.DeclaringType == typeof(ZXCommandDefaultParams) && Times.Contains(mi.Name));
                        if (waits && attackTime) found.Add(m);
                    }
                Log.Info("UnitCards: attack speed on " + found.Count + " behaviour node(s): " + string.Join(", ", found.Select(f => f.Name)));
                return found;
            }

            private static bool Prepare() => TargetMethods().Any();

            [HarmonyPostfix]
            private static void Postfix(object[] __args)
            {
                if (_bonus.Count == 0 || !Founding.Enabled || __args == null || __args.Length == 0 || !(__args[0] is BData d)) return;
                ZXEntity u = d.get_This();
                int bonus = BonusOf(u, Stat.Speed);
                if (bonus <= 0 || d.WaitDuration <= 0) return;
                int was = d.WaitDuration;
                d.WaitDuration = (int)((long)was * 100 / (100 + bonus));
                if (TestWatch != 0 && u != null && u.ID == TestWatch && _testWaitLogs < 6)
                {
                    _testWaitLogs++;
                    Log.Info("UnitCards test: wait of " + u.Template?.Name + " #" + u.ID + " (+" + bonus + "% speed): " + was + " -> " + d.WaitDuration + " ms");
                }
            }
        }

        // ---------------- sidecar ----------------

        public static bool IsSidecarLine(string key) => key == "ucard" || key == "udraw" || key == "uoffer";

        /// <summary>"ucard s kind attack speed range", "udraw s draws rerolls", "uoffer s kind stat rarity value" (3, in order).</summary>
        public static void WriteSidecar(StringBuilder sb)
        {
            lock (Gate)
            {
                foreach (var kv in Bonus.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    string[] sk = kv.Key.Split('|');
                    sb.Append("ucard ").Append(sk[0]).Append(' ').Append(sk[1]);
                    foreach (int v in kv.Value) sb.Append(' ').Append(v.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine();
                }
                foreach (var kv in States.OrderBy(k => k.Key))
                {
                    sb.Append("udraw ").Append(kv.Key.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(kv.Value.Draws.ToString(CultureInfo.InvariantCulture))
                      .Append(' ').Append(kv.Value.Rerolls.ToString(CultureInfo.InvariantCulture)).AppendLine();
                    if (kv.Value.Offer == null) continue;
                    foreach (Card c in kv.Value.Offer)
                        sb.Append("uoffer ").Append(kv.Key.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(c.Kind).Append(' ').Append(((int)c.Stat).ToString(CultureInfo.InvariantCulture))
                          .Append(' ').Append(c.Rarity.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(c.Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
                }
            }
        }

        public static void ReadSidecarLine(string[] f)
        {
            int I(int i) => f.Length > i && int.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
            if (f.Length < 2) return;
            int s = I(1);
            if (s <= 0) return;
            lock (Gate)
            {
                if (!States.TryGetValue(s, out State st)) States[s] = st = new State();
                switch (f[0])
                {
                    case "ucard" when f.Length == 6:
                        Bonus[Key(s, f[2])] = new[] { Math.Max(0, I(3)), Math.Max(0, I(4)), Math.Max(0, I(5)) };
                        break;
                    case "udraw" when f.Length == 4:
                        st.Draws = Math.Max(0, I(2));
                        st.Rerolls = Math.Max(0, I(3));
                        break;
                    case "uoffer" when f.Length == 6:
                        var c = new Card { Kind = f[2], Stat = (Stat)Math.Max(0, Math.Min(2, I(3))), Rarity = Math.Max(0, Math.Min(5, I(4))), Value = Math.Max(0, I(5)) };
                        st.Offer = (st.Offer ?? new Card[0]).Concat(new[] { c }).Take(3).ToArray();
                        break;
                }
                Publish();
            }
        }

        // ---------------- names (UI) ----------------

        private static readonly Dictionary<string, ZXEntityDefaultParams> ParamsByKind = new Dictionary<string, ZXEntityDefaultParams>(StringComparer.Ordinal);

        private static ZXEntityDefaultParams ParamsOf(string kind)
        {
            lock (ParamsByKind)
            {
                if (ParamsByKind.TryGetValue(kind, out ZXEntityDefaultParams p)) return p;
                p = ZXDefaultParams.get_All().OfType<ZXEntityDefaultParams>().FirstOrDefault(x => x.ID == kind);
                ParamsByKind[kind] = p;
                return p;
            }
        }

        public static string KindName(string kind) => ParamsOf(kind)?.Name ?? kind;

        private static bool _portraitsLogged;

        /// <summary>The kind's portrait (the game's "Portraits" by the template's name; the soldier's has another name).</summary>
        private static DXProjectImage Portrait(string kind)
        {
            DXProjectImage p = ParamsOf(kind)?.PortraitImage;
            if (p != null) return p;
            List<DXProjectImage> all = DXProject.Current?.CategoryFromName("Portraits")?.Images?.ToList() ?? new List<DXProjectImage>();
            string root = kind.Replace("Regular", "");
            p = all.FirstOrDefault(i => i.Name == root) ?? all.FirstOrDefault(i => i.Name != null && i.Name.StartsWith(root, StringComparison.Ordinal));
            if (p == null && !_portraitsLogged)
            {
                _portraitsLogged = true;
                Log.Info("UnitCards: no portrait for " + kind + "; portraits: " + string.Join(", ", all.Select(i => i.Name)));
            }
            return p;
        }

        // ---------------- the button (UI only) ----------------

        private static readonly object SlotTag = new object();
        private static string _shownKey = "";
        private static int _frame, _logs;

        private static int OwnSettlement()
        {
            int own = Founding.SettlementOf(Net.Lockstep.LocalPlayer);
            return own <= 0 || Defeat.HasFallen(own) || !Founding.Founded(own) ? 0 : own;
        }

        /// <summary>The local player's own Command Center is selected: the button's key; null: no button.</summary>
        private static string ButtonKey(out int own, out bool offer, out int draws)
        {
            own = OwnSettlement();
            offer = false;
            draws = 0;
            if (own <= 0 || !(CSelectable.get_CurrentEntitySelected() is CommandCenter cc) || cc.Disposed) return null;
            if (Settlements.Active && Settlements.OwnerOf(cc) != own) return null;
            offer = HasOffer(own);
            draws = Draws(own);
            return "card " + own + " " + draws + " " + offer;
        }

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try
                {
                    if (++_frame % 6 != 0 || !Founding.Enabled || !DeterminismTest.LevelReady) return;
                    string key = ButtonKey(out _, out _, out _) ?? "";
                    if (key == _shownKey) return;
                    ZXSystem_GameLevel.get_Current()?.UpdateCommands(); // the postfix below puts the button in
                }
                catch (Exception ex) { if (_logs++ < 5) Log.Error("UnitCards: button refresh failed", ex); }
            }
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.UpdateCommands))]
        private static class PanelPatch
        {
            [HarmonyPostfix]
            [HarmonyPriority(Priority.VeryLow)] // after BuildingLevels' wall button
            private static void Postfix(ZXSystem_GameLevel __instance)
            {
                try { Fill(__instance); }
                catch (Exception ex) { if (_logs++ < 5) Log.Error("UnitCards: the command panel button failed", ex); }
            }
        }

        private static void Fill(ZXSystem_GameLevel level)
        {
            _shownKey = "";
            if (!Founding.Enabled || !DeterminismTest.LevelReady || level._CommandsControl == null) return;
            string key = ButtonKey(out int own, out bool offer, out int draws);
            if (key == null) return;
            _shownKey = key;
            if (level._CurrentCommand != null || level._SelectedCommandCategory != ZXCommandCategory.None) return;
            ZXControlCommand slot = null;
            for (int y = 0; y < 3 && slot == null; y++)
                for (int x = 0; x < 5 && slot == null; x++)
                    if (!level._CommandsControl[x, y].Visible) slot = level._CommandsControl[x, y];
            if (slot == null) return;
            slot.Reset();
            slot.Text = offer ? "카드 선택" : "카드 뽑기";
            slot.Image = Images.Interface.get__IconMayor();
            string text = offer
                ? "뽑아 둔 카드 3장 중 하나를 고르세요."
                : "카드 3장 중 하나를 골라 유닛 한 종류를 강화합니다.\n공격력, 공격 속도, 드물게 사거리.\n등급: 커먼, 언커먼, 레어, 에픽, 유니크, 레전더리.\n뽑을 때마다 금이 " + DrawGoldStep + "씩 더 듭니다. 지금까지 " + draws + "번.";
            slot.Help = new ZXHelp(offer ? "카드 선택" : "카드 뽑기", text, null, null, null, level._PlaceHelpCommands) { ResourcesCost = offer ? new ZXResourcesCost() : DrawCost(draws) };
            slot.Tag = SlotTag;
            slot.ShowCount = true;
            slot.Count = draws;
            slot.Visible = true;
            slot.Enabled = true;
            slot.Update();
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
                    int own = OwnSettlement();
                    if (own <= 0) return false;
                    if (HasOffer(own)) ShowWindow(own);
                    else Submit(Draw, Draws(own));
                }
                catch (Exception ex) { Log.Error("UnitCards: the button failed", ex); }
                return false;
            }
        }

        // ---------------- the window (UI only): the game's mayor choice ----------------

        private static readonly ConcurrentQueue<Action> Ui = new ConcurrentQueue<Action>();
        private static ZXWindow _window;
        private static long _windowKey = -1;

        [HarmonyPatch(typeof(DXGame), "RenderFrame")]
        private static class UiPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                if (!DeterminismTest.LevelReady) return;
                if (Founding.Enabled && TestOn) // also while the window is open (the camera frame waits then)
                {
                    try { TestSend(); }
                    catch (Exception ex) { if (_logs++ < 5) Log.Error("UnitCards: test failed", ex); }
                }
                if (Ui.IsEmpty) return;
                int n = Ui.Count;
                for (int i = 0; i < n && Ui.TryDequeue(out Action a); i++)
                {
                    try { a(); }
                    catch (Exception ex) { Log.Error("UnitCards: screen update failed", ex); }
                }
            }
        }

        private static void CloseWindow()
        {
            ZXWindow w = _window;
            _window = null;
            _windowKey = -1;
            if (w != null) { try { w.Hide(null); } catch { } }
        }

        private static void ShowWindow(int s)
        {
            Card[] offer;
            long key;
            int rerolls;
            lock (Gate)
            {
                if (!States.TryGetValue(s, out State st) || st.Offer == null) { CloseWindow(); return; }
                offer = st.Offer.ToArray();
                key = OfferKey(st);
                rerolls = st.Rerolls;
            }
            if (_window != null && _windowKey == key) return; // showing these cards already
            if (_window != null) { CloseWindow(); Ui.Enqueue(() => ShowWindow(s)); return; } // the old one goes first
            if (DXModalScreen.IsInModal) { Ui.Enqueue(() => ShowWindow(s)); return; } // after the open menu
            try
            {
                ZXResourcesCost reroll = RerollCost(rerolls);
                // The big window, as the game's colony mayors window holds four of these cards: the message box is too
                // narrow for three and its frame does not widen.
                var w = new ZXWindow("카드 선택");
                float gap = DXScene.Unit * 20f;
                DXObject_ProjectClip[] cards = offer.Select(c => CardObject(s, c)).ToArray();
                var picks = new ZXButtonSteam[cards.Length];
                for (int i = 0; i < cards.Length; i++)
                {
                    picks[i] = new ZXButtonSteam("선택");
                    picks[i].OBar.HueRotation = -30;
                }
                // Each card gets a column as wide as the card or its button, the columns centred.
                float slot = Math.Max(cards.Length > 0 ? cards.Max(c => c.Width) : 0f, picks.Length > 0 ? picks.Max(p => p.Width) : 0f);
                float need = slot * cards.Length + gap * (cards.Length - 1);
                float x = (w.OContent.Width - need) / 2f, y = 0f;
                for (int i = 0; i < cards.Length; i++)
                {
                    cards[i].X = x + (slot - cards[i].Width) / 2f;
                    w.OContent.AddObject(cards[i]);
                    y = Math.Max(y, cards[i].Bottom);
                    x += slot + gap;
                }
                for (int i = 0; i < picks.Length; i++)
                {
                    int index = i;
                    picks[i].X = cards[i].X + (cards[i].Width - picks[i].Width) / 2f;
                    picks[i].Y = y + DXScene.Unit * 8f;
                    picks[i].Activated += _ => { Submit(Pick, key, index); CloseWindow(); };
                    w.OContent.AddObject(picks[i]);
                }
                y = picks.Length > 0 ? picks.Max(p => p.Bottom) : y;
                DXTextObject note = TextTemplates.Interface.get_NormalBig().CreateObject(
                    "리롤 비용: 나무 " + reroll.Wood + ", 돌 " + reroll.Stone + ", 철 " + reroll.Iron + ", 석유 " + reroll.Oil + " (리롤할수록 2배)", need);
                note.X = (w.OContent.Width - need) / 2f;
                note.Y = y + DXScene.Unit * 14f;
                w.OContent.AddObject(note);
                float top = cards.Length > 0 ? cards.Min(c => c.Y) : 0f;
                float spare = (w.OContent.Height - (note.Bottom - top)) / 2f; // the big window keeps its height: centre the lot
                foreach (DXObject o in w.OContent.Children.ToArray()) o.Y += Math.Max(0f, spare) - top;
                // Reroll and later in the window's own button row, below the content.
                w.AddButton(ZXWindow.TButtonPosition.Left, "리롤", null, DXKeys.None, -30).Activated += _ => Submit(Reroll, key);
                w.AddButton(ZXWindow.TButtonPosition.Right, "나중에", null, DXKeys.Escape, -120).Activated += _ => CloseWindow();
                var speed = DXGame.Current.GameSpeed;
                w.Show(null, ZXWindowAnimationType.Blend);
                // A window pauses a game of one (ZXWindow.Show; a session never pauses): then the reroll's order waited
                // for the window to close and showed only after a pick (user 2026-12-13). The game goes on, as in a session;
                // unpausing sets the speed back to 1: the chosen one again.
                if (!w._WasPaused && ZXGame.get_Current()?.Paused == true)
                {
                    ZXGame.get_Current().Paused = false;
                    DXGame.Current.GameSpeed = speed;
                }
                Log.Info("UnitCards: card window " + (int)w.Width + "x" + (int)w.Height + " on screen " + (int)DXScene.ScreenArea.Width + "x" + (int)DXScene.ScreenArea.Height
                    + ", content " + (int)w.OContent.Width + "x" + (int)w.OContent.Height + " for " + (int)need + "x" + (int)(note.Bottom - Math.Max(0f, spare)));
                _window = w;
                _windowKey = key;
                Log.Info("UnitCards: window for settlement " + s + " offer " + key + ": " + string.Join(", ", offer.Select(LogText)));
            }
            catch (Exception ex) { Log.Error("UnitCards: could not show the cards", ex); }
        }

        /// <summary>A card: the game's mayor card with the soldier's portrait, its rarity in its colour.</summary>
        private static DXObject_ProjectClip CardObject(int s, Card c)
        {
            Color color = RarityColors[c.Rarity];
            DXObject_ProjectClip card = Clips.Interface.get_ControlChooseMayor().GetDXObject(DXScene.ScreenVirtualRatio);
            int now = BonusOf(s, c.Kind, c.Stat);
            card.ChangeObjectText("@Name", KindName(c.Kind));
            Colour(card["@Name"], color);
            try { Portrait(c.Kind)?.SetImageFor(card["@Image"]); } catch { }
            card.ChangeObjectText("@Quote", RarityNames[c.Rarity]);
            Colour(card["@Quote"], color);
            card.ChangeObjectText("@Features", StatName(c.Stat) + " +" + c.Value + "%\n지금 +" + now + "% → +" + (now + c.Value) + "%");
            card.ChangeObjectText("@Level", ZXHelper.ToRoman(c.Rarity + 1));
            Colour(card["@Level"], color);
            card.ChangeObjectText("@LevelLabel", "등급");
            foreach (string hide in new[] { "@ColonistsNeeded", "@IconColonists", "@Period", "@BackgroundPeriod" })
                if (card[hide] != null) card[hide].Visible = false;
            // The game marks a mayor with this ornament; here it glows in the card's rarity, stronger for the rarer ones.
            var glow = new DXObject(Images.Interface.get__OrnamentVictorianA());
            glow.MaxDimension = DXScene.Unit * 120f;
            glow.BlendMode = DXObject.TBlendMode.Add;
            glow.ColorHue = color;
            glow.Contrast = 0.5f;
            glow.Opacity = 0.5f + 0.1f * c.Rarity;
            card.AddObject(glow);
            glow.TopCenter = card.InnerTopCenter;
            return card;
        }

        private static void Colour(DXObject o, Color color)
        {
            if (!(o is DXTextObject t) || t.TextRenderer == null) return;
            var r = (DXTextRenderer)t.TextRenderer.Clone(); // the clip's renderer is shared
            r.ColorText = color;
            if (r.ColorText2.HasValue) r.ColorText2 = Color.FromArgb(color.R * 3 / 4, color.G * 3 / 4, color.B * 3 / 4); // the titles' gradient
            if (r.HasGlow) r.GlowColor = color;
            t.TextRenderer = r;
        }

        // ---------------- test (TestHouseUpgradeAtTick, with BuildingLevels' test) ----------------

        /// <summary>Test: the first waits and attacks of this unit are logged (0: none).</summary>
        internal static ulong TestWatch;
        private static int _testWaitLogs, _testDamageLogs, _testStep;
        private static long _testAt;

        private static int TestSettlement => Settlements.Active ? 2 : 1;

        private static bool TestOn => (DeterminismTest.CurrentConfig?.TestHouseUpgradeAtTick ?? 0) > 0;

        /// <summary>UI of the test settlement's player: draw, reroll, pick the first; draw again, pick the third.</summary>
        private static void TestSend()
        {
            int at = DeterminismTest.CurrentConfig?.TestHouseUpgradeAtTick ?? 0;
            if (at <= 0 || OwnSettlement() != TestSettlement) return;
            long t = DeterministicClock.Ticks - at;
            if (t < 120 || t < _testAt + 20) return;
            int s = TestSettlement;
            State st;
            lock (Gate) States.TryGetValue(s, out st);
            int draws = st?.Draws ?? 0, rerolls = st?.Rerolls ?? 0;
            bool offer = st?.Offer != null;
            long key = (long)draws * 1000 + rerolls;
            int was = _testStep;
            switch (_testStep)
            {
                case 0: Submit(Draw, draws); _testStep = 1; break;
                case 1: if (offer && draws == 1 && rerolls == 0) { Submit(Reroll, key); _testStep = 2; } break;
                case 2: if (offer && rerolls == 1 && t >= _testAt + 150) /* the window stays up a while: a screenshot */ { Submit(Pick, key, 0); _testStep = 3; } break;
                case 3: if (!offer && draws == 1) { Submit(Draw, draws); _testStep = 4; } break;
                case 4: if (offer && draws == 2) { Submit(Pick, key, 2); _testStep = 5; } break;
                case 5: // select the own Command Center (local, as a click): its panel shows the button
                    if (t < _testAt + 30) break;
                    CommandCenter cc = DXGame.Current.EntitiesOfType<CommandCenter>().Where(c => !c.Disposed && (!Settlements.Active || Settlements.OwnerOf(c) == s)).OrderBy(c => c.ID).FirstOrDefault();
                    CSelectable.UnSelectAll();
                    if (cc?.get_CSelectable() != null) cc.get_CSelectable().Selected = true;
                    Log.Info("UnitCards test: selected Command Center #" + (cc?.ID ?? 0));
                    _testStep = 6;
                    break;
                case 6:
                    if (t < _testAt + 30) break;
                    ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
                    ZXControlCommand b = null;
                    for (int y = 0; y < 3 && b == null; y++)
                        for (int x = 0; x < 5 && b == null; x++)
                            if (level?._CommandsControl?[x, y]?.Tag == SlotTag && level._CommandsControl[x, y].Visible) b = level._CommandsControl[x, y];
                    Log.Info("UnitCards test: the Command Center's button " + (b == null ? "MISSING (key " + _shownKey + ")" : "\"" + b.Text + "\", count " + b.Count + ", next draw " + DrawCost(draws).Gold + " gold"));
                    _testStep = 7;
                    break;
                case 7: // a house (ResourceBoost: its panel shows the gold it really brings in)
                    if (t < _testAt + 60) break;
                    Dwelling house = DXGame.Current.EntitiesOfType<Dwelling>().Where(h => !h.Disposed && !h.IsBeingBuilt && (!Settlements.Active || Settlements.OwnerOf(h) == s)).OrderBy(h => h.ID).FirstOrDefault();
                    CSelectable.UnSelectAll();
                    if (house?.get_CSelectable() != null) house.get_CSelectable().Selected = true;
                    Log.Info("ResourceBoost test: selected house #" + (house?.ID ?? 0) + ", gold " + (house?.TotalGoldSupply ?? 0) + " (template " + (house?.get_Params()?.GoldGen ?? 0)
                             + ", factor " + ResourceBoost.Label(ResourceBoost.Factor) + ")");
                    _testStep = 8;
                    break;
                default: return;
            }
            if (_testStep != was) _testAt = t;
        }

        /// <summary>Logic tick: what the cards did before the ranger test bonus.</summary>
        private static void TestTick(long t)
        {
            if (t == 140) // the buildings' test spends the stock: wood, stone, iron and oil for the reroll
            {
                int back = Settlements.Active ? Settlements.Swap(TestSettlement) : 0;
                int backEconomy = Settlements.Active ? Economy.Loaded : 0;
                try
                {
                    ZXLevelState st = ZXLevelState.get_Current();
                    if (st != null)
                    {
                        st.Wood += 500; st.Stone += 500; st.Iron += 500; st.Oil += 100;
                        Log.Info("UnitCards test: stock wood " + st.Wood + ", stone " + st.Stone + ", iron " + st.Iron + ", oil " + st.Oil + ", gold " + st.Gold);
                    }
                }
                finally { if (Settlements.Active) { Settlements.Swap(back); Economy.Ensure(backEconomy); } }
            }
            if (t == 450) Report("t+450");
        }

        private static void Report(string when)
        {
            lock (Gate)
                Log.Info("UnitCards test " + when + ": " + string.Join("; ", States.OrderBy(k => k.Key).Select(k => "settlement " + k.Key + " draws " + k.Value.Draws + ", rerolls " + k.Value.Rerolls
                         + ", offer " + (k.Value.Offer == null ? "none" : string.Join(" / ", k.Value.Offer.Select(LogText)))))
                         + "; bonuses " + string.Join(", ", Bonus.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + " " + string.Join("/", k.Value)))
                         + "; next draw " + DrawCost(Draws(TestSettlement)).Gold + " gold");
        }

        /// <summary>BuildingLevels' test at t+600 (logic tick): the ranger's kind gets +25 % attack, +100 % speed and the range cap.</summary>
        public static void Test(HumanArmyUnit ranger)
        {
            if (ranger == null || ranger.Disposed) { Log.Info("UnitCards test: no ranger"); return; }
            int s = BuildingLevels.OwnerOf(ranger);
            lock (Gate)
            {
                string k = Key(s, KindOf(ranger));
                if (!Bonus.TryGetValue(k, out int[] b)) Bonus[k] = b = new int[3];
                b[0] += 25; b[1] += 100; b[2] = RangeCap;
                Publish();
            }
            SyncRange();
            TestWatch = ranger.ID;
            // Three zombies a few cells away, in its range: its shots and waits are logged.
            int placed = 0;
            for (int d = 3; d <= 5 && placed < 3; d++)
                foreach (Point c in new[] { new Point(ranger.Cell.X + d, ranger.Cell.Y), new Point(ranger.Cell.X - d, ranger.Cell.Y), new Point(ranger.Cell.X, ranger.Cell.Y + d), new Point(ranger.Cell.X, ranger.Cell.Y - d) })
                {
                    if (placed >= 3 || DXWorldGrid.EntitiesAtCell(c.X, c.Y, uint.MaxValue).Count != 0) continue;
                    if (!(EntityTemplates.Zombies.get_ZombieWeakA().CreateInstance() is Zombie z)) break;
                    z.Cell = c;
                    z.AddToScene();
                    placed++;
                }
            float range = ranger.DefaultAttackCommand?.get_Params()?.ActionRange ?? 0f;
            Log.Info("UnitCards test: settlement " + s + "'s " + KindOf(ranger) + " attack +" + BonusOf(ranger, Stat.Attack) + "%, speed +" + BonusOf(ranger, Stat.Speed)
                     + "%, range +" + BonusOf(ranger, Stat.Range) + "% of " + range.ToString("0.##", CultureInfo.InvariantCulture) + " = " + Cells(ranger) + " cell(s); its range bonus now " + ranger.RangeBonus);
        }
    }
}
