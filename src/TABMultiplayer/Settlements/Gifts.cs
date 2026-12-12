using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABMultiplayer.Settlements
{
    /// <summary>
    /// Sending resources to allies (user, 2026-12-01): in co-op, a settlement that owns a finished market can send gold,
    /// wood, stone, iron or oil to another settlement; 10% is lost on the way. With the own market selected, a small
    /// panel shows a button per resource and ally (100 per click, Shift+click 500). A click is an order that goes through
    /// lockstep (InputCapture kind Gift), so every PC moves the same amount at the same moment; the receiver's own
    /// storage rules apply (the game's AddWood/AddGold..., a full storage with a market sells the rest).
    /// </summary>
    internal static class Gifts
    {
        public static readonly string[] Names = { "gold", "wood", "stone", "iron", "oil" };
        /// <summary>The same resources as the player sees them (Names stays English for the log).</summary>
        private static readonly string[] DisplayNames = { "금", "나무", "돌", "철", "석유" };
        public const int LossPercent = 10;

        public static bool Allowed => Settlements.Active && !Settlements.Versus && !Founding.Enabled; // They Hunger: players do not affect each other (design 5)

        /// <summary>The settlement owns a finished, working market.</summary>
        public static bool HasMarket(int settlement)
        {
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Market)))
                if (e is Market m && !m.Disposed && !m.IsBeingBuilt && !m.Infected && Settlements.OwnerOf(m) == settlement
                    && (m.get_CLife()?.IsAlive ?? true))
                    return true;
            return false;
        }

        public static void Send(int toSettlement, int resource, int amount)
        {
            Net.Lockstep.SubmitLocal(new Determinism.InputCapture.InputEvent
            {
                Kind = Determinism.InputCapture.Kind.Gift,
                Slot = toSettlement,
                CommandId = resource * 1000000 + amount,
            });
        }

        private static int Stock(ZXLevelState st, int resource) =>
            resource == 0 ? st.Gold : resource == 1 ? st.Wood : resource == 2 ? st.Stone : resource == 3 ? st.Iron : st.Oil;

        private static void Add(ZXLevelState st, int resource, int value)
        {
            switch (resource)
            {
                case 0: st.AddGold(value); break;
                case 1: st.AddWood(value); break;
                case 2: st.AddStone(value); break;
                case 3: st.AddIron(value); break;
                default: st.AddOil(value); break;
            }
        }

        /// <summary>Lockstep order (every PC, frame start; the sender's settlement is loaded).</summary>
        public static void Apply(int player, int to, int code)
        {
            int from = Settlements.SettlementOfPlayer(player);
            int resource = code / 1000000, amount = code % 1000000;
            if (!Allowed || from <= 0 || to <= 0 || to > Settlements.Count || to == from || resource < 0 || resource > 4 || amount <= 0) return;
            bool testNoMarket = (Determinism.DeterminismTest.CurrentConfig?.TestGiftAtTick ?? 0) > 0; // test maps have no market yet
            if (Defeat.HasFallen(from) || Defeat.HasFallen(to) || (!HasMarket(from) && !testNoMarket))
            {
                Log.Info("Gifts: settlement " + from + " cannot send now (no market, or a settlement has fallen)");
                return;
            }
            int back = Economy.Loaded;
            try
            {
                Economy.Ensure(from);
                ZXLevelState st = ZXLevelState.get_Current();
                amount = Math.Min(amount, Stock(st, resource));
                if (amount <= 0) return;
                int fromBefore = Stock(st, resource);
                Add(st, resource, -amount);
                int fromAfter = Stock(st, resource);
                int arrives = amount - amount * LossPercent / 100;
                Economy.Ensure(to);
                ZXLevelState rt = ZXLevelState.get_Current();
                int toBefore = Stock(rt, resource);
                Add(rt, resource, arrives);
                Stats.OnGift(from, amount);
                Log.Info("Gifts: settlement " + from + " sent " + amount + " " + Names[resource] + " to settlement " + to + " (" + arrives + " arrived) at tick " + Determinism.DeterministicClock.Ticks
                         + "; sender " + fromBefore + " -> " + fromAfter + ", receiver " + toBefore + " -> " + Stock(rt, resource));
                int own = Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer);
                string text = own == from ? to + "번 정착지에 자원을 보냈습니다: " + DisplayNames[resource] + " " + amount + " (" + arrives + " 도착)."
                    : own == to ? from + "번 정착지가 자원을 보냈습니다: " + DisplayNames[resource] + " " + arrives + "." : null;
                if (text != null)
                {
                    try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, Color.YellowGreen, 5000); } catch { }
                }
            }
            finally { Economy.Ensure(back); }
        }

        // ---------------- the panel (UI only) ----------------

        private static readonly List<ZXButtonScreen> Buttons = new List<ZXButtonScreen>();
        private static DXTextObject _title;
        private static DXObject _parent;
        private static string _shownFor = "";

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class PanelPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { Frame(); }
                catch (Exception ex) { Log.Error("Gifts: panel failed", ex); Remove(); }
            }
        }

        private static int _frame;

        private static void Frame()
        {
            if (++_frame % 6 != 0) return;
            TestSend();
            TestViewAlly();
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            DXObject gui = level?._OGUI;
            int own = Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer);
            bool show = gui != null && Determinism.DeterminismTest.LevelReady && Allowed && own > 0
                        && CSelectable.get_CurrentEntitySelected() is Market m && Settlements.OwnerOf(m) == own && !m.IsBeingBuilt;
            List<int> allies = show ? Enumerable.Range(1, Settlements.Count).Where(s => s != own && !Defeat.HasFallen(s)).ToList() : new List<int>();
            string key = show ? own + ":" + string.Join(",", allies) : "";
            if (key == _shownFor && _parent == gui) return;
            Remove();
            _shownFor = key;
            if (!show || allies.Count == 0) return;
            Build(gui, allies);
        }

        private static void Build(DXObject gui, List<int> allies)
        {
            float u = DXScene.ScreenVirtualUnit;
            float w = u * 62f, h = u * 20f, gap = u * 3f;
            float x0 = gui.Width * 0.5f - (Names.Length * (w + gap)) / 2f;
            float y = gui.Height - u * 250f - allies.Count * (h + gap);
            _title = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_NormalBig().GetNewStyle(null, ContentAlignment.MiddleCenter),
                Text = "동맹에게 자원 보내기 (100, Shift+클릭 500; " + LossPercent + "% 손실)",
                MouseClickInteractionEnabled = false,
            };
            _title.Width = Names.Length * (w + gap);
            _title.SetHeightAutomatically();
            _title.Location = new PointF(x0, y - _title.Height - gap);
            gui.AddObject(_title);
            foreach (int to in allies)
            {
                for (int r = 0; r < Names.Length; r++)
                {
                    int target = to, resource = r;
                    var b = new ZXButtonScreen(DisplayNames[r] + " > " + to)
                    {
                        TextRenderer = TextTemplates.Interface.get_ButtonGreen(),
                        Height = h,
                        Width = w,
                    };
                    b.Update();
                    b.Location = new PointF(x0 + r * (w + gap), y);
                    b.ColorHue = Colors.MapColor(to);
                    b.Activated += _ =>
                    {
                        try
                        {
                            bool shift = DXInputState.Current.IsKeyPressed(DXKeys.Shift);
                            Send(target, resource, shift ? 500 : 100);
                        }
                        catch (Exception ex) { Log.Error("Gifts: sending failed", ex); }
                    };
                    gui.AddObject(b);
                    Buttons.Add(b);
                }
                y += h + gap;
            }
            _parent = gui;
            Log.Info("Gifts: panel shown for " + allies.Count + " ally settlement(s)");
        }

        private static void Remove()
        {
            foreach (ZXButtonScreen b in Buttons) { try { b.RemoveFromParent(); } catch { } }
            Buttons.Clear();
            try { _title?.RemoveFromParent(); } catch { }
            _title = null;
            _parent = null;
            _shownFor = "";
        }

        private static bool _testSent, _testViewed;

        /// <summary>Test (TestViewAllyAtTick, main thread): player 2 selects settlement 1's Command Center (view only).</summary>
        private static void TestViewAlly()
        {
            int at = Determinism.DeterminismTest.CurrentConfig?.TestViewAllyAtTick ?? 0;
            if (at <= 0 || _testViewed || Determinism.DeterministicClock.Ticks < at || Net.Lockstep.LocalPlayer != 2 || !Settlements.Active) return;
            _testViewed = true;
            CommandCenter cc = DXGame.Current.EntitiesOfType(typeof(CommandCenter)).OfType<CommandCenter>().FirstOrDefault(c => Settlements.OwnerOf(c) == 1);
            if (cc == null) return;
            CSelectable.UnSelectAll();
            cc.get_CSelectable().Selected = true;
            ZXSystem_GameLevel.get_Current()?.CenterCameraAtCell(cc.Cell, 24);
            Log.Info("Gifts: test selects settlement 1's Command Center: selected = " + cc.get_CSelectable().Selected);
        }

        /// <summary>Test (TestGiftAtTick, main thread): player 1 sends 100 gold and 100 wood to settlement 2 (no market needed).</summary>
        private static void TestSend()
        {
            int at = Determinism.DeterminismTest.CurrentConfig?.TestGiftAtTick ?? 0;
            if (at <= 0 || _testSent || Determinism.DeterministicClock.Ticks < at || !Allowed || !Determinism.DeterminismTest.LevelReady) return;
            _testSent = true;
            int own = Settlements.SettlementOfPlayer(Net.Lockstep.LocalPlayer);
            if (own != 1 || Net.Lockstep.LocalPlayer != 1) return;
            Log.Info("Gifts: test sends 100 gold and 100 wood from settlement 1 to settlement 2");
            Send(2, 0, 100);
            Send(2, 1, 100);
        }
    }
}
