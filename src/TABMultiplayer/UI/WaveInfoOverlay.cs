using System;
using System.Diagnostics;
using System.Drawing;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Settlements;
using ZX;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// They Hunger's wave line at the top of the game screen, under the players' line (user 2026-12-11): the next wave, the
    /// next boss wave, the final wave's day and the zombies' extra life ("다음 웨이브 5시간 후 · 보스 웨이브 20일 (3일 후) ·
    /// 최종 웨이브 100일 · 좀비 체력 +45%"). The text is built in the logic tick (GameEnd.Info); here it is only shown.
    /// White, orange when a wave or boss is near, red during the final wave.
    /// </summary>
    internal static class WaveInfoOverlay
    {
        private static readonly Stopwatch Refresh = Stopwatch.StartNew();
        private static DXTextObject _text;
        private static DXObject _parent;

        /// <summary>The text on screen (tests and the log).</summary>
        public static string Current { get; private set; } = "";

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                try { Frame(); }
                catch (Exception ex)
                {
                    Log.Error("WaveInfoOverlay: update failed", ex);
                    Remove();
                }
            }
        }

        private static void Frame()
        {
            if (Refresh.ElapsedMilliseconds < 250) return;
            Refresh.Restart();
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            DXObject gui = level?._OGUI;
            string info = GameEnd.Info;
            // Not while LoadLevel builds the GUI on the loading thread: adding to it then breaks the load.
            if (gui == null || !Founding.Enabled || !Determinism.DeterminismTest.LevelReady || string.IsNullOrEmpty(info))
            {
                Remove();
                return;
            }
            if (_text == null || _parent != gui)
            {
                Remove();
                _text = new DXTextObject
                {
                    TextRenderer = TextTemplates.Interface.get_NormalBig().GetNewStyle(null, ContentAlignment.MiddleCenter),
                    Text = " ",
                    MouseClickInteractionEnabled = false,
                };
                _text.Width = gui.Width * 0.8f;
                _text.SetHeightAutomatically();
                // One line below the players' line (NetStatusOverlay, at 4 units from the top).
                _text.Location = new PointF((gui.Width - _text.Width) / 2f, DXScene.ScreenVirtualUnit * 4f + _text.Height * 1.15f);
                gui.AddObject(_text);
                _parent = gui;
            }
            // Below the players' line, which takes two lines from 5 players on (NetStatusOverlay.Lines).
            float y = DXScene.ScreenVirtualUnit * 4f + _text.Height * (0.15f + Math.Max(1, NetStatusOverlay.Lines));
            if (_text.Y != y) _text.Y = y;
            if (info != Current)
            {
                Current = info;
                _text.Text = info + "   ·   F1 규칙"; // the rules window (RulesWindow)
            }
            int urgency = GameEnd.Urgency;
            _text.ColorHue = urgency >= 2 ? Color.OrangeRed : urgency == 1 ? Color.Orange : Color.White;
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
