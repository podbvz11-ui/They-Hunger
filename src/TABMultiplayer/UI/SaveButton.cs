using System;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMultiplayer.Net;
using ZX;
using ZX.GUI;

namespace TABMultiplayer.UI
{
    /// <summary>
    /// "Save" in the Esc menu of a session game, for the host: saves without leaving (user's request 2026-11-30;
    /// survival itself only has "Save and Exit"). Only the host saves, because the host is the one who continues the
    /// game later (Host game, that save) and sends it to the others; the clients see a message.
    ///
    /// The save runs at the end of a frame (InvokeOnFinishFrame, like the game's own 20-minute _Backup), so between two
    /// logic ticks: the file holds a consistent state. The game itself keeps running (lockstep pause rules).
    /// </summary>
    internal static class SaveButton
    {
        private static ZXButtonLink _button;
        private static DXObject _menu;

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.ShowGameMenu))]
        private static class GameMenuPatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                _button = null;
                _menu = null;
                try
                {
                    if (!Lockstep.Active) return;
                    DXObject menu = DXModalScreen.CurrentModalObject;
                    DXGridLayout layout = menu?.DescendantsZAscending.OfType<DXGridLayout>().FirstOrDefault();
                    if (layout == null) { Log.Error("SaveButton: game menu layout not found"); return; }
                    AddExitButton(menu, layout);
                    if (!Lockstep.IsHost || Lockstep.PeerGone) return;
                    var button = new ZXButtonLink("저장 (계속 플레이)");
                    button.MinTimeBetweenActivations = 5000;
                    ZXButtonLink like = layout.DescendantsZAscending.OfType<ZXButtonLink>().LastOrDefault();
                    if (like != null) button.TextRenderer = like.TextRenderer;
                    button.Activated += _ => SaveNow(menu);
                    layout.AddRow(button);
                    _button = button;
                    _menu = menu;
                }
                catch (Exception ex)
                {
                    Log.Error("SaveButton: could not add the button", ex);
                }
            }
        }

        /// <summary>
        /// "Exit (no save)" for every player of a session game (user, 2026-12-02: Save and Exit filled the save folder). After a
        /// yes, back to the main menu the way the game's own Save and Exit leaves, only without the save.
        /// </summary>
        private static void AddExitButton(DXObject menu, DXGridLayout layout)
        {
            var exit = new ZXButtonLink("나가기 (저장 안 함)");
            ZXButtonLink like = layout.DescendantsZAscending.OfType<ZXButtonLink>().LastOrDefault();
            if (like != null) exit.TextRenderer = like.TextRenderer;
            exit.Activated += _ =>
            {
                try
                {
                    ZXMessageBox.AskYesNo("저장하지 않고 나가시겠습니까?", Lockstep.IsHost
                            ? "게임이 저장되지 않습니다. 다른 플레이어들은 방으로 돌아갑니다."
                            : "게임이 저장되지 않습니다. 방장과 다른 플레이어들은 내 정착지의 명령 없이 계속 플레이합니다.",
                        () => ExitWithoutSaving(menu), () => { });
                }
                catch (Exception ex) { Log.Error("SaveButton: exit failed", ex); }
            };
            layout.AddRow(exit);
        }

        /// <summary>The "yes" of Exit (no save): back to the main menu the way the game's own Save and Exit leaves.</summary>
        private static void ExitWithoutSaving(DXObject menu)
        {
            Log.Info("SaveButton: exit without saving at tick " + Determinism.DeterministicClock.Ticks);
            try { DXModalScreen.RemoveModal(menu); } catch { }
            ZXGame.get_Current().ShowStartScreen(null, showLoadScreen: true);
        }

        private static void SaveNow(DXObject menu)
        {
            try
            {
                DXModalScreen.RemoveModal(menu);
                _button = null;
                _menu = null;
                string name = ZXGameState.get_Current()?.Name;
                if (string.IsNullOrEmpty(name)) { Show("저장할 수 없습니다: 이 게임에 이름이 없습니다."); return; }
                Log.Info("SaveButton: saving as '" + name + "' at tick " + Determinism.DeterministicClock.Ticks);
                DXGame.Current.InvokeOnFinishFrame(() =>
                {
                    try
                    {
                        ZXGame.get_Current().SaveGame(name, null, withWaitWindow: false, readGameState: true);
                        Log.Info("SaveButton: saved at tick " + Determinism.DeterministicClock.Ticks);
                        Show("게임을 '" + name + "'(으)로 저장했습니다.");
                    }
                    catch (Exception ex)
                    {
                        Log.Error("SaveButton: save failed", ex);
                        Show("저장에 실패했습니다: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Error("SaveButton: save failed", ex);
            }
        }

        private static void Show(string message)
        {
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(message, Color.Gold, 6000); }
            catch (Exception ex) { Log.Error("SaveButton: could not show a message", ex); }
        }

        // ---------------- test hook ----------------

        private static readonly System.Diagnostics.Stopwatch Poll = System.Diagnostics.Stopwatch.StartNew();
        private static int _testStep;

        private static int _diagMessage;

        /// <summary>Test diagnostics: is the menu / message really on screen?</summary>
        internal static void LogUi(string what)
        {
            var level = ZXSystem_GameLevel.get_Current();
            var msg = Traverse.Create(level).Field("_OMessage").GetValue<DXObject>();
            string Desc(DXObject o) => o == null ? "null" : o.GetType().Name + " visible=" + o.Visible + " opacity=" + o.Opacity
                + " area=" + o.Area + " parent=" + (o.Parent?.GetType().Name ?? "none") + " inScene=" + (o.Scene != null)
                + " hiddenAncestors=" + string.Join("/", o.Ascendants.Where(a => !a.Visible || a.Opacity < 0.01f).Select(a => a.GetType().Name + "#" + a.ID));
            Log.Info("UiDiag " + what + ": level.Enabled=" + level?.Enabled + " modal=" + DXModalScreen.IsInModal
                + " | message: " + Desc(msg) + " text='" + (msg as DXTextObject)?.Text + "'"
                + " | menu: " + Desc(_menu) + " | button: " + Desc(_button));
        }

        /// <summary>
        /// run-tests.ps1 -Actions "..:1:SaveTest": the file savetest[.iN].trigger opens the Esc menu and presses our
        /// button a moment later, the same way a player does.
        /// </summary>
        private static int _escStep;
        private static long _escTick;

        // ExitTest (run-tests.ps1 -Actions "..:2:ExitTest"): this window leaves the running session game with Exit (no save).
        // The main menu must list the player's own saves at once (not a session folder), the save folder must be the plain
        // one before and after the session ends, and no save of the player's own may go (2026-12-05: saves "gone" after a
        // client left a friend's game).
        private static int _exitStep;
        private static string _exitPlain;
        private static string[] _exitBefore;
        private static readonly System.Diagnostics.Stopwatch ExitClock = new System.Diagnostics.Stopwatch();

        /// <summary>ExitTest is between its trigger and its last report: AutoRunner must not close the window yet.</summary>
        internal static bool ExitTestBusy => _exitStep != 0;

        private static string[] SaveFiles(string folder) =>
            Directory.Exists(folder) ? Directory.GetFiles(folder, "*.zxsav").Select(Path.GetFileName).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray() : new string[0];

        private static bool Same(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>True while the test is busy this poll.</summary>
        private static bool ExitTestFrame()
        {
            ZXGame zx = ZXGame.get_Current();
            if (_exitStep == 0)
            {
                string trigger = Path.Combine(ModEntry.DataPath, "exittest" + Instance.FileSuffix + ".trigger");
                if (!File.Exists(trigger) || !Determinism.DeterminismTest.LevelReady) return false;
                File.Delete(trigger);
                _exitPlain = SharedGameFiles.SaveFolderPatch.PlainFolder();
                _exitBefore = SaveFiles(_exitPlain);
                Log.Info("ExitTest: " + (Lockstep.IsHost ? "host" : "client") + " leaves with Exit (no save) at tick " + Determinism.DeterministicClock.Ticks
                         + "; save folder in the game " + ZXGame.get_SaveGameFolder() + ", own folder " + _exitPlain + " with " + _exitBefore.Length + " save file(s)");
                ZXSystem_GameLevel.get_Current()?.ShowGameMenu();
                _exitStep = 1;
                ExitClock.Restart();
                return true;
            }
            if (_exitStep == 1)
            {
                _exitStep = 2;
                ExitWithoutSaving(DXModalScreen.CurrentModalObject);
                return true;
            }
            bool menu = zx?.CurrentGameSystem is ZXSystem_StartScreen && !zx.ChangingScene && !zx.IsLoading;
            if (ExitClock.Elapsed.TotalSeconds > 60)
            {
                Log.Info("ExitTest: FAIL, step " + _exitStep + " not done after 60 s (menu " + menu + ", session " + Session.Current + ")");
                _exitStep = 0;
                return false;
            }
            if (!menu) return true;
            string folder = ZXGame.get_SaveGameFolder();
            var listed = ZXSystem_StartScreen._SaveInfos ?? new System.Collections.Generic.List<ZXGameStateInfo>();
            string[] missing = listed.Where(i => i?.FileName != null && !File.Exists(Path.Combine(_exitPlain, i.FileName))).Select(i => i.FileName).ToArray();
            string[] now = SaveFiles(_exitPlain);
            string[] gone = _exitBefore.Except(now, StringComparer.OrdinalIgnoreCase).ToArray();
            if (_exitStep == 2)
            {
                // On the main menu, the session is usually still open here (a client uploads its log first).
                bool ok = Same(Session.MenuListedFolder ?? "", _exitPlain) && Same(folder, _exitPlain) && missing.Length == 0 && gone.Length == 0;
                Log.Info("ExitTest: on the main menu (session " + Session.Current + "): " + (ok ? "PASS" : "FAIL") + ", the menu listed "
                         + listed.Count + " save(s) from " + Session.MenuListedFolder + ", save folder now " + folder
                         + (missing.Length > 0 ? ", listed but not in the own folder: " + string.Join(", ", missing) : "")
                         + (gone.Length > 0 ? ", GONE: " + string.Join(", ", gone) : ""));
                _exitStep = 3;
                return true;
            }
            if (Session.Current != Session.Phase.Idle) return true;
            int fresh = zx.GetSaveGameInfos().Count;
            bool done = Same(folder, _exitPlain) && missing.Length == 0 && gone.Length == 0 && listed.Count == fresh;
            Log.Info("ExitTest: " + (done ? "PASS" : "FAIL") + " after the session ended: save folder " + folder + " (own " + _exitPlain + "), the menu lists "
                     + listed.Count + " save(s), the folder has " + fresh + " readable save(s), " + now.Length + " save file(s) (before " + _exitBefore.Length + ")"
                     + (gone.Length > 0 ? ", GONE: " + string.Join(", ", gone) : ""));
            _exitStep = 0;
            return false;
        }

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPrefix] // before the logic tick starts (it runs next to the drawing)
            private static void Postfix()
            {
                if (Poll.ElapsedMilliseconds < 500) return;
                Poll.Restart();
                try
                {
                    if (_testStep == 3) LogUi("menu");
                    if (_diagMessage > 0 && --_diagMessage == 0) LogUi("message");
                    if (_testStep > 0 && ++_testStep >= 6) // about 2.5 s with the menu open (time for a screenshot)
                    {
                        _testStep = 0;
                        if (_button == null) { Log.Info("SaveTest: FAIL, no Save button in the game menu"); return; }
                        Log.Info("SaveTest: pressing '" + _button.Text + "'");
                        _button.Activate();
                        _diagMessage = 3;
                        return;
                    }
                    // EscTest: the game menu stays open for 10 s; the game must keep running (multiplayer).
                    if (_escStep > 0 && ++_escStep >= 21)
                    {
                        _escStep = 0;
                        Log.Info("EscTest: " + (Determinism.DeterministicClock.Ticks - _escTick) + " ticks ran in 10 s with the game menu open (modal "
                                 + DXModalScreen.IsInModal + ", paused " + DXGame.Current.Paused + ")");
                        DXObject open = DXModalScreen.CurrentModalObject;
                        if (open != null) DXModalScreen.RemoveModal(open);
                        return;
                    }
                    if (ExitTestFrame()) return;
                    string esc = Path.Combine(ModEntry.DataPath, "esctest" + Instance.FileSuffix + ".trigger");
                    if (File.Exists(esc) && Determinism.DeterminismTest.LevelReady)
                    {
                        File.Delete(esc);
                        _escTick = Determinism.DeterministicClock.Ticks;
                        Log.Info("EscTest: opening the game menu at tick " + _escTick);
                        ZXSystem_GameLevel.get_Current()?.ShowGameMenu();
                        _escStep = 1;
                        return;
                    }
                    string path = Path.Combine(ModEntry.DataPath, "savetest" + Instance.FileSuffix + ".trigger");
                    if (!File.Exists(path) || !Determinism.DeterminismTest.LevelReady) return;
                    File.Delete(path);
                    Log.Info("SaveTest: opening the game menu");
                    ZXSystem_GameLevel.get_Current()?.ShowGameMenu();
                    _testStep = 1;
                }
                catch (Exception ex)
                {
                    _testStep = 0;
                    _exitStep = 0;
                    Log.Error("SaveTest failed", ex);
                }
            }
        }
    }
}
