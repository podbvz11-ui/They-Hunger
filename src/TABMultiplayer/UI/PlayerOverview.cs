using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using DXVision;
using HarmonyLib;
using ZX;
using ZX.Entities;
using TABMultiplayer.Net;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Player overview while Tab is held (phase C): per player the name, settlement and colour, ping, status (playing,
    /// fallen, left), and the settlement's colonists and army. UI only.
    /// </summary>
    internal static class PlayerOverview
    {
        private static DXTextObject _text;
        private static DXObject _parent;
        private static readonly Stopwatch Refresh = Stopwatch.StartNew();

        /// <summary>The current text (tests and the log).</summary>
        public static string Current { get; private set; } = "";

        /// <summary>Test (ini TestPlayerOverview): always shown.</summary>
        private static bool TestAlways => Determinism.DeterminismTest.CurrentConfig?.TestPlayerOverview == true;

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { Frame(); }
                catch (Exception ex) { Log.Error("PlayerOverview: update failed", ex); Remove(); }
            }
        }

        private static void Frame()
        {
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            DXObject gui = level?._OGUI;
            bool held = TestAlways || (DXInputState.Current != null && DXInputState.Current.IsKeyPressed(DXKeys.Tab) && !InGameChat.IsOpen);
            if (!Lockstep.Active || gui == null || !Determinism.DeterminismTest.LevelReady || !held) { Remove(); return; }
            if (_text != null && _parent == gui && Refresh.ElapsedMilliseconds < 300) return;
            Refresh.Restart();
            if (_text == null || _parent != gui)
            {
                Remove();
                _text = new DXTextObject
                {
                    TextRenderer = TextTemplates.Interface.get_NormalBig().GetNewStyle(null, ContentAlignment.TopLeft),
                    Text = " ",
                    MouseClickInteractionEnabled = false,
                };
                _text.Width = gui.Width * 0.62f;
                _parent = gui;
                gui.AddObject(_text);
            }
            string text = Build();
            if (text != Current)
            {
                Current = text;
                _text.Text = text;
                _text.SetHeightAutomatically();
                _text.Location = new PointF((gui.Width - _text.Width) / 2f, gui.Height * 0.18f);
                if (TestAlways && _logged++ < 2) Log.Info("PlayerOverview:\n" + text);
            }
        }

        private static int _logged;

        private static string Build()
        {
            var status = Lockstep.Status().ToDictionary(s => s.Player);
            bool settlements = Settlements.Settlements.Active;
            var colonists = new Dictionary<int, int>();
            var army = new Dictionary<int, int>();
            foreach (DXEntity e in DXGame.Current.EntitiesOfType(typeof(Unit)))
            {
                if (!(e is Unit u) || u.Disposed || u.Team != ZXTeamType.Player || u.get_CLife()?.IsAlive == false) continue;
                int s = settlements ? Settlements.Settlements.OwnerOf(u) : 1;
                army[s] = (army.TryGetValue(s, out int n) ? n : 0) + 1;
            }
            var sb = new StringBuilder("플레이어 (Tab 누르는 동안)\n");
            foreach (Session.Slot slot in Session.Slots.Where(x => x.Taken))
            {
                int s = settlements ? Settlements.Settlements.SettlementOfPlayer(slot.Player) : 1;
                if (!colonists.ContainsKey(s))
                    colonists[s] = settlements ? Settlements.Economy.Value(s, "_Colonists") : ZXLevelState.get_Current()?._Colonists ?? 0;
                status.TryGetValue(slot.Player, out Lockstep.PlayerStatus st);
                string state = st != null && st.Gone ? "나감" : settlements && Settlements.Defeat.HasFallen(s) ? "함락" : "플레이 중";
                string ping = st == null || st.Gone ? "-" : slot.Player == 1 ? "방장" : st.RttMs >= 0 ? st.RttMs.ToString(CultureInfo.InvariantCulture) + " ms" : "...";
                string colour = MultiplayerMenu.ColorText(slot.Color); // Korean display name (Session.ColorNames stays English on the network)
                sb.Append("P").Append(slot.Player).Append("  ").Append(string.IsNullOrWhiteSpace(slot.Name) ? "플레이어 " + slot.Player : slot.Name)
                  .Append("   |   ").Append(settlements ? s + "번 정착지 (" + colour + ")" : colour)
                  .Append("   |   ").Append(ping)
                  .Append("   |   ").Append(state)
                  .Append("   |   주민 ").Append(colonists[s])
                  .Append("   |   병력 ").Append(army.TryGetValue(s, out int a) ? a : 0)
                  .Append('\n');
            }
            return sb.ToString().TrimEnd('\n');
        }

        private static void Remove()
        {
            if (_text == null) return;
            try { _text.RemoveFromScene(); } catch { }
            _text = null;
            _parent = null;
            Current = "";
        }
    }
}
