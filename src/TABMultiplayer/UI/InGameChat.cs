using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMultiplayer.Net;
using ZX;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// Chat during a session game (to-do phase E). Enter opens a line at the bottom left, Enter sends, Escape closes.
    /// While the line is open the game's hotkeys get no keys (typing "s" must not stop the selected units).
    /// Messages go through the lobby layer (Session.Chat: S.CHAT through the host), not through lockstep, so chat never
    /// touches the simulation. The last lines show at the top left and fade after <see cref="ShowSec"/> seconds.
    /// Enter is the game's "go to the Command Center" key; in a session game it opens the chat instead (decision
    /// 2026-11-30, the user can overrule it).
    /// </summary>
    internal static class InGameChat
    {
        private const double ShowSec = 15;
        private const int MaxLines = 6;

        private static TextField _field;
        private static DXTextObject _lines;
        private static DXObject _parent;
        private static int _seenChat;              // Session.ChatLines.Count already handled
        private static bool _swallowEnterUp;       // the Enter that opened the line
        private static DXKeys _swallowUp = DXKeys.None; // the Enter or Escape that closed the line
        private static readonly List<(string Text, Stopwatch Age)> Recent = new List<(string, Stopwatch)>();
        private static readonly Stopwatch Refresh = Stopwatch.StartNew();

        public static long BlockedKeys;

        public static bool IsOpen => _field != null && TextField.Focused == _field && _field.Object.Visible;

        private static bool Available =>
            Lockstep.Active && !Lockstep.PeerGone && Session.Current == Session.Phase.InGame && Determinism.DeterminismTest.LevelReady
            && ZXSystem_GameLevel.get_Current()?._OGUI != null;

        // ---------------- keys ----------------

        // At the engine's entrance (DXGame.ProcessKeyDown/Up), not at ZXSystem_GameLevel.OnKeyDown/Up: a prefix there skips
        // the game's handler, but other mods' postfixes on it still run. TABHelper's "E key-up disperses the selected units"
        // ran on one PC only while "hello" was typed (2026-12-10: desync in the features test). Here no key of the line
        // reaches the game or another mod.
        [HarmonyPatch(typeof(DXGame), "ProcessKeyDown")]
        private static class KeyDownPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(DXKeys key)
            {
                try
                {
                    if (IsOpen)
                    {
                        // The engine offers a key to the text objects only after every system passed on it (ProcessKeyPressed at
                        // the end of ProcessKeyDown). This system swallows it, so the line would never get a key, not even
                        // Enter or Escape (2026-12-03, user: "can't type, can't close it, and A no longer works"): hand it over.
                        BlockedKeys++;
                        if (key == DXKeys.Escape) { Close(); _swallowUp = DXKeys.Escape; return false; }
                        _field.Type(key);
                        if (!IsOpen) _swallowUp = key; // Enter sent (and closed) the line: its key-up must not reach the game
                        return false;
                    }
                    if (key == DXKeys.Enter && Available && !DXModalScreen.IsInModal && !TextField.HasLiveFocus)
                    {
                        Open();
                        _swallowEnterUp = true;
                        return false;
                    }
                }
                catch (Exception ex) { Log.Error("InGameChat: key failed", ex); }
                return true;
            }
        }

        [HarmonyPatch(typeof(DXGame), "ProcessKeyUp")]
        private static class KeyUpPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(DXKeys key)
            {
                bool swallow = IsOpen || (_swallowEnterUp && key == DXKeys.Enter) || (_swallowUp == key);
                if (key == DXKeys.Enter) _swallowEnterUp = false;
                if (_swallowUp == key) _swallowUp = DXKeys.None;
                if (!swallow) return true;
                return false; // also keeps Escape (closing the line) from opening the game menu
            }
        }

        /// <summary>Keys the game polls (arrow keys move the camera, E shows the energy map): not while typing.</summary>
        [HarmonyPatch(typeof(ZXKeyboardManager), nameof(ZXKeyboardManager.IsPressed))]
        private static class PolledKeysPatch
        {
            [HarmonyPrefix]
            private static bool Prefix(ref bool __result)
            {
                if (!IsOpen) return true;
                __result = false;
                return false;
            }
        }

        // ---------------- line ----------------

        private static void Open()
        {
            EnsureObjects();
            if (_field == null) return;
            _field.SetValue("");
            _field.Object.Visible = true;
            _field.Focus();
            Show(true);
        }

        private static void Close()
        {
            if (_field == null) return;
            if (TextField.Focused == _field) TextField.ClearFocus();
            _field.Object.Visible = false;
        }

        private static void OnSubmit(TextField field)
        {
            string text = field.Value.Trim();
            Close();
            if (text.Length == 0) return;
            Session.Chat(text);
            Log.Info("InGameChat: sent '" + text + "'");
        }

        private static void EnsureObjects()
        {
            DXObject gui = ZXSystem_GameLevel.get_Current()?._OGUI;
            if (gui == null) return;
            if (_parent == gui && _field != null) return;
            Remove();
            _field = new TextField(gui.Width * 0.4f, DXScene.ScreenVirtualUnit * 22f, "", "모든 플레이어에게 보낼 메시지 (Enter: 보내기, Esc: 닫기)")
            {
                MaxLength = 100,
            };
            _field.Object.Location = new PointF(DXScene.ScreenVirtualUnit * 20f, gui.Height * 0.6f);
            _field.Object.Visible = false;
            _field.Submitted += OnSubmit;
            gui.AddObject(_field.Object);

            _lines = new DXTextObject
            {
                TextRenderer = TextTemplates.Interface.get_NormalBig().GetNewStyle(null, ContentAlignment.TopLeft),
                Text = " ",
                MouseClickInteractionEnabled = false,
            };
            _lines.Width = gui.Width * 0.45f;
            _lines.Height = DXScene.ScreenVirtualUnit * 22f * MaxLines;
            _lines.Location = new PointF(DXScene.ScreenVirtualUnit * 20f, DXScene.ScreenVirtualUnit * 40f);
            gui.AddObject(_lines);
            _parent = gui;
        }

        private static void Remove()
        {
            try { _field?.Object.RemoveFromScene(); } catch { }
            try { _lines?.RemoveFromScene(); } catch { }
            if (_field != null && TextField.Focused == _field) TextField.ClearFocus();
            _field = null;
            _lines = null;
            _parent = null;
        }

        // ---------------- frame ----------------

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (Refresh.ElapsedMilliseconds < 200) return;
                Refresh.Restart();
                try { Frame(); }
                catch (Exception ex) { Log.Error("InGameChat: frame failed", ex); }
            }
        }

        private static void Frame()
        {
            if (!Available)
            {
                // Not while LoadLevel builds the GUI (see DeterminismTest.LevelReady); forget lobby lines at the game start.
                if (_field != null && Determinism.DeterminismTest.LevelReady) Remove();
                if (Session.Current != Session.Phase.InGame) { _seenChat = Session.ChatLines.Count; Recent.Clear(); }
                return;
            }
            if (_seenChat > Session.ChatLines.Count) _seenChat = 0; // the list was cleared
            bool changed = false;
            while (_seenChat < Session.ChatLines.Count)
            {
                string line = Session.ChatLines[_seenChat++];
                Recent.Add((line, Stopwatch.StartNew()));
                Log.Info("InGameChat: " + line);
                changed = true;
            }
            while (Recent.Count > 20) Recent.RemoveAt(0);
            CheckTestTrigger();
            FinishTest();
            if (changed || Recent.Count > 0 || IsOpen) Show(changed);
        }


        /// <summary>A line only for this player (e.g. "X pinged the map"), shown with the chat lines.</summary>
        public static void AddLocalLine(string line)
        {
            Recent.Add((line, Stopwatch.StartNew()));
            Show(true);
        }
        private static void Show(bool force)
        {
            EnsureObjects();
            if (_lines == null) return;
            bool open = IsOpen;
            List<string> visible = Recent.Where(r => open || r.Age.Elapsed.TotalSeconds < ShowSec).Select(r => r.Text).ToList();
            visible = visible.Skip(Math.Max(0, visible.Count - MaxLines)).ToList();
            string text = visible.Count == 0 ? " " : string.Join("\n", visible);
            if (force || _lines.Text != text)
            {
                _lines.Text = text;
                _lines.ColorHue = Color.FromArgb(255, 230, 230, 160);
            }
        }

        // ---------------- test hook ----------------

        /// <summary>
        /// run-tests.ps1 -Actions "..:N:ChatTest": presses Enter through the game's key handler, types "hello s" key by key
        /// (each key also offered to the game's hotkeys, which must not get it) and presses Enter.
        /// </summary>
        private static readonly Stopwatch TriggerPoll = Stopwatch.StartNew();

        private static void CheckTestTrigger()
        {
            if (TriggerPoll.ElapsedMilliseconds < 500) return;
            TriggerPoll.Restart();
            string path = Path.Combine(ModEntry.DataPath, "chattest" + Instance.FileSuffix + ".trigger");
            if (!File.Exists(path)) return;
            string content = File.ReadAllText(path).Trim();
            File.Delete(path);
            if (content.Length > 0)
            {
                // A line in the trigger (e.g. the team channel "/t ..."): sent as it is.
                Session.Chat(content);
                Log.Info("ChatTest: sent '" + content + "'");
                return;
            }
            // Through the engine's own key path (DXGame.ProcessKeyDown/Up: objects, game, systems, then the text objects),
            // as a real key press goes. 2026-12-03: the old test called the field directly and passed while real typing
            // never reached the line.
            // As after closing a window whose text field still had the keyboard (the Options page's folder field):
            // a field that is not on screen holds the focus. Enter must still open the chat.
            new TextField(100f, 20f, "", "").Focus();
            Press(DXKeys.Enter);
            if (!IsOpen) { Log.Info("ChatTest: FAIL, Enter did not open the chat line"); return; }
            long blocked = BlockedKeys;
            string message = "hello s from player " + Lockstep.LocalPlayer;
            foreach (char c in message)
                Press(c == ' ' ? DXKeys.Space : char.IsDigit(c) ? (DXKeys)c : (DXKeys)char.ToUpperInvariant(c));
            Log.Info("ChatTest: " + (BlockedKeys - blocked == message.Length ? "PASS" : "FAIL") + " the game's hotkeys got none of the "
                     + message.Length + " typed keys (blocked " + (BlockedKeys - blocked) + ")");
            Log.Info("ChatTest: " + (_field.Value == message ? "PASS" : "FAIL") + " the line shows what was typed ('" + _field.Value + "')");
            _submitAt = Stopwatch.StartNew(); // Enter 2 s later: time for a screenshot of the open line
            _escapeTest = true;
        }

        private static readonly System.Reflection.MethodInfo KeyDownMethod = AccessTools.Method(typeof(DXGame), "ProcessKeyDown");
        private static readonly System.Reflection.MethodInfo KeyUpMethod = AccessTools.Method(typeof(DXGame), "ProcessKeyUp");
        private static bool _escapeTest;

        private static void Press(DXKeys key)
        {
            KeyDownMethod.Invoke(DXGame.Current, new object[] { key });
            KeyUpMethod.Invoke(DXGame.Current, new object[] { key });
        }

        private static Stopwatch _submitAt;

        private static void FinishTest()
        {
            if (_submitAt == null || _submitAt.ElapsedMilliseconds < 2000) return;
            _submitAt = null;
            Press(DXKeys.Enter);
            Log.Info("ChatTest: " + (!IsOpen && !(_field?.Object.Visible ?? false) ? "PASS" : "FAIL") + " Enter sent the line and closed it");
            if (!_escapeTest) return;
            _escapeTest = false;
            // Escape: opens again, types a letter, Escape closes without sending; then A must reach the game again.
            Press(DXKeys.Enter);
            Press(DXKeys.X);
            Press(DXKeys.Escape);
            Log.Info("ChatTest: " + (!IsOpen && !(_field?.Object.Visible ?? false) ? "PASS" : "FAIL") + " Escape closed the line");
            long blocked = BlockedKeys;
            Press(DXKeys.A);
            Log.Info("ChatTest: " + (BlockedKeys == blocked ? "PASS" : "FAIL") + " after closing, keys reach the game again");
        }
    }
}
