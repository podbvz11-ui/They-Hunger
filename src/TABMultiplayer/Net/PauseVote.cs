using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using DXVision;
using HarmonyLib;
using TABMultiplayer.Determinism;
using ZX;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// No free pause in a lockstep session, only a pause vote (up to 8 players).
    ///
    /// While a session runs (Lockstep active, another player still there, first tick done, game not ending),
    /// DXGame.Paused always equals <see cref="Paused"/>: menus, message windows and questions no longer stop
    /// the clock. The game's own pause key (Space) and pause button become the vote:
    ///   - paused: resume (any player may resume);
    ///   - someone else asked less than <see cref="RequestTimeoutSec"/> s ago: agree;
    ///   - otherwise: ask for a pause (at most <see cref="RequestsPerPlayer"/> per game).
    /// The game pauses once every active player agreed (two requests at the same time count as agreement too).
    /// A pause does not have to start on the same tick everywhere: lockstep makes the running players wait.
    ///
    /// Messages (relayed by the host): PAUSE|REQ|player|requestsLeft, PAUSE|YES|player, PAUSE|RESUME|player.
    /// </summary>
    internal static class PauseVote
    {
        public const int RequestsPerPlayer = 3;
        private const double RequestTimeoutSec = 20;
        private const int MessageMs = 6000;

        /// <summary>The voted pause state.</summary>
        public static bool Paused { get; private set; }

        private static bool _ending;
        private static int _requestsUsed;
        private static int _requester; // 0 = no open request
        private static readonly HashSet<int> Yes = new HashSet<int>();
        private static readonly Stopwatch Request = new Stopwatch();
        private static readonly ConcurrentQueue<Action> MainThread = new ConcurrentQueue<Action>();

        [ThreadStatic] private static bool _direct;

        /// <summary>True while DXGame.Paused is forced to the voted state.</summary>
        private static bool Enforced =>
            Lockstep.Active && Lockstep.Connected && !Lockstep.PeerGone && !_ending && DeterministicClock.Ticks > 0;

        private static int Me => Lockstep.LocalPlayer;

        public static void Reset()
        {
            Paused = false;
            _ending = false;
            _requestsUsed = 0;
            _hostSave = null;
            ClearRequest();
            while (MainThread.TryDequeue(out _)) { }
        }

        private static void ClearRequest()
        {
            _requester = 0;
            Yes.Clear();
            Request.Reset();
        }

        /// <summary>Set DXGame.Paused from our own code (tests, recorder) without the vote rule. Main thread only.</summary>
        public static void SetPausedDirect(DXGame game, bool paused)
        {
            _direct = true;
            try { game.Paused = paused; }
            finally { _direct = false; }
        }

        // ---------------- network (any thread) ----------------

        /// <summary>PAUSE|kind|player|... from another player (split in at most 4 parts by Lockstep).</summary>
        public static void OnMessage(string[] p)
        {
            string kind = p.Length > 1 ? p[1] : "";
            int player = 0;
            if (p.Length > 2) int.TryParse(p[2], out player);
            MainThread.Enqueue(() =>
            {
                switch (kind)
                {
                    case "REQ":
                        if (Paused) return;
                        if (_requester != 0 && _requester != player)
                        {
                            Yes.Add(player); // asked at the same time: that is agreement
                        }
                        else
                        {
                            _requester = player;
                            Yes.Clear();
                            Yes.Add(player);
                            Request.Restart();
                            Show("플레이어 " + player + "이(가) 일시정지를 원합니다. 동의하려면 스페이스를 누르세요.", "Player " + player + " wants to pause. Press Space to agree.");
                        }
                        CheckAllAgreed();
                        break;
                    case "YES":
                        if (Paused || _requester == 0) return;
                        Yes.Add(player);
                        CheckAllAgreed();
                        break;
                    case "RESUME":
                        if (Paused) Apply(false, "플레이어 " + player + "이(가) 게임을 계속했습니다.", "Player " + player + " resumed the game.");
                        break;
                    case "SAVED": // PAUSE|SAVED|1|<save name>: the host saved (Save and Exit saves before it leaves)
                        _hostSave = p.Length > 3 ? p[3] : "";
                        Log.Info("PauseVote: the host saved the game as '" + _hostSave + "'");
                        if (DeterministicClock.Ticks > 0 && !_ending) Show("방장이 게임을 '" + _hostSave + "'(으)로 저장했습니다.", "The host saved the game as '" + _hostSave + "'.");
                        break;
                }
            });
        }

        /// <summary>Client: the name the host last saved this game under (null = not saved during this game).</summary>
        private static string _hostSave;

        /// <summary>
        /// Host: tell the clients when this session game is saved. "Save and Exit" saves and then leaves, and the clients
        /// should know the game can be continued together from that save instead of only seeing "the host left".
        /// </summary>
        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.SaveGame))]
        private static class HostSavePatch
        {
            [HarmonyPrefix]
            private static void Prefix(string name)
            {
                try
                {
                    if (!Lockstep.Active || !Lockstep.IsHost || Lockstep.PeerGone || string.IsNullOrEmpty(name)) return;
                    string save = System.IO.Path.GetFileNameWithoutExtension(name.Trim());
                    if (save.EndsWith("_Crash") || save.EndsWith("_Backup")) return; // the game's automatic copies
                    Lockstep.SendControl("PAUSE|SAVED|1|" + save.Replace("|", " "));
                    Log.Info("PauseVote: told the clients the game is saved as '" + save + "'");
                }
                catch (Exception ex)
                {
                    Log.Error("PauseVote: could not report the save", ex);
                }
            }
        }

        /// <summary>A player left: recount the vote; with nobody left, single-player pause rules apply again.</summary>
        public static void OnPeerLost(int player)
        {
            MainThread.Enqueue(() =>
            {
                string who = player == 1 ? "방장이" : "플레이어 " + player + "이(가)"; // with its particle
                string whoLog = player == 1 ? "The host" : "Player " + player;
                if (Lockstep.PeerGone)
                {
                    ClearRequest();
                    string alone = Paused ? "혼자 계속하려면 스페이스를 누르세요." : "혼자 계속합니다.";
                    string aloneLog = Paused ? "Press Space to continue on your own." : "You continue on your own.";
                    if (player == 1 && !string.IsNullOrEmpty(_hostSave))
                        Show("방장이 '" + _hostSave + "'(으)로 저장하고 나갔습니다 (나중에 함께 계속하려면: 방 만들기, 그 저장 파일). " + alone,
                             "The host saved as '" + _hostSave + "' and left (continue together later: Host game, that save). " + aloneLog);
                    else
                        Show(who + " 게임을 나갔습니다. " + alone, whoLog + " left the game. " + aloneLog);
                    return;
                }
                Show(who + " 게임을 나갔습니다. 나머지 플레이어는 계속합니다.", whoLog + " left the game. The others continue.");
                if (_requester == player) ClearRequest();
                else CheckAllAgreed();
            });
        }

        private static void CheckAllAgreed()
        {
            if (Paused || _requester == 0) return;
            List<int> active = Lockstep.ActivePlayers();
            if (active.Count == 0 || !active.All(Yes.Contains)) return;
            ClearRequest();
            Apply(true, "일시정지: 모든 플레이어가 동의했습니다. 계속하려면 스페이스를 누르세요.", "Game paused: all players agreed. Press Space to resume.");
        }

        // ---------------- main thread ----------------

        public static void Frame()
        {
            while (MainThread.TryDequeue(out Action action))
            {
                try { action(); }
                catch (Exception ex) { Log.Error("PauseVote: action failed", ex); }
            }
            ShowDeferred();
            if (_requester != 0 && Request.Elapsed.TotalSeconds > RequestTimeoutSec)
            {
                if (_requester == Me) Show("일시정지 요청이 만료되었습니다: 모든 플레이어가 동의하지 않았습니다.", "Pause request expired: not every player agreed.");
                ClearRequest();
            }
            CheckTestTrigger();
            // The game pauses itself when a menu or window opens (Esc menu, mayor window...): DXGame.Paused = true. The
            // JIT inlines that small setter into those callers, so the setter patch does not always see it, and that
            // player's clock stopped while everyone else waited for them (user, 2026-12-01: Esc stopped the game for
            // both). In a session only the vote pauses: put any other change back, every frame.
            DXGame game = DXGame.Current;
            if (Enforced && game != null && game.Paused != Paused)
            {
                if (_unpauseLogs++ < 5) Log.Info("PauseVote: the game paused itself (a menu or window); in multiplayer it keeps running");
                SetPausedDirect(game, Paused);
            }
        }

        private static int _unpauseLogs;

        private static readonly Stopwatch TriggerPoll = Stopwatch.StartNew();

        /// <summary>
        /// Test hook (run-tests.ps1 -Actions "..:PauseKey"): the file pausekey[.iN].trigger in the mod folder
        /// counts as one press of the pause key. Posted key messages do not reach a Steam-started instance.
        /// </summary>
        private static void CheckTestTrigger()
        {
            if (!Enforced || TriggerPoll.ElapsedMilliseconds < 250) return;
            TriggerPoll.Restart();
            string path = System.IO.Path.Combine(ModEntry.DataPath, "pausekey" + Instance.FileSuffix + ".trigger");
            if (!System.IO.File.Exists(path)) return;
            System.IO.File.Delete(path);
            Log.Info("PauseVote: test trigger = pause key");
            OnPauseKey();
        }

        /// <summary>The player pressed Space or clicked the pause button.</summary>
        private static void OnPauseKey()
        {
            if (Paused)
            {
                Lockstep.SendControl("PAUSE|RESUME|" + Me);
                Apply(false, "게임을 계속합니다.", "You resumed the game.");
                return;
            }
            if (_requester != 0 && _requester != Me)
            {
                if (Yes.Contains(Me)) { Show("다른 플레이어들의 동의를 기다리는 중...", "Waiting for the other players to agree..."); return; }
                Yes.Add(Me);
                Lockstep.SendControl("PAUSE|YES|" + Me);
                CheckAllAgreed();
                if (!Paused) Show("일시정지에 동의했습니다. 다른 플레이어들을 기다리는 중...", "You agreed to pause. Waiting for the other players...");
                return;
            }
            if (_requester == Me)
            {
                int agreed = Yes.Count, all = Lockstep.ActivePlayers().Count;
                Show("다른 플레이어들의 일시정지 동의를 기다리는 중 (" + agreed + "/" + all + ")...",
                     "Waiting for the other players to agree to the pause (" + agreed + " of " + all + ")...");
                return;
            }
            if (_requestsUsed >= RequestsPerPlayer)
            {
                Show("남은 일시정지 요청이 없습니다 (게임당 " + RequestsPerPlayer + "번).", "No pause requests left (" + RequestsPerPlayer + " per game).");
                return;
            }
            _requestsUsed++;
            int left = RequestsPerPlayer - _requestsUsed;
            _requester = Me;
            Yes.Clear();
            Yes.Add(Me);
            Request.Restart();
            Lockstep.SendControl("PAUSE|REQ|" + Me + "|" + left);
            Show("일시정지를 요청했습니다 (" + left + "번 남음). 다른 플레이어들의 동의를 기다리는 중...", "Pause requested (" + left + " left). Waiting for the other players to agree...");
        }

        private static void Apply(bool paused, string message, string log = null)
        {
            Paused = paused;
            DXGame game = DXGame.Current;
            if (game != null)
            {
                _direct = true;
                try
                {
                    game.Paused = paused;
                    ZXLevelState.get_Current()?.OnGamePausedChanged(); // the game's own pause-time statistics
                }
                finally { _direct = false; }
            }
            Show(message, log);
        }

        private static readonly List<string> Deferred = new List<string>();

        /// <param name="log">The English text for the log (test-programme.ps1 reads some of these lines); null = the shown text.</param>
        private static void Show(string message, string log = null)
        {
            Log.Info("PauseVote: " + (log ?? message));
            // Not while LoadLevel builds the level's GUI on the loading thread (see DeterminismTest.LevelReady).
            if (!DeterminismTest.LevelReady) { Deferred.Add(message); return; }
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(message, Color.Gold, MessageMs); }
            catch (Exception ex) { Log.Error("PauseVote: could not show a message", ex); }
        }

        private static void ShowDeferred()
        {
            if (Deferred.Count == 0 || !DeterminismTest.LevelReady) return;
            List<string> messages = Deferred.ToList();
            Deferred.Clear();
            foreach (string m in messages)
            {
                try { ZXSystem_GameLevel.get_Current()?.ShowMessage(m, Color.Gold, MessageMs); }
                catch (Exception ex) { Log.Error("PauseVote: could not show a message", ex); }
            }
        }

        // ---------------- patches ----------------

        /// <summary>Every frame (also while paused or on the menu): handle vote messages and expiry.</summary>
        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { Frame(); }
                catch (Exception ex) { Log.Error("PauseVote: frame failed", ex); }
            }
        }

        /// <summary>In a session, any pause or unpause by the game itself is replaced by the voted state.</summary>
        [HarmonyPatch(typeof(DXGame), nameof(DXGame.Paused), MethodType.Setter)]
        private static class PausedSetterPatch
        {
            [HarmonyPrefix]
            private static void Prefix(ref bool value)
            {
                if (_direct || !Enforced) return;
                value = Paused;
            }
        }

        /// <summary>
        /// The pause key and pause button toggle Paused (a no-op in a session, see above) and then call this.
        /// Nothing else calls it, so here it means "the player pressed pause".
        /// </summary>
        [HarmonyPatch(typeof(ZXLevelState), nameof(ZXLevelState.OnGamePausedChanged))]
        private static class PauseKeyPatch
        {
            [HarmonyPrefix]
            private static bool Prefix()
            {
                if (_direct || !Enforced) return true;
                try { OnPauseKey(); }
                catch (Exception ex) { Log.Error("PauseVote: pause key failed", ex); }
                return false;
            }
        }

        /// <summary>The end of a game may pause it as usual (win/lose screen).</summary>
        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.EndGameSurvival))]
        private static class EndSurvivalPatch
        {
            [HarmonyPrefix]
            private static void Prefix() => _ending = true;
        }

        [HarmonyPatch(typeof(ZXSystem_GameLevel), nameof(ZXSystem_GameLevel.EndGameCampaign))]
        private static class EndCampaignPatch
        {
            [HarmonyPrefix]
            private static void Prefix() => _ending = true;
        }
    }
}
