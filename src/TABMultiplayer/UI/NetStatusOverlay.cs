using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Net;
using ZX;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// One line at the top of the game screen during a multiplayer game: every player with their connection
    /// ("P1 Patatties (host) · P2 Bob 45 ms"), and who the game waits for when it stalls (user's request after the
    /// first long internet games, 2026-11-29: you could not see whether the other side was slow or gone).
    /// Colour: normal when all is well, orange for a slow connection (over 150 ms) or a player falling behind,
    /// red while the game waits for someone. Pure presentation: built in the frame, outside the logic tick, so it
    /// never draws from the simulation's random numbers or IDs.
    /// </summary>
    internal static class NetStatusOverlay
    {
        private const int SlowMs = 150;
        private const long BehindTicks = 15;   // half a second of input
        private const double WaitingMs = 700;  // a stall this long is shown as "waiting for"
        private const string WaitingLabel = "대기 중: ";

        private static readonly Stopwatch Refresh = Stopwatch.StartNew();
        private static DXTextObject _text;
        private static DXObject _parent;

        /// <summary>The current text (also for tests and the log).</summary>
        public static string Current { get; private set; } = "";

        /// <summary>How many lines the players take on screen (two from 5 players on); 1 when nothing is shown.</summary>
        public static int Lines { get; private set; } = 1;

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (!Determinism.DeterministicClock.HeadlessFrame) _frames++; // drawn frames only (catch-up frames draw nothing)
                try { Frame(); }
                catch (Exception ex)
                {
                    Log.Error("NetStatusOverlay: update failed", ex);
                    Refresh.Restart(); // not every frame
                }
            }
        }

        private static void Frame()
        {
            if (Refresh.ElapsedMilliseconds < 250) return;
            Refresh.Restart();
            ZXSystem_GameLevel level = ZXSystem_GameLevel.get_Current();
            DXObject gui = level?._OGUI;
            if (!Lockstep.Active || gui == null || !Determinism.DeterminismTest.LevelReady)
            {
                // Not while LoadLevel builds the GUI on the loading thread: adding to it then breaks the load.
                if (!Determinism.DeterminismTest.LevelReady) { Remove(); return; }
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
                _text.Width = gui.Width * 0.7f;
                _text.SetHeightAutomatically();
                Lines = 1;
                Current = ""; // a new text object: write the line into it
                _text.Location = new PointF((gui.Width - _text.Width) / 2f, DXScene.ScreenVirtualUnit * 4f);
                gui.AddObject(_text);
                _parent = gui;
            }

            string line = Build(out Color color);
            if (line != Current)
            {
                Current = line;
                _text.Text = line;
                int lines = 1 + line.Count(ch => ch == '\n');
                if (lines != Lines)
                {
                    Lines = lines;
                    _text.SetHeightAutomatically();
                }
            }
            _text.ColorHue = color;

            // In the log too: when a wait starts and when it ends (for reading real games afterwards).
            bool waiting = line.Contains(WaitingLabel);
            if (waiting && !_loggedWait) Log.Info("NetStatus: " + line);
            if (!waiting && _loggedWait) Log.Info("NetStatus: running again after a wait (" + line + ")");
            _loggedWait = waiting;
        }

        private static bool _loggedWait;

        // Frames and ticks per second, measured over about a second (user, 2026-12-02: to watch the speed while playing).
        private static int _frames;
        private static long _rateTicks = -1;
        private static readonly Stopwatch RateClock = Stopwatch.StartNew();
        private static string _rate = "";

        private static string Rate()
        {
            double sec = RateClock.Elapsed.TotalSeconds;
            if (_rateTicks < 0 || sec >= 1.0)
            {
                long ticks = Determinism.DeterministicClock.Ticks;
                if (_rateTicks >= 0 && sec > 0)
                    _rate = (_frames / sec).ToString("0", CultureInfo.InvariantCulture) + " fps, "
                            + ((ticks - _rateTicks) / sec).ToString("0", CultureInfo.InvariantCulture) + " 틱/초";
                _rateTicks = ticks;
                _frames = 0;
                RateClock.Restart();
            }
            return _rate;
        }

        private static string Build(out Color color)
        {
            var status = Lockstep.Status();
            var text = new StringBuilder();
            bool slow = false;
            // Up to 4 players on a line: from 5 players on, two lines (8 players, 2026-12-12).
            int shown = 0;
            foreach (Lockstep.PlayerStatus s in status)
            {
                if (shown > 0) text.Append(shown % 4 == 0 ? "\n" : "   ·   ");
                shown++;
                text.Append('P').Append(s.Player).Append(' ').Append(NameOf(s.Player));
                if (s.Gone) { text.Append(" (나감)"); continue; }
                if (s.Player == 1) text.Append(" (방장)");
                else text.Append(' ').Append(s.RttMs >= 0 ? s.RttMs.ToString(CultureInfo.InvariantCulture) : "…").Append(" ms"); // each client's round trip to the host
                if (s.RttMs > SlowMs || s.BehindTicks > BehindTicks) slow = true;
            }

            if (Lockstep.InputDelay > Lockstep.MinDelay)
                text.Append("   ·   지연 ").Append(((int)(Lockstep.InputDelay * 33.3333)).ToString(CultureInfo.InvariantCulture)).Append(" ms");
            string rate = Rate();
            if (rate.Length > 0) text.Append("   ·   ").Append(rate);
            color = slow ? Color.Orange : Color.White;
            if (Lockstep.StalledMs > WaitingMs && !Lockstep.PeerGone)
            {
                // Host: the clients whose input for the next boundary is missing. Client: the same per the host's last
                // report, else the host itself (its commits are what a client waits for).
                var waitFor = status.Where(s => !s.Local && !s.Gone && s.Missing).ToList();
                if (waitFor.Count == 0 && !Lockstep.IsHost) waitFor = status.Where(s => s.Player == 1 && !s.Gone).ToList();
                if (waitFor.Count > 0)
                {
                    text.Append("   —   ").Append(WaitingLabel).Append(string.Join(", ", waitFor.Select(s => "P" + s.Player + " " + NameOf(s.Player)
                            + (s.SilentMs > 1500 ? ", " + (s.SilentMs / 1000).ToString("0", CultureInfo.InvariantCulture) + "초째 데이터 없음" : ""))))
                        .Append(" (").Append((Lockstep.StalledMs / 1000).ToString("0", CultureInfo.InvariantCulture)).Append("초)");
                    color = Color.OrangeRed;
                }
            }
            return text.ToString();
        }

        private static string NameOf(int player)
        {
            try
            {
                string name = player >= 1 && player <= Session.Slots.Length ? Session.Slots[player - 1].Name : "";
                return string.IsNullOrWhiteSpace(name) ? "플레이어 " + player : name;
            }
            catch { return "플레이어 " + player; }
        }

        private static void Remove()
        {
            if (_text == null) return;
            try { _text.RemoveFromScene(); } catch { }
            _text = null;
            _parent = null;
            Current = "";
            Lines = 1;
        }
    }
}
