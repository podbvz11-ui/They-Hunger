using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DXVision;
using HarmonyLib;
using ZX;
using Color = System.Drawing.Color;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// The pre-game lobby (up to 8 players) over TCP: host on a port, join by address (LAN or IP), lobby state, chat,
    /// ready, save transfer and the start. The same TCP links then carry the game (Lockstep.StartSession).
    /// Steam P2P links plug into the same layer later (step 5); LAN discovery and the UI build on top of it.
    ///
    /// The host is authoritative: clients ask (S.SET, S.READY, S.CHAT), the host decides and sends the whole lobby
    /// state to everyone (S.LOBBY). Lobby messages start with "S."; everything else is a game message for Lockstep.
    ///   S.HELLO|protocol|build|name            client -> host
    ///   S.WELCOME|player                       host -> client
    ///   S.REJECT|reason                        host -> client (then the link closes)
    ///   S.LOBBY|mode;save;map|slot1|slot2|slot3|slot4   host -> all; mode save/newmap, map = theme,duration,infected;
    ///                                          slot = state,name,color,team,ready (state open/closed/player)
    ///   S.SET|color|team                       client -> host
    ///   S.READY|0/1                            client -> host
    ///   S.CHAT|text                            client -> host;  S.CHAT|player|text  host -> all
    ///   S.KICK|reason                          host -> client
    ///   S.SAVE|name|ext|index|count|base64     host -> client (the save game, in chunks)
    ///   S.START|gameId|save|players|settlements            host -> all: load the save now; players = "1,2,3"
    ///   S.START|gameId|NEW:theme,duration,infected,seed,name|players|settlements   host -> all: build this new map now
    ///     settlements = each player's settlement ("1,1,2", same order as players) or "" for one shared colony
    /// All state changes run on the main thread (network threads queue them), so the UI reads it without locks.
    /// </summary>
    internal static class Session
    {
        public const int ProtocolVersion = 1;
        public const int DefaultPort = 27750;
        public const int MaxPlayers = Lockstep.MaxPlayers;
        private const int ChunkBytes = 256 * 1024;
        public const string SessionSaveFolderName = "TheyHunger-session";

        // Never red: that is the zombies (user, 2026-12-01). One per player slot (8 players, 2026-12-12).
        public static readonly string[] ColorNames = { "Blue", "Green", "Yellow", "Purple", "Cyan", "Orange", "Pink", "White" };

        /// <summary>The colour names as shown on screen (same order as <see cref="ColorNames"/>, which stays as the stored value).</summary>
        public static readonly string[] ColorDisplayNames = { "파랑", "초록", "노랑", "보라", "청록", "주황", "분홍", "하양" };

        /// <summary>A lobby colour (index into <see cref="ColorNames"/>) as shown on screen.</summary>
        public static string DisplayColor(int index) =>
            index >= 0 && index < ColorDisplayNames.Length ? ColorDisplayNames[index] : "?";

        public enum Phase { Idle, Connecting, Lobby, Starting, InGame }

        public sealed class Slot
        {
            public int Player;           // 1..MaxPlayers (slot number = player number)
            public bool Open = true;     // free for a player to join
            public bool Taken;           // a player sits here
            public string Name = "";
            public int Color;
            public int Team;
            public bool Ready;

            public string Encode() =>
                (Taken ? "player" : Open ? "open" : "closed") + "," + Clean(Name) + "," + Color + "," + Team + "," + (Ready ? 1 : 0);
        }

        public static Phase Current { get; private set; } = Phase.Idle;
        public static bool IsHost { get; private set; }
        public static int LocalPlayer { get; private set; }
        public static string Mode { get; private set; } = "save";
        public static string SaveName { get; private set; } = "";
        /// <summary>Mode "newmap": the host's map choice (theme, duration, infected); seed and name are added at the start.</summary>
        public static NewMapGame.Settings MapSettings { get; private set; } = new NewMapGame.Settings();
        /// <summary>
        /// The kind of game (host's choice in the lobby, user 2026-12-01): one shared settlement for everyone (as before
        /// phase C), co-op (several settlements together) or versus (settlements against each other).
        /// </summary>
        public enum GameMode { One, Coop, Versus }

        public static readonly string[] GameModeNames = { "One settlement", "Co-op", "Versus" };

        /// <summary>
        /// The game modes as shown on screen (same order as <see cref="GameModeNames"/>). GameModeNames stays English: it is
        /// sent in the LAN answer and the Steam lobby data and written into the saves' info files (SavedGameInfo).
        /// </summary>
        public static readonly string[] GameModeDisplayNames = { "단일 정착지", "협동", "대전" }; // the same as MultiplayerMenu.ModeText

        /// <summary>A game mode as shown on screen.</summary>
        public static string DisplayMode(GameMode mode) =>
            (int)mode >= 0 && (int)mode < GameModeDisplayNames.Length ? GameModeDisplayNames[(int)mode] : mode.ToString();

        /// <summary>
        /// A stored or received mode name (GameModeNames, e.g. the lobby browser's "mode" field or SavedGameInfo.Mode) as
        /// shown on screen. Unknown text is shown as it is.
        /// </summary>
        public static string DisplayMode(string storedName)
        {
            if (string.IsNullOrEmpty(storedName)) return storedName ?? "";
            for (int i = 0; i < GameModeNames.Length; i++)
                if (string.Equals(GameModeNames[i], storedName.Trim(), StringComparison.OrdinalIgnoreCase)) return GameModeDisplayNames[i];
            return storedName;
        }

        /// <summary>
        /// A reason as shown on screen. The reasons stay English where they are made (logs, the game zip, tests); this
        /// translates the known ones (leaving, a lost link, a reload) and shows anything else as it is.
        /// </summary>
        public static string DisplayReason(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return reason ?? "";
            if (ReasonNames.TryGetValue(reason, out string ko)) return ko;
            const string closedBy = "connection closed by ", connectionTo = "connection to ", steamFailed = "Steam P2P connection failed (error ";
            if (reason.StartsWith(closedBy, StringComparison.Ordinal)) return "상대가 연결을 닫음 (" + reason.Substring(closedBy.Length) + ")";
            if (reason.StartsWith(connectionTo, StringComparison.Ordinal) && reason.Contains(" lost: "))
            {
                int at = reason.IndexOf(" lost: ", StringComparison.Ordinal);
                return "연결 끊김 (" + reason.Substring(connectionTo.Length, at - connectionTo.Length) + "): " + reason.Substring(at + 7);
            }
            if (reason.StartsWith(steamFailed, StringComparison.Ordinal)) return "스팀 P2P 연결 실패 (오류 " + reason.Substring(steamFailed.Length);
            if (reason.StartsWith("send failed: ", StringComparison.Ordinal)) return "보내기 실패: " + reason.Substring(13);
            return reason;
        }

        private static readonly Dictionary<string, string> ReasonNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Leave(...)
            { "left", "나감" },
            { "left the lobby", "방을 나감" },
            { "closed the multiplayer screen", "멀티플레이 화면을 닫음" },
            { "starting a new lobby", "새 방을 만듦" },
            { "joining another lobby", "다른 방에 참가" },
            { "replay", "리플레이" },
            { "refused", "거부됨" },
            { "kicked", "강퇴됨" },
            { "the host closed the connection", "방장이 연결을 닫음" },
            { "the host sent an unsafe save name", "방장이 안전하지 않은 저장 이름을 보냄" },
            { "the save game did not load", "저장된 게임을 불러오지 못함" },
            { "the game ended", "게임 종료" },
            { "the host's save holds types that are not allowed", "방장의 저장 파일에 허용되지 않은 데이터가 있음" },
            // a lost link (SteamNet)
            { "left the Steam lobby", "스팀 방을 나감" },
            // Resync(...)
            { "resync", "/resync 명령" },
            { "reconnect", "재접속" },
            { "automatic, after a desync", "동기화 오류 후 자동" },
        };

        public static GameMode Kind { get; private set; } = GameMode.One;

        /// <summary>Co-op or versus: the slot's Team is its settlement number (same number = shared settlement).</summary>
        public static bool SettlementsOn => Kind != GameMode.One;
        public static string Status { get; private set; } = "";
        public static readonly Slot[] Slots = Enumerable.Range(1, MaxPlayers).Select(n => new Slot { Player = n, Color = n - 1, Team = n }).ToArray();
        public static readonly List<string> ChatLines = new List<string>();

        /// <summary>Raised on the main thread after any change (lobby, chat, status). For the UI.</summary>
        public static event Action Changed;

        private static readonly ConcurrentQueue<Action> MainThread = new ConcurrentQueue<Action>();
        private static readonly Dictionary<int, ILink> Links = new Dictionary<int, ILink>(); // host: per client; client: {1: host}
        private static readonly object LinksGate = new object();
        private static TcpListener _listener;
        private static int _generation; // bumps on every Host/Join/Leave: callbacks of older links are ignored

        // Game start
        private static int _gameId;
        private static DateTime _gameStart;
        private static List<int> _gamePlayers = new List<int>();
        /// <summary>The players of the running session game (the same list on every PC).</summary>
        public static IReadOnlyList<int> GamePlayers => _gamePlayers;
        private static bool _pendingLevel;
        private static bool _unpausePending;
        private static readonly Stopwatch LevelVisible = new Stopwatch();
        private static readonly Stopwatch SinceStart = new Stopwatch();
        private static readonly Stopwatch OnMenu = new Stopwatch();
        private static bool _finalUploadSent;
        private static readonly ConcurrentQueue<(int Player, string Line)> GameBuffer = new ConcurrentQueue<(int, string)>();
        private static volatile bool _lockstepAttached;
        /// <summary>
        /// Taken around "attached? deliver : buffer" (network threads) and around attaching plus draining the buffer. Without
        /// it a game message that read "not attached" just before the attach was queued after the drain and sat in the buffer
        /// for good (a lost CLOSE stops the host at that boundary), or overtook older buffered ones.
        /// </summary>
        private static readonly object AttachGate = new object();
        private static int _staleDropped;
        private static readonly Dictionary<string, string[]> IncomingSave = new Dictionary<string, string[]>();

        /// <summary>
        /// The player left the session game for the main menu (Exit (no save), Save and Exit, a failed load), while the
        /// session itself ends a few seconds later (a client first uploads its log). From that moment the save folder is the
        /// plain Saves again: the main menu reads its Continue list and the campaign name check once, while it loads, into a
        /// static list (ZXSystem_StartScreen._SaveInfos) that nothing refreshes until the next main menu. A redirect still on
        /// at that moment hid every save and campaign until the game was restarted (2026-12-05, a client leaving a friend's
        /// game). Cleared when a session game starts and when the session ends.
        /// </summary>
        public static bool LeftGame { get; private set; }

        /// <summary>The client keeps the host's save in its own folder, so it never overwrites a save of its own.</summary>
        public static bool UseSessionSaveFolder => (!IsHost || Replay.Playing) && Current >= Phase.Starting && !LeftGame;

        public const string MultiplayerSaveFolderName = "Multiplayer";

        /// <summary>
        /// The host's saves while a session game starts or runs: Saves\Multiplayer. Not in the lobby any more (2026-12-05):
        /// the lobby sits on the main menu, where the campaign and single-player saves must always see the plain Saves folder.
        /// The lobby reads and writes Saves\Multiplayer through MultiplayerFolder() instead.
        /// </summary>
        public static bool UseMultiplayerSaveFolder => IsHost && !Replay.Playing && Current >= Phase.Starting && !LeftGame;

        /// <summary>The host's multiplayer save folder (Saves\Multiplayer), whatever the session phase.</summary>
        public static string MultiplayerFolder()
        {
            string folder = Path.Combine(SharedGameFiles.SaveFolderPatch.PlainFolder(), MultiplayerSaveFolderName);
            try { Directory.CreateDirectory(folder); } catch { }
            return folder;
        }

        /// <summary>Run an action on the main thread (from any thread).</summary>
        public static void Post(Action action) => MainThread.Enqueue(action);

        public static int TcpPort { get; private set; }

        /// <summary>LAN discovery answer for this lobby (called on the responder thread; reads simple fields only).</summary>
        public static string LanAnswer() =>
            "THGR!|1|" + Clean(Slots[0].Name) + "|" + TcpPort + "|" + Slots.Count(s => s.Taken) + "|" + Slots.Count(s => s.Taken || s.Open)
            + "|" + BuildInfo.Id + "|" + Current + "|" + Clean(SaveName) + "|" + (HasPassword ? 1 : 0)
            // Lobby browser (2026-12-04): mode, what is played, rules. Older versions read only the fields before.
            + "|" + GameModeNames[(int)Kind] + "|" + StartDescription().Replace("|", "/") + "|" + SteamNet.RulesText();

        private static string Clean(string s) => (s ?? "").Replace("|", "/").Replace(",", " ").Replace(";", " ").Trim();

        /// <summary>Update the UI (and the status line) from outside Session, e.g. SteamNet. Main thread.</summary>
        public static void RaiseChanged(string status = null) => Notify(status);

        private static void Notify(string status = null)
        {
            if (status != null)
            {
                Status = status;
                Log.Info("Session: " + status);
            }
            SteamNet.UpdatePresence();
            try { Changed?.Invoke(); }
            catch (Exception ex) { Log.Error("Session: UI update failed", ex); }
        }

        // ================= host =================

        /// <summary>Open a lobby on <paramref name="port"/>. <paramref name="bindAll"/>: reachable over the network (LAN/IP), else only this PC.</summary>
        /// <summary>SHA256 of the lobby password (empty = open lobby). Clients send the same hash in S.HELLO.</summary>
        private static string _passwordHash = "";
        public static bool HasPassword => _passwordHash.Length > 0;

        public static string HashPassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return "";
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("TABMP:" + password))).Replace("-", "");
        }

        public static bool Host(string name, int port, bool bindAll, string password = "")
        {
            Leave("starting a new lobby");
            int gen = ++_generation;
            try
            {
                _listener = new TcpListener(bindAll ? IPAddress.Any : IPAddress.Loopback, port);
                _listener.Start();
            }
            catch (Exception ex)
            {
                Log.Error("Session: could not listen on port " + port, ex);
                Notify("포트 " + port + "을(를) 열 수 없습니다: " + ex.Message);
                return false;
            }
            IsHost = true;
            LocalPlayer = 1;
            TcpPort = port;
            _passwordHash = HashPassword(password);
            Kind = DefaultMode();
            LanDiscovery.StartResponder(bindAll);
            foreach (Slot s in Slots) { s.Taken = false; s.Open = true; s.Ready = false; s.Name = ""; s.Color = s.Player - 1; s.Team = s.Player; }
            Slots[0].Taken = true;
            Slots[0].Name = Clean(name);
            Slots[0].Ready = true; // the host starts the game
            Current = Phase.Lobby;
            ChatLines.Clear();
            TcpListener listener = _listener; // this lobby's own: an old accept thread must never take the next lobby's connections
            new Thread(() => AcceptLoop(gen, listener)) { IsBackground = true, Name = "TABMultiplayer session accept" }.Start();
            Notify("포트 " + port + "에서 방을 열었습니다" + (bindAll ? " (LAN/IP)" : " (이 PC 전용)") + ", 모드 빌드 " + BuildInfo.Id);
            return true;
        }

        private static void AcceptLoop(int gen, TcpListener listener)
        {
            try
            {
                while (gen == _generation)
                {
                    TcpClient client = listener.AcceptTcpClient();
                    try
                    {
                        client.NoDelay = true;
                        AcceptIncoming((onMessage, onClosed) => new Lockstep.TcpLink(client, onMessage, onClosed), "TCP " + client.Client.RemoteEndPoint);
                    }
                    catch (Exception ex)
                    {
                        // One connection that broke right away (or a LAN probe) must not end the accepting of the lobby.
                        Log.Error("Session: an incoming connection failed", ex);
                        try { client.Close(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                if (gen == _generation) Log.Error("Session: accept failed", ex);
            }
        }

        /// <summary>
        /// Host: a new incoming connection of any transport (TCP, Steam P2P). <paramref name="create"/> builds the link
        /// from the message and close handlers. The player number is known after S.HELLO.
        /// </summary>
        public static ILink AcceptIncoming(Func<Action<string>, Action<string>, ILink> create, string from)
        {
            int gen = _generation;
            if (!IsHost || Current == Phase.Idle) return null;
            var holder = new ILink[1];
            int player = 0;
            holder[0] = create(line => Received(gen, () => player, p => player = p, holder[0], line), reason => Closed(gen, () => player, reason));
            Log.Info("Session: connection from " + from);
            return holder[0];
        }

        /// <summary>Host: let a player in (after S.HELLO) or refuse.</summary>
        private static void OnHello(ILink link, string[] p, Action<int> setPlayer)
        {
            string protocol = p.Length > 1 ? p[1] : "?", build = p.Length > 2 ? p[2] : "?", name = p.Length > 3 ? Clean(p[3]) : "?";
            string refuse = null;
            Slot slot = Slots.FirstOrDefault(s => s.Open && !s.Taken);
            // Refusals are shown on the joining player's screen (S.REJECT). Clean() turns commas into spaces: none here.
            if (protocol != ProtocolVersion.ToString(CultureInfo.InvariantCulture)) refuse = "방 프로토콜이 다릅니다 (내 버전 " + protocol + " / 방장 " + ProtocolVersion + ").";
            else if (_passwordHash.Length > 0 && (p.Length < 5 || p[4] != _passwordHash)) refuse = "비밀번호가 틀렸거나 없습니다.";
            else if (build != BuildInfo.Id) refuse = "They Hunger 빌드가 다릅니다. 방장: " + BuildInfo.Id + " (" + BuildInfo.BuiltUtc + " UTC) / 나: " + build + ". 방장과 같은 zip을 설치하세요.";
            else if ((p.Length > 5 ? p[5] : "orig") != Determinism.OwnPhysics.Tag)
                refuse = "물리 라이브러리가 다릅니다 (방장: " + Determinism.OwnPhysics.Tag + " / 나: " + (p.Length > 5 ? p[5] : "orig") + "). 한쪽 PC에서 모드가 자체 라이브러리를 불러오지 못했습니다 (스마트 앱 컨트롤?). 로그를 확인하세요.";
            else if (Current == Phase.InGame && IsRejoin(name, out Slot back))
            {
                // Reconnect: a player of this game whose link was lost comes back under the same name. The game is
                // reloaded for everyone a moment later (a resync with them in it), so they get their colony back.
                setPlayer(back.Player);
                lock (LinksGate) Links[back.Player] = link;
                Send(back.Player, "S.WELCOME|" + back.Player);
                BroadcastLobby();
                InGameNote(name + " 님이 돌아왔습니다. " + RejoinReloadSec + "초 후 함께 플레이하도록 모두 게임을 다시 불러옵니다.");
                Log.Info("Session: RECONNECT of player " + back.Player + " ('" + name + "') at tick " + Determinism.DeterministicClock.Ticks);
                RejoinReload.Restart();
                return;
            }
            else if (Current != Phase.Lobby) refuse = "이미 시작된 게임입니다.";
            else if (slot == null) refuse = "방이 가득 찼습니다.";
            if (refuse != null)
            {
                Log.Info("Session: refused '" + name + "': " + refuse);
                try { link.Send("S.REJECT|" + Clean(refuse).Replace(",", " ")); } catch { }
                try { link.Close(); } catch { }
                return;
            }
            slot.Taken = true;
            slot.Name = name;
            slot.Ready = false;
            setPlayer(slot.Player);
            lock (LinksGate) Links[slot.Player] = link;
            Send(slot.Player, "S.WELCOME|" + slot.Player);
            AddChat(name + " 님이 참가했습니다 (플레이어 " + slot.Player + ")");
            if (Mode == "save") ApplySaveSeats(); // resuming: their old settlement
            BroadcastLobby();
            Notify(name + " 님이 플레이어 " + slot.Player + "(으)로 참가했습니다");
        }

        /// <summary>Host: open or close an empty slot (closed = nobody can join there).</summary>
        public static void SetSlotOpen(int player, bool open)
        {
            if (!IsHost || player < 2 || player > MaxPlayers) return;
            Slot s = Slots[player - 1];
            if (s.Taken) return;
            s.Open = open;
            BroadcastLobby();
            Notify();
        }

        /// <summary>Host: remove a player from the lobby.</summary>
        public static void Kick(int player, string reason = "방장이 당신을 방에서 내보냈습니다.")
        {
            if (!IsHost || player < 2) return;
            Send(player, "S.KICK|" + Clean(reason));
            DropPlayer(player, "kicked");
        }

        public static void SetSave(string saveName)
        {
            if (!IsHost) return;
            Mode = "save";
            SaveName = Clean(saveName);
            BringIntoMultiplayerFolder(SaveName);
            string sidecar = Path.Combine(MultiplayerFolder(), SaveName + Settlements.Settlements.SidecarExtension);
            SaveInfo = Settlements.Settlements.ReadSaveInfo(sidecar);
            if (SaveInfo != null) Kind = SaveInfo.Versus ? GameMode.Versus : GameMode.Coop; // the save decides the mode
            // A save of one settlement too: the resource multiplier and They Hunger's rules it was played with
            // (older saves: the defaults they were played with).
            var played = SaveInfo ?? Settlements.Settlements.ReadSaveInfo(sidecar, anyCount: true);
            if (played != null)
            {
                if (played.Resources > 0) ResourceFactor = played.Resources;
                FinalDay = Settlements.HungerRules.Clean(played.FinalDay, Settlements.HungerRules.FinalDays, Settlements.HungerRules.DefaultFinalDay);
                ToughPerDay = Settlements.HungerRules.Clean(played.ToughPerDay, Settlements.HungerRules.ToughChoices, Settlements.HungerRules.DefaultTough);
                WavePercent = Settlements.HungerRules.Clean(played.WavePercent, Settlements.HungerRules.WaveChoices, Settlements.HungerRules.DefaultWaves);
            }
            ApplySaveSeats();
            foreach (Slot s in Slots) if (s.Player != 1) s.Ready = false; // settings changed: everyone confirms again
            BroadcastLobby();
            Notify("저장된 게임: " + SaveName + (SaveInfo != null ? " (" + DisplayMode(Kind) + ", 정착지 " + SaveInfo.Count + "개)" : ""));
        }

        // ---------------- game options (host) ----------------

        /// <summary>The host's resource multiplier (Settlements.ResourceBoost): income, capacity and a new map's start stock.</summary>
        public static float ResourceFactor { get; private set; } = 1f;

        /// <summary>Debug logs (user, 2026-12-01): every tick's state and the entity dumps are recorded. Off = least load.</summary>
        public static bool DebugLogs { get; private set; }

        /// <summary>
        /// Performance mode (user, 2026-12-02; host's lobby option, off by default): idle zombies far from every player's units and
        /// buildings think every 2nd tick (ParallelZombies), spread over the ticks by ID. A big map runs faster; such a zombie
        /// reacts up to one tick (33 ms) later. The same on every PC: it is part of the game's start.
        /// </summary>
        public static bool PerformanceMode { get; private set; }

        /// <summary>The running session game started on a new map (not a save).</summary>
        public static bool GameIsNewMap => IsFreshStart(_gameStartArg);

        /// <summary>A start that builds a fresh game on every PC (a new random map, "NEW:", or the fixed map, "MAP:"), not a save.</summary>
        public static bool IsFreshStart(string start) =>
            (start ?? "").StartsWith("NEW:", StringComparison.Ordinal) || (start ?? "").StartsWith(FixedMapGame.Prefix, StringComparison.Ordinal);

        public static string OptionsText() => (DebugLogs ? "1" : "0") + "," + ResourceFactor.ToString("0.##", CultureInfo.InvariantCulture) + "," + (PerformanceMode ? "1" : "0") + "," + (ExpertVeterancy ? "1" : "0")
            + "," + FinalDay.ToString(CultureInfo.InvariantCulture) + "," + ToughPerDay.ToString(CultureInfo.InvariantCulture) + "," + WavePercent.ToString(CultureInfo.InvariantCulture);

        public static void ApplyOptionsText(string text)
        {
            string[] f = (text ?? "").Split(',');
            if (f.Length > 0) DebugLogs = f[0] == "1";
            if (f.Length > 1 && float.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) && r > 0) ResourceFactor = r;
            PerformanceMode = f.Length > 2 && f[2] == "1";
            ExpertVeterancy = f.Length > 3 && f[3] == "1"; // older games and replays: 3 fields, no extras
            // They Hunger's rules (fields 5-7); older games and replays: the defaults, which they were played with.
            FinalDay = Field(f, 4, Settlements.HungerRules.DefaultFinalDay);
            ToughPerDay = Field(f, 5, Settlements.HungerRules.DefaultTough);
            WavePercent = Field(f, 6, Settlements.HungerRules.DefaultWaves);
        }

        private static int Field(string[] f, int i, int fallback) =>
            f.Length > i && int.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        /// <summary>They Hunger rule (lobby, host): the day of the final wave (Settlements.HungerRules).</summary>
        public static int FinalDay { get; private set; } = Settlements.HungerRules.DefaultFinalDay;

        /// <summary>They Hunger rule (lobby, host): zombie toughness, percent per day.</summary>
        public static int ToughPerDay { get; private set; } = Settlements.HungerRules.DefaultTough;

        /// <summary>They Hunger rule (lobby, host): wave size, percent.</summary>
        public static int WavePercent { get; private set; } = Settlements.HungerRules.DefaultWaves;

        /// <summary>Host: They Hunger's rules for the next game (a save keeps its final day: the waves are in it).</summary>
        public static void SetHungerRules(int finalDay, int tough, int waves)
        {
            if (!IsHost || Current >= Phase.Starting) return;
            finalDay = Settlements.HungerRules.Clean(finalDay, Settlements.HungerRules.FinalDays, Settlements.HungerRules.DefaultFinalDay);
            tough = Settlements.HungerRules.Clean(tough, Settlements.HungerRules.ToughChoices, Settlements.HungerRules.DefaultTough);
            waves = Settlements.HungerRules.Clean(waves, Settlements.HungerRules.WaveChoices, Settlements.HungerRules.DefaultWaves);
            if (finalDay == FinalDay && tough == ToughPerDay && waves == WavePercent) return;
            FinalDay = finalDay;
            ToughPerDay = tough;
            WavePercent = waves;
            if (Current != Phase.Lobby) return;
            foreach (Slot s in Slots) if (s.Player != 1) s.Ready = false; // a game rule changed: everyone confirms again
            BroadcastLobby();
            Notify("규칙: " + Settlements.HungerRules.Summary(FinalDay, ToughPerDay, WavePercent));
        }

        /// <summary>Game rule (lobby, host): Expert Veterancy, 5 ranks with bonuses (the TABMultiplayer.Extras module).</summary>
        public static bool ExpertVeterancy { get; private set; }

        /// <summary>Host: turn Expert Veterancy on or off for the next game.</summary>
        public static void SetExpertVeterancy(bool on)
        {
            if (!IsHost || Current != Phase.Lobby || on == ExpertVeterancy) return;
            ExpertVeterancy = on;
            foreach (Slot s in Slots) if (s.Player != 1) s.Ready = false; // a game rule changed: everyone confirms again
            BroadcastLobby();
            Notify("베테랑: " + (on ? "전문가 (5단계)" : "보통 (게임 기본)"));
        }

        /// <summary>Host: the game options (host page, also while the lobby is open).</summary>
        public static void SetGameOptions(float resourceFactor, bool debugLogs, bool performanceMode)
        {
            if (Current >= Phase.Starting) return;
            if (Math.Abs(resourceFactor - ResourceFactor) < 0.001f && debugLogs == DebugLogs && performanceMode == PerformanceMode) return;
            ResourceFactor = resourceFactor > 0 ? resourceFactor : 1f;
            DebugLogs = debugLogs;
            PerformanceMode = performanceMode;
            if (!IsHost || Current != Phase.Lobby) return;
            foreach (Slot s in Slots) if (s.Player != 1) s.Ready = false; // settings changed: everyone confirms again
            BroadcastLobby();
            Notify("자원 " + Settlements.ResourceBoost.Label(ResourceFactor) + ", 디버그 로그 " + (DebugLogs ? "켜짐" : "꺼짐") + ", 먼 좀비 " + (PerformanceMode ? "2틱마다" : "매 틱"));
        }

        /// <summary>The chosen save of a settlement game (mode, settlements, who played which), or null.</summary>
        public static Settlements.Settlements.SaveInfo SaveInfo { get; private set; }

        /// <summary>
        /// Resuming a save (AoE2-like): a player whose name played in it gets their old settlement back. The others keep
        /// what they chose; settlements without a player stay and defend themselves.
        /// </summary>
        private static void ApplySaveSeats()
        {
            if (!IsHost || SaveInfo == null) return;
            foreach (Slot s in Slots)
            {
                if (!s.Taken) continue;
                var match = SaveInfo.Players.FirstOrDefault(p => string.Equals(p.Name, s.Name?.Trim(), StringComparison.Ordinal));
                if (match.Settlement > 0) s.Team = match.Settlement;
                else if (s.Team < 1 || s.Team > SaveInfo.Count) s.Team = 1;
            }
        }

        /// <summary>A save named explicitly (tests, or an older multiplayer save) that is still in the normal save folder: copy it in.</summary>
        private static void BringIntoMultiplayerFolder(string name)
        {
            try
            {
                string mp = MultiplayerFolder();
                // Tests always take the pinned copy (the test scripts restore that one; the multiplayer copy was played on).
                if (!IsHost || Replay.Playing || (!AutoSession.Enabled && File.Exists(Path.Combine(mp, name + ".zxsav")))) return;
                string parent = Path.GetDirectoryName(mp.TrimEnd('\\', '/'));
                if (parent == null || !File.Exists(Path.Combine(parent, name + ".zxsav"))) return;
                foreach (string ext in new[] { ".zxsav", ".zxcheck", Settlements.Settlements.SidecarExtension, SavedGameInfo.Extension })
                {
                    string from = Path.Combine(parent, name + ext);
                    if (File.Exists(from)) File.Copy(from, Path.Combine(mp, name + ext), true); // same name: the save's password derives from it
                }
                Log.Info("Session: copied the save '" + name + "' into the multiplayer save folder " + mp);
            }
            catch (Exception ex) { Log.Error("Session: could not copy the save into the multiplayer folder", ex); }
        }

        /// <summary>
        /// Host: start on They Hunger's fixed map (the default, user 2026-12-10: no map settings). Every player gets a
        /// settlement of their own.
        /// </summary>
        public static void SetFixedMap()
        {
            if (!IsHost) return;
            Mode = "map";
            SaveInfo = null;
            Kind = GameMode.Coop;
            foreach (Slot s in Slots) if (s.Player != 1) s.Ready = false; // settings changed: everyone confirms again
            BroadcastLobby();
            Notify("맵: " + FixedMapGame.Title + ", " + FixedMapGame.Describe());
        }

        /// <summary>Text for lobby lists: the save, the fixed map or the new map's settings.</summary>
        public static string StartDescription() =>
            Mode == "save" ? SaveName ?? "" : Mode == "map" ? FixedMapGame.Title + " 맵" : "새 맵: " + MapSettings.Describe();

        /// <summary>Host: start on a new random map with these settings instead of a save game.</summary>
        public static void SetNewMap(NewMapGame.Settings settings)
        {
            if (!IsHost) return;
            Mode = "newmap";
            MapSettings = settings;
            SaveInfo = null;
            foreach (Slot s in Slots) if (s.Player != 1) s.Ready = false; // settings changed: everyone confirms again
            BroadcastLobby();
            Notify("새 맵: " + settings.Describe());
        }

        /// <summary>Host: why the game can't start yet (null = it can).</summary>
        public static string CannotStartReason()
        {
            if (!IsHost || Current != Phase.Lobby) return "방장만 방에서 게임을 시작할 수 있습니다.";
            if (Mode == "save" && string.IsNullOrEmpty(SaveName)) return "저장된 게임을 고르세요.";
            if (Mode == "save" && !File.Exists(Path.Combine(MultiplayerFolder(), SaveName + ".zxsav"))) return "저장된 게임 '" + SaveName + "'을(를) 찾을 수 없습니다.";
            Slot notReady = Slots.FirstOrDefault(s => s.Taken && !s.Ready);
            if (notReady != null) return notReady.Name + " 님이 준비되지 않았습니다.";
            return null;
        }

        /// <summary>Host: send the save to every client and start.</summary>
        public static bool Start()
        {
            string why = CannotStartReason();
            if (why != null) { Notify(why); return false; }
            LeftGame = false;
            Current = Phase.Starting;
            List<int> players = Slots.Where(s => s.Taken).Select(s => s.Player).ToList();
            string settlements = SettlementSpec(players);
            if (Mode == "map")
            {
                // Nothing to send but a seed and a name: every player has the same map in the same build.
                string start = FixedMapGame.Prefix + FixedMapGame.ForStart().Serialize();
                int mapGameId = (Environment.TickCount & 0x7fffffff) | 1;
                foreach (int player in players.Where(n => n != 1)) Send(player, "S.START|" + mapGameId + "|" + start + "|" + string.Join(",", players) + "|" + settlements + "|" + OptionsText());
                BeginGame(mapGameId, start, players, settlements);
                return true;
            }
            if (Mode == "newmap")
            {
                // Nothing to send but the settings: every player builds the same map from the same seed.
                NewMapGame.Settings map = NewMapGame.ForStart(MapSettings);
                string what = "NEW:" + map.Serialize(true);
                int id = (Environment.TickCount & 0x7fffffff) | 1;
                foreach (int player in players.Where(n => n != 1)) Send(player, "S.START|" + id + "|" + what + "|" + string.Join(",", players) + "|" + settlements + "|" + OptionsText());
                BeginGame(id, what, players, settlements);
                return true;
            }
            if (!SendSaveAndStart(players, settlements)) { Current = Phase.Lobby; return false; }
            return true;
        }

        /// <summary>Host: send the save SaveName to every other player, tell them to start, and start here too.</summary>
        private static bool SendSaveAndStart(List<int> players, string settlements)
        {
            string folder = MultiplayerFolder();
            var files = new List<(string Ext, byte[] Data)>();
            foreach (string ext in new[] { ".zxsav", ".zxcheck", Settlements.Settlements.SidecarExtension })
            {
                string path = Path.Combine(folder, SaveName + ext);
                if (ext == Settlements.Settlements.SidecarExtension && !File.Exists(path)) continue; // only saves of settlement games have one
                if (!File.Exists(path))
                {
                    Notify("저장 파일 " + path + "을(를) 찾을 수 없습니다.");
                    return false;
                }
                files.Add((ext, File.ReadAllBytes(path)));
            }
            foreach (int player in players.Where(n => n != 1))
            {
                foreach (var (ext, data) in files)
                {
                    int count = Math.Max(1, (data.Length + ChunkBytes - 1) / ChunkBytes);
                    for (int i = 0; i < count; i++)
                    {
                        int offset = i * ChunkBytes;
                        Send(player, "S.SAVE|" + SaveName + "|" + ext + "|" + i + "|" + count + "|" + Convert.ToBase64String(data, offset, Math.Min(ChunkBytes, data.Length - offset)));
                    }
                }
            }
            int gameId = (Environment.TickCount & 0x7fffffff) | 1;
            string playerList = string.Join(",", players);
            foreach (int player in players.Where(n => n != 1)) Send(player, "S.START|" + gameId + "|" + SaveName + "|" + playerList + "|" + settlements + "|" + OptionsText());
            Log.Info("Session: sent '" + SaveName + "' (" + files.Sum(f => f.Data.Length) + " bytes) to " + (players.Count - 1) + " client(s)");
            BeginGame(gameId, SaveName, players, settlements);
            return true;
        }

        // ================= resync: everyone reloads the host's game =================

        /// <summary>Players whose game messages still belong to the game before a reload (dropped until they confirm).</summary>
        private static readonly HashSet<int> StaleFrom = new HashSet<int>();

        private static string _gameSettlements = "";
        private static bool _replayStarting; // BeginReplay: no live client logs for a replay
        private static string _gameStartArg = ""; // BeginGame's start: "NEW:<map settings>" or the save's name (replays)

        /// <summary>
        /// Replay playback (Replay.Start): this PC alone plays the recorded game's start as a session game with the
        /// recorded players and settlements; LocalPlayer 1 watches as a spectator.
        /// </summary>
        public static void BeginReplay(string start, List<int> players, string settlements, List<(int Player, int Color, string Name)> slots)
        {
            Leave("replay");
            IsHost = true;
            LocalPlayer = 1;
            foreach (var (player, color, name) in slots)
            {
                if (player < 1 || player > MaxPlayers) continue;
                Slot s = Slots[player - 1];
                s.Taken = true; s.Name = name; s.Color = color; s.Ready = true;
            }
            Current = Phase.Lobby;
            _replayStarting = true;
            try { BeginGame((Environment.TickCount & 0x7fffffff) | 1, start, players, settlements); }
            finally { _replayStarting = false; }
            Notify("리플레이를 시작합니다");
        }

        /// <summary>A resync is reloading the game (tests: the recording of the old game ended, the game goes on).</summary>
        public static volatile bool Resyncing;

        /// <summary>Shown once the reloaded game is on screen.</summary>
        private static string _afterLoadNote;

        /// <summary>The same note in English for the log (test-programme.ps1 looks for "Session: Reloaded from the host's game").</summary>
        private static string _afterLoadLog;

        /// <summary>
        /// The safety net after a desync (to-do, phase A): the host saves the game as it is on the host's PC, sends the save
        /// to everyone, and all players load it, like a game continued from the lobby, without leaving the session. The host
        /// types /resync, or it runs by itself a few seconds after a desync (AutoResyncFrame, user 2026-12-02). The desync stays loud: it is on screen and in the log, and its
        /// diagnostics files are written as usual, so it can still be fixed at the cause.
        /// </summary>
        public static void Resync(string reason = "resync")
        {
            List<int> missing;
            lock (LinksGate) missing = _gamePlayers.Where(n => n != 1 && !Links.ContainsKey(n)).ToList();
            string why = !IsHost ? "방장만 모두의 게임을 다시 불러올 수 있습니다."
                : Current != Phase.InGame || !Lockstep.Active ? "진행 중인 멀티플레이 게임이 없습니다."
                : missing.Count > 0 ? "플레이어 " + string.Join(", ", missing) + " 연결이 끊겨 있습니다. 다시 불러오려면 이 게임의 모든 플레이어가 있어야 합니다 (먼저 다시 참가할 수 있습니다)."
                : string.IsNullOrEmpty(ZXGameState.get_Current()?.Name) ? "이 게임에는 저장할 이름이 없습니다."
                : null;
            if (why != null) { InGameNote(why); return; }
            string name = ZXGameState.get_Current().Name;
            long tick = Determinism.DeterministicClock.Ticks;
            Log.Info("Session: RESYNC (" + reason + ") by the host at tick " + tick + " (desyncs so far: " + Lockstep.Desyncs + "); saving as '" + name + "'");
            SystemChat("방장이 모두의 게임을 다시 불러옵니다 (" + DisplayReason(reason) + ", 틱 " + tick + ").");
            Resyncing = true;
            DXGame.Current.InvokeOnFinishFrame(() =>
            {
                try
                {
                    ZXGame.get_Current().SaveGame(name, null, withWaitWindow: false, readGameState: true);
                    List<int> players = _gamePlayers.ToList();
                    lock (StaleFrom) { StaleFrom.Clear(); foreach (int p in players.Where(n => n != 1)) StaleFrom.Add(p); }
                    lock (AttachGate)
                    {
                        _lockstepAttached = false;
                        Lockstep.Detach();
                        while (GameBuffer.TryDequeue(out _)) { }
                    }
                    _staleDropped = 0;
                    Mode = "save";
                    SaveName = name;
                    _afterLoadNote = "방장의 게임에서 다시 불러왔습니다 (" + DisplayReason(reason) + ", 틱 " + tick + ").";
                    _afterLoadLog = "Reloaded from the host's game (" + reason + " at tick " + tick + ")."; // the tests read this line
                    if (!SendSaveAndStart(players, _gameSettlements)) { Resyncing = false; InGameNote("재동기화 실패: 저장 파일을 찾지 못했습니다."); }
                }
                catch (Exception ex)
                {
                    Resyncing = false; // else every later automatic reload of this game was skipped
                    Log.Error("Session: resync failed", ex);
                    InGameNote("재동기화 실패: " + ex.Message);
                }
            });
        }

        // ---------------- reconnect ----------------

        private const int RejoinReloadSec = 3;
        private static readonly Stopwatch RejoinReload = new Stopwatch();

        /// <summary>Host: a player of the running game, without a link now, under this name?</summary>
        private static bool IsRejoin(string name, out Slot slot)
        {
            slot = null;
            foreach (int n in _gamePlayers)
            {
                if (n == 1) continue;
                Slot s = Slots[n - 1];
                bool linked;
                lock (LinksGate) linked = Links.ContainsKey(n);
                if (!linked && s.Taken && string.Equals(s.Name, name, StringComparison.Ordinal)) { slot = s; return true; }
            }
            return false;
        }

        /// <summary>Host: a player's link was lost during the game. They may come back (reconnect).</summary>
        private static void OnGamePlayerLost(int player)
        {
            string name = player >= 1 && player <= MaxPlayers ? Slots[player - 1].Name : "플레이어 " + player;
            InGameNote(name + " 님의 연결이 끊겼습니다. 그 정착지는 남아서 스스로 방어합니다. 다시 참가할 수 있습니다 (스팀: 게임 참가 / LAN/IP: 전처럼 방장에게 참가). 그러면 게임을 함께 다시 불러옵니다.");
            SteamNet.OpenForRejoin();
        }

        private static readonly Stopwatch TestRejoin = new Stopwatch();

        /// <summary>Test (TestRejoinAtTick, a client): the connection to the host breaks; 3 s later we join again.</summary>
        public static void TestDropLink()
        {
            ILink link;
            lock (LinksGate) Links.TryGetValue(1, out link);
            Log.Info("Session: test breaks the connection to the host at tick " + Determinism.DeterministicClock.Ticks);
            try { link?.Close(); } catch { }
            TestRejoin.Restart();
        }

        /// <summary>Host, every frame: reload the game once a player is back.</summary>
        private static void RejoinFrame()
        {
            if (TestRejoin.IsRunning && TestRejoin.Elapsed.TotalSeconds > 3) { TestRejoin.Reset(); AutoSession.RejoinForTest(); }
            AutoResyncFrame();
            if (!RejoinReload.IsRunning || RejoinReload.Elapsed.TotalSeconds < RejoinReloadSec) return;
            RejoinReload.Reset();
            if (!IsHost || Current != Phase.InGame) return;
            Resync("reconnect");
        }

        /// <summary>Lockstep found a desync (main thread): say it on screen, not only in the log.</summary>
        public static void ShowDesync(long tick, int player)
        {
            string who = PlayerName(player);
            bool auto = AutoResyncAllowed();
            string text = "동기화 오류 - " + who + " (틱 " + tick + ", 버그입니다. 로그는 보관됩니다). "
                          + (auto ? "몇 초 후 방장의 게임에서 다시 불러옵니다."
                              : IsHost ? "채팅에 /resync를 입력하면 모두가 내 게임에서 다시 불러옵니다." : "방장이 /resync를 입력하면 모두가 방장의 게임에서 다시 불러옵니다.");
            if (auto && IsHost) AutoResync.Restart();
            if (!auto && IsHost) Log.Info("Session: no automatic resync: already " + AutoResyncTimes.Count + " in the last 10 minutes (at most " + MaxAutoResyncs + ")");
            AddChat(text);
            Notify();
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, Color.OrangeRed, 20000); } catch { }
        }

        private static string PlayerName(int player) =>
            player == 1 ? "방장" : (player >= 1 && player <= MaxPlayers && Slots[player - 1].Name.Length > 0 ? Slots[player - 1].Name : "플레이어 " + player);

        /// <summary>Lockstep found a desync and LiveFix corrects it while the game runs (main thread): loud, as a desync is.</summary>
        public static void ShowLiveFix(long tick, int player)
        {
            string text = "동기화 오류 - " + PlayerName(player) + " (틱 " + tick + ", 버그입니다. 로그는 보관됩니다). "
                          + (IsHost ? "게임을 멈추지 않고 바로잡는 중..." : "방장이 바로잡습니다. 가능하면 게임 중에, 안 되면 게임을 다시 불러와서.");
            AddChat(text);
            Notify();
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, Color.OrangeRed, 8000); } catch { }
        }

        /// <summary>LiveFix: a correction held (host, main thread).</summary>
        public static void LiveFixNote(int player, bool good, string what)
        {
            string text = (good ? "동기화 복구 - " : "") + PlayerName(player) + ": " + what + ".";
            AddChat(text);
            Notify();
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, good ? Color.LightGreen : Color.Gold, 6000); } catch { }
        }

        /// <summary>
        /// LiveFix gave up (host, main thread): the old way, the automatic reload (AutoResyncFrame, at most
        /// <see cref="MaxAutoResyncs"/> per 10 minutes), or /resync by hand.
        /// </summary>
        public static void LiveFixFailed(int player, long tick, string why)
        {
            if (!IsHost) return;
            bool auto = AutoResyncAllowed();
            string text = "동기화 오류를 게임 중에 바로잡지 못했습니다 - " + PlayerName(player) + " (틱 " + tick + "): " + why + ". "
                          + (auto ? "몇 초 후 방장의 게임에서 다시 불러옵니다." : "채팅에 /resync를 입력하면 모두가 내 게임에서 다시 불러옵니다.");
            if (auto) AutoResync.Restart();
            AddChat(text);
            Notify();
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, Color.OrangeRed, 20000); } catch { }
        }

        // ---------------- automatic resync ----------------

        /// <summary>
        /// User's decision (2026-12-02): after a desync the host reloads everyone automatically (the same as /resync), so
        /// nobody has to type. The desync stays loud: the message, the log and the diagnostics files are as before, so it
        /// can still be fixed at the cause. The reload waits <see cref="AutoResyncDelaySec"/> s so the diagnostics are
        /// written and the clients' logs are on their way first. At most <see cref="MaxAutoResyncs"/> per 10 minutes: a
        /// desync that comes back right after every reload must not turn into an endless reload loop (then /resync by hand).
        /// </summary>
        private const int AutoResyncDelaySec = 4;
        private const int MaxAutoResyncs = 3;
        private static readonly Stopwatch AutoResync = new Stopwatch();
        private static readonly List<DateTime> AutoResyncTimes = new List<DateTime>();

        private static bool AutoResyncAllowed()
        {
            AutoResyncTimes.RemoveAll(t => (DateTime.UtcNow - t).TotalMinutes > 10);
            return AutoResyncTimes.Count < MaxAutoResyncs;
        }

        private static void AutoResyncFrame()
        {
            if (!AutoResync.IsRunning || AutoResync.Elapsed.TotalSeconds < AutoResyncDelaySec) return;
            AutoResync.Reset();
            if (!IsHost || Current != Phase.InGame || Resyncing)
            {
                Log.Info("Session: automatic resync skipped (host " + IsHost + ", phase " + Current + ", already reloading " + Resyncing + ")");
                return;
            }
            AutoResyncTimes.Add(DateTime.UtcNow);
            Log.Info("Session: automatic resync " + AutoResyncTimes.Count + " of at most " + MaxAutoResyncs + " per 10 minutes");
            Resync("automatic, after a desync");
        }

        /// <param name="log">The log line, when it must stay as it was (tests read it); else the shown text.</param>
        private static void InGameNote(string text, string log = null)
        {
            Log.Info("Session: " + (log ?? text));
            AddChat(text);
            Notify();
            try { ZXSystem_GameLevel.get_Current()?.ShowMessage(text, Color.Gold, 8000); } catch { }
        }

        /// <summary>
        /// Host: the settlement of each player ("1,1,2", players' order), or "" for one shared colony. The lobby's
        /// settlement column; an unattended test host uses its ini AutoSessionSettlements instead.
        /// </summary>
        private static string SettlementSpec(List<int> players)
        {
            if (Mode == "map") // They Hunger: every player defends a stronghold of their own
                return players.Count > 1 ? "coop:" + string.Join(",", Enumerable.Range(1, players.Count)) : "";
            if (!SettlementsOn) return "";
            if (Mode == "save" && SaveInfo != null)
            {
                // Resuming: the save's own settlement numbers (not renumbered) and its settlement count.
                string seats = string.Join(",", players.Select(p => Math.Max(1, Math.Min(SaveInfo.Count, Slots[p - 1].Team))));
                return (SaveInfo.Versus ? "versus:" : "coop:") + seats + "#" + SaveInfo.Count;
            }
            int[] fromIni = null;
            if (AutoSession.Enabled)
            {
                string ini = "";
                try { ini = Config.Load(ModEntry.DataPath).AutoSessionSettlements; } catch { }
                if (ini.Length > 0) fromIni = ini.Split(',').Select(x => ParseInt(x.Trim(), 1)).ToArray();
            }
            string spec = Settlements.Settlements.SpecFromLobby(players,
                p => fromIni != null && p - 1 < fromIni.Length ? fromIni[p - 1] : Slots[p - 1].Team);
            return spec.Length == 0 ? "" : (Kind == GameMode.Versus ? "versus:" : "coop:") + spec;
        }

        // ================= client =================

        /// <summary>Connect to a lobby at <paramref name="address"/>:<paramref name="port"/> (LAN or internet).</summary>
        /// <summary>Client, any transport: leave what we had and wait for a connection. Returns the generation to pass on.</summary>
        public static int BeginJoin(string description)
        {
            Leave("joining another lobby");
            int gen = ++_generation;
            IsHost = false;
            LocalPlayer = 0;
            Current = Phase.Connecting;
            ChatLines.Clear();
            Notify(description + "에 연결 중...");
            return gen;
        }

        /// <summary>Client: the connection to the host is open; say hello over it. Any thread.</summary>
        public static void JoinOverLink(int gen, string name, string passwordHash, Func<Action<string>, Action<string>, ILink> create)
        {
            if (gen != _generation) return;
            var holder = new ILink[1];
            int hostPlayer = 1;
            holder[0] = create(line => Received(gen, () => hostPlayer, _ => { }, holder[0], line), reason => Closed(gen, () => hostPlayer, reason));
            lock (LinksGate) Links[1] = holder[0];
            holder[0].Send("S.HELLO|" + ProtocolVersion + "|" + BuildInfo.Id + "|" + Clean(name) + "|" + passwordHash + "|" + Determinism.OwnPhysics.Tag);
        }

        /// <summary>Client: connecting did not work. Any thread.</summary>
        public static void JoinFailed(int gen, string message) =>
            Queue(gen, () => { Current = Phase.Idle; Notify(message); });

        public static void Join(string name, string address, int port, string password = "")
        {
            string passwordHash = HashPassword(password);
            int gen = BeginJoin(address + ":" + port);
            new Thread(() =>
            {
                try
                {
                    var client = new TcpClient();
                    IAsyncResult ar = client.BeginConnect(address, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10)) || !client.Connected)
                    {
                        try { client.Close(); } catch { }
                        JoinFailed(gen, address + ":" + port + "에 연결할 수 없습니다 (10초 동안 응답 없음).");
                        return;
                    }
                    client.EndConnect(ar);
                    client.NoDelay = true;
                    JoinOverLink(gen, name, passwordHash, (onMessage, onClosed) => new Lockstep.TcpLink(client, onMessage, onClosed));
                }
                catch (Exception ex)
                {
                    JoinFailed(gen, address + ":" + port + "에 연결할 수 없습니다: " + ex.Message);
                }
            }) { IsBackground = true, Name = "TABMultiplayer session connect" }.Start();
        }

        public static void SetReady(bool ready)
        {
            if (IsHost || Current != Phase.Lobby) return;
            Send(1, "S.READY|" + (ready ? 1 : 0));
        }

        /// <summary>Host: the kind of game. Everyone confirms again.</summary>
        public static void SetGameMode(GameMode mode)
        {
            if (!IsHost || Current != Phase.Lobby || mode == Kind) return;
            if (Mode == "save" && SaveInfo != null) { Notify("이 저장된 게임은 " + DisplayMode(Kind) + " 게임이라 모드를 바꿀 수 없습니다."); return; }
            Kind = mode;
            foreach (Slot s in Slots) if (s.Player != 1) s.Ready = false;
            BroadcastLobby();
            Notify("게임 모드: " + DisplayMode(mode));
        }

        /// <summary>Host's starting mode: ini AutoSessionMode (tests), the old test switch Settlements = co-op, else one settlement.</summary>
        private static GameMode DefaultMode()
        {
            try
            {
                Config c = Config.Load(ModEntry.DataPath);
                string m = (c.AutoSessionMode ?? "").Trim().ToLowerInvariant();
                if (m == "coop" || m == "co-op") return GameMode.Coop;
                if (m == "versus") return GameMode.Versus;
                if (m == "one") return GameMode.One;
                return c.Settlements ? GameMode.Coop : GameMode.One;
            }
            catch { return GameMode.One; }
        }

        public static void SetColorTeam(int color, int team)
        {
            if (Current != Phase.Lobby) return;
            if (IsHost) { ApplySet(1, color, team); return; }
            Send(1, "S.SET|" + color + "|" + team);
        }

        public static void Chat(string text)
        {
            text = Clean(text);
            if (text.Length == 0 || Current < Phase.Lobby) return;
            if (IsHost) HostChat(1, text);
            else Send(1, "S.CHAT|" + text);
        }

        // ================= both =================

        /// <summary>Leave the lobby (or the session after the game). Closes every link.</summary>
        public static void Leave(string reason = "left")
        {
            _generation++;
            List<ILink> links;
            lock (LinksGate) { links = Links.Values.ToList(); Links.Clear(); }
            foreach (ILink l in links) { try { l.Close(); } catch { } }
            try { _listener?.Stop(); } catch { }
            _listener = null;
            LanDiscovery.StopResponder();
            _passwordHash = "";
            SteamNet.LeaveLobby();
            bool wasActive = Current != Phase.Idle;
            Current = Phase.Idle;
            LeftGame = false;
            IsHost = false;
            LocalPlayer = 0;
            foreach (Slot s in Slots) { s.Taken = false; s.Open = true; s.Ready = false; s.Name = ""; }
            lock (AttachGate)
            {
                _lockstepAttached = false;
                while (GameBuffer.TryDequeue(out _)) { }
            }
            // Leftovers of this session's games must not reach the next session, which reuses the player numbers: a player
            // still marked as "before a reload" had every game message of the next game dropped. The reload budget and its
            // timers belong to one session too (a new lobby is a fresh start).
            int stale;
            lock (StaleFrom) { stale = StaleFrom.Count; StaleFrom.Clear(); }
            if (stale > 0) Log.Info("Session: " + stale + " player(s) were still marked as before a reload; cleared");
            _staleDropped = 0;
            AutoResyncTimes.Clear();
            AutoResync.Reset();
            RejoinReload.Reset();
            Resyncing = false;
            _afterLoadNote = null;
            _afterLoadLog = null;
            Replay.EndRecording();
            GameZip.Finish("left: " + reason);
            Replay.Stop();
            if (wasActive) Notify("방을 나왔습니다 (" + DisplayReason(reason) + ")");
            RefreshMenuSaves();
        }

        /// <summary>The save folder the main menu listed when it last loaded (MenuPatch), for RefreshMenuSaves and the tests.</summary>
        internal static string MenuListedFolder { get; private set; }

        /// <summary>Main thread: the player is back on the main menu (or on the way there) while a session game is open.</summary>
        internal static void MarkLeftGame(string how)
        {
            if (LeftGame || Current < Phase.Starting) return;
            LeftGame = true;
            Log.Info("Session: left the game (" + how + "); the save folder is the player's own again: " + ZXGame.get_SaveGameFolder());
        }

        /// <summary>
        /// Safety net once the session ended: if the main menu on screen listed its saves from another folder than the one in
        /// use now, list them again (vanilla only reads them when the main menu loads).
        /// </summary>
        private static void RefreshMenuSaves()
        {
            try
            {
                ZXGame zx = ZXGame.get_Current();
                if (!(zx?.CurrentGameSystem is ZXSystem_StartScreen screen) || MenuListedFolder == null) return;
                string folder = ZXGame.get_SaveGameFolder();
                if (string.Equals(folder, MenuListedFolder, StringComparison.OrdinalIgnoreCase)) return;
                Log.Info("Session: the main menu listed the saves in " + MenuListedFolder + "; listing them again from " + folder);
                MenuListedFolder = folder;
                ZXSystem_StartScreen._SaveInfos = zx.GetSaveGameInfos();
                screen.Update();
            }
            catch (Exception ex) { Log.Error("Session: could not list the main menu's saves again", ex); }
        }

        /// <summary>The ways back to the main menu (Exit (no save), Save and Exit, a failed load) go through ShowStartScreen.</summary>
        [HarmonyPatch(typeof(ZXGame), nameof(ZXGame.ShowStartScreen))]
        private static class ShowStartScreenPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { MarkLeftGame("back to the main menu"); }
                catch (Exception ex) { Log.Error("Session: ShowStartScreen check failed", ex); }
            }
        }

        /// <summary>
        /// The main menu reads the save list while it loads: never from a session folder. Also covers a way to the main menu
        /// that does not go through ShowStartScreen.
        /// </summary>
        [HarmonyPatch(typeof(ZXSystem_StartScreen), nameof(ZXSystem_StartScreen.OnLoad))]
        private static class MenuPatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { MarkLeftGame("the main menu loads"); }
                catch (Exception ex) { Log.Error("Session: main menu check failed", ex); }
            }

            [HarmonyPostfix]
            private static void Postfix()
            {
                try
                {
                    MenuListedFolder = ZXGame.get_SaveGameFolder();
                    Log.Info("Session: the main menu lists " + (ZXSystem_StartScreen._SaveInfos?.Count ?? -1) + " save(s) from " + MenuListedFolder
                             + (Current != Phase.Idle ? " (session " + Current + ", left the game " + LeftGame + ")" : ""));
                }
                catch (Exception ex) { Log.Error("Session: main menu log failed", ex); }
            }
        }

        private static void Send(int player, string message)
        {
            ILink link;
            lock (LinksGate) Links.TryGetValue(player, out link);
            if (link == null)
            {
                if (message.StartsWith("S.LOG", StringComparison.Ordinal) || message.StartsWith("S.FILE", StringComparison.Ordinal))
                    Log.Info("Session: player " + player + " is gone; not sending " + message.Substring(0, Math.Min(12, message.Length)) + "…");
                return;
            }
            try { link.Send(message); }
            catch (Exception ex) { Log.Error("Session: sending to player " + player + " failed: " + ex.Message); }
        }

        /// <summary>Client: a lobby-layer message to the host (also during the game, e.g. LogShipper).</summary>
        public static void SendToHost(string message) => Send(1, message);

        private static void Broadcast(string message)
        {
            List<int> players;
            lock (LinksGate) players = Links.Keys.ToList();
            foreach (int p in players) Send(p, message);
        }

        private static void BroadcastLobby()
        {
            if (!IsHost) return;
            Broadcast("S.LOBBY|" + Mode + ";" + SaveName + ";" + MapSettings.Serialize(false) + ";" + ((int)Kind).ToString(CultureInfo.InvariantCulture) + ";" + OptionsText().Replace(",", ";") + "|" + string.Join("|", Slots.Select(s => s.Encode())));
            SteamNet.UpdateLobbyData();
        }

        private static void ApplySet(int player, int color, int team)
        {
            Slot s = Slots[player - 1];
            if (!s.Taken) return;
            if (color >= 0 && color < ColorNames.Length && !Slots.Any(o => o != s && o.Taken && o.Color == color)) s.Color = color;
            if (team >= 1 && team <= MaxPlayers) s.Team = team;
            BroadcastLobby();
            Notify();
        }

        private static void HostChat(int player, string text)
        {
            if (text.Trim().Equals("/resync", StringComparison.OrdinalIgnoreCase))
            {
                if (player == 1) Resync();
                else Send(player, "S.CHAT|0|/resync는 방장만 입력할 수 있습니다 (모두의 게임을 다시 불러옵니다).");
                return;
            }
            // Team channel (phase E): "/t text" in a versus game goes to the own settlement's players only.
            if (text.StartsWith("/t ", StringComparison.OrdinalIgnoreCase) && Settlements.Settlements.Versus && Current == Phase.InGame)
            {
                string msg = text.Substring(3).Trim();
                if (msg.Length == 0) return;
                int team = Settlements.Settlements.SettlementOfPlayer(player);
                string teamLine = "[팀] " + Slots[player - 1].Name + ": " + msg;
                foreach (Slot s in Slots)
                {
                    if (!s.Taken || Settlements.Settlements.SettlementOfPlayer(s.Player) != team) continue;
                    if (s.Player == 1) { AddChat(teamLine); continue; }
                    Send(s.Player, "S.CHAT|0|" + teamLine);
                }
                Log.Info("Session: team chat of player " + player + " to settlement " + team);
                Notify();
                return;
            }
            string line = Slots[player - 1].Name + ": " + text;
            AddChat(line);
            Broadcast("S.CHAT|" + player + "|" + text);
            Notify();
        }


        /// <summary>A map ping arrived (player, cell). Main thread.</summary>
        public static event Action<int, int, int> Pinged;

        /// <summary>Ping a map cell for everyone (Alt+click). Through the host like chat; never through lockstep.</summary>
        public static void MapPing(int x, int y)
        {
            if (Current != Phase.InGame) return;
            if (IsHost) HostPing(1, x, y);
            else Send(1, "S.MPING|" + x + "|" + y);
        }

        /// <summary>Another player's selection changed (player, entity IDs). Main thread. Display only.</summary>
        public static event Action<int, ulong[]> RemoteSelection;

        /// <summary>
        /// Our selection for the others to see (user, 2026-12-03: "see what they selected"). Through the host like chat and
        /// pings, never through lockstep: a selection is local UI state and never touches the simulation.
        /// </summary>
        public static void SendSelection(ulong[] ids)
        {
            if (Current != Phase.InGame) return;
            string list = string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
            if (IsHost) Broadcast("S.SEL|1|" + list);
            else Send(1, "S.SEL|" + list);
        }

        /// <summary>
        /// A teammate placed a building (player, command ID, mouse world position, the order's target cell area or empty).
        /// Display only; the receiver queues it.
        /// </summary>
        public static event Action<int, int, System.Drawing.PointF, System.Drawing.Rectangle> RemoteGhost;

        /// <summary>
        /// Our placement, for the teammates' ghosts (user, 2026-12-03/04: see what the others place, also while paused). A
        /// hint only, like a selection or a ping: it never touches the lockstep, the ticks or the simulation. The order itself
        /// leaves at its boundary (the host's only when that boundary closes, which never happens while paused); this message
        /// leaves at the click. Never in versus (it would show the enemy's building plans).
        /// </summary>
        public static void SendGhost(int commandId, System.Drawing.PointF mouse, System.Drawing.Rectangle area)
        {
            if (Current != Phase.InGame) return;
            // The target cell area is where the building will stand (the game's cursor centres it on the clicked cell, and the
            // player may have turned it): the teammates draw exactly that, not a guess from the mouse.
            string body = commandId.ToString(CultureInfo.InvariantCulture) + "|" + mouse.X.ToString("R", CultureInfo.InvariantCulture) + "|" + mouse.Y.ToString("R", CultureInfo.InvariantCulture)
                + "|" + area.X.ToString(CultureInfo.InvariantCulture) + "|" + area.Y.ToString(CultureInfo.InvariantCulture) + "|" + area.Width.ToString(CultureInfo.InvariantCulture) + "|" + area.Height.ToString(CultureInfo.InvariantCulture);
            if (IsHost) RelayGhost(1, body);
            else Send(1, "S.GHOST|" + body);
        }

        /// <summary>May <paramref name="viewer"/> see <paramref name="placer"/>'s ghosts? Teammates: one settlement, co-op allies, or the same settlement in versus.</summary>
        public static bool SeesGhostsOf(int viewer, int placer) =>
            !Settlements.Settlements.Versus || Settlements.Settlements.SettlementOfPlayer(viewer) == Settlements.Settlements.SettlementOfPlayer(placer);

        /// <summary>Host: pass a placement on to the teammates of its placer only (in versus the enemy never receives it).</summary>
        private static void RelayGhost(int placer, string body)
        {
            List<int> players;
            lock (LinksGate) players = Links.Keys.ToList();
            foreach (int p in players)
                if (p != placer && SeesGhostsOf(p, placer)) Send(p, "S.GHOST|" + placer + "|" + body);
        }

        /// <summary>f = the fields after the player: command|x|y[|areaX|areaY|areaW|areaH].</summary>
        private static void RaiseGhost(int player, string[] f)
        {
            if (f.Length < 3) return;
            if (!int.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cmd)) return;
            if (!float.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float fx) || !float.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float fy)) return;
            var area = System.Drawing.Rectangle.Empty;
            if (f.Length >= 7) area = new System.Drawing.Rectangle(ParseInt(f[3], 0), ParseInt(f[4], 0), ParseInt(f[5], 0), ParseInt(f[6], 0));
            try { RemoteGhost?.Invoke(player, cmd, new System.Drawing.PointF(fx, fy), area); }
            catch (Exception ex) { Log.Error("Session: a teammate's ghost failed", ex); }
        }

        private static ulong[] ParseIds(string s) =>
            (s ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => ulong.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v) ? v : 0UL)
                .Where(v => v != 0).Take(60).ToArray();

        private static void HostPing(int player, int x, int y)
        {
            Broadcast("S.MPING|" + x + "|" + y + "|" + player);
            RaisePing(player, x, y);
        }

        private static void RaisePing(int player, int x, int y)
        {
            try { Pinged?.Invoke(player, x, y); }
            catch (Exception ex) { Log.Error("Session: map ping failed", ex); }
        }

        // ---------------- start countdown ----------------

        private const int CountdownSec = 3;
        private static readonly System.Diagnostics.Stopwatch Countdown = new System.Diagnostics.Stopwatch();
        private static int _countdownShown;

        /// <summary>True while the host counts down to the start.</summary>
        public static bool CountingDown => Countdown.IsRunning;

        /// <summary>
        /// Host: start after a short countdown in the lobby chat ("Starting in 3… 2… 1…"), so everyone sees it coming.
        /// Pressing Start again cancels it; so does a player who leaves or is no longer ready.
        /// </summary>
        public static void StartWithCountdown()
        {
            if (Countdown.IsRunning) { CancelCountdown("방장이 취소함"); return; }
            string why = CannotStartReason();
            if (why != null) { Notify(why); return; }
            Countdown.Restart();
            _countdownShown = 0;
            SystemChat(CountdownSec + "초 후 시작…");
            Notify(CountdownSec + "초 후 시작합니다 (취소하려면 시작을 다시 누르세요)");
        }

        private static void CancelCountdown(string reason)
        {
            Countdown.Reset();
            SystemChat("시작 취소: " + reason + ".");
            Notify("시작 취소: " + reason);
        }

        private static void CountdownFrame()
        {
            if (!Countdown.IsRunning) return;
            if (!IsHost || Current != Phase.Lobby) { Countdown.Reset(); return; }
            string why = CannotStartReason();
            if (why != null) { CancelCountdown(why.TrimEnd('.')); return; }
            int elapsed = (int)Countdown.Elapsed.TotalSeconds;
            if (elapsed >= CountdownSec) { Countdown.Reset(); Start(); return; }
            if (elapsed > _countdownShown) { _countdownShown = elapsed; SystemChat((CountdownSec - elapsed) + "…"); }
        }

        /// <summary>Host: a lobby chat line without a player name (S.CHAT|0|text).</summary>
        private static void SystemChat(string text)
        {
            if (!IsHost) return;
            AddChat(text);
            Broadcast("S.CHAT|0|" + text);
            Notify();
        }
        private static void AddChat(string line)
        {
            ChatLines.Add(line);
            if (ChatLines.Count > 50) ChatLines.RemoveAt(0);
        }

        private static void DropPlayer(int player, string reason)
        {
            ILink link;
            lock (LinksGate) { Links.TryGetValue(player, out link); Links.Remove(player); }
            try { link?.Close(); } catch { }
            Slot s = Slots[player - 1];
            if (!s.Taken) return;
            AddChat(s.Name + " 님이 나갔습니다 (" + DisplayReason(reason) + ")");
            s.Taken = false;
            s.Ready = false;
            s.Name = "";
            BroadcastLobby();
            Notify("플레이어 " + player + " 님이 방을 나갔습니다 (" + DisplayReason(reason) + ")");
        }

        /// <summary>Network thread: hand the action to the main thread, unless it belongs to an older lobby.</summary>
        private static void Queue(int gen, Action action) => MainThread.Enqueue(() => { if (gen == _generation) action(); });

        /// <summary>A line from a link (network thread). Game messages go to Lockstep, lobby messages to the main thread.</summary>
        private static void Received(int gen, Func<int> player, Action<int> setPlayer, ILink link, string line)
        {
            if (gen != _generation) return;
            if (!line.StartsWith("S.", StringComparison.Ordinal))
            {
                // A game message: straight to Lockstep (its own thread rules), or keep it until our level has loaded.
                // After a resync, a player's messages of the old game are dropped until it confirms (S.GAMEON).
                if (StaleFrom.Count > 0)
                {
                    int who = player();
                    lock (StaleFrom)
                        if (StaleFrom.Contains(who))
                        {
                            if (_staleDropped++ < 5) Log.Info("Session: dropped a message of player " + who + " from before the reload: " + Head(line));
                            return;
                        }
                }
                lock (AttachGate)
                {
                    if (_lockstepAttached) Lockstep.Deliver(player(), line);
                    else GameBuffer.Enqueue((player(), line));
                }
                return;
            }
            string[] p = line.Split('|');
            if (p[0] == "S.GAMEON")
            {
                // On the link's own thread, not on the main thread: the game messages right behind it on this link belong to
                // the reloaded game. Handled on the main thread, they were dropped as old ones while the host's main thread was
                // still busy with its own load (the client's CLOSE of the first boundaries lost: the reloaded game stood still
                // at tick 4-8 and the player was dropped later).
                int who = player();
                bool was;
                lock (StaleFrom) was = StaleFrom.Remove(who);
                if (IsHost && was) Log.Info("Session: player " + who + " is in the reloaded game (S.GAMEON " + (p.Length > 1 ? p[1] : "?") + ")");
                return;
            }
            if (p[0] == "S.SAVE") // big; handle the chunk here, not on the main thread
            {
                Queue(gen, () => ReceiveSaveChunk(p[1], p[2], int.Parse(p[3], CultureInfo.InvariantCulture), int.Parse(p[4], CultureInfo.InvariantCulture), p[5]));
                return;
            }
            Queue(gen, () => Handle(player(), setPlayer, link, p));
        }

        private static void Closed(int gen, Func<int> player, string reason)
        {
            if (gen != _generation) return;
            int who = player();
            if (_lockstepAttached && who > 0)
            {
                // A closed link takes no more messages (LogShipper would only log send errors after the host left).
                lock (LinksGate) Links.Remove(who);
                Lockstep.LinkLost(who, reason); // in the game: Lockstep decides (the game goes on)
                if (IsHost) Queue(gen, () => OnGamePlayerLost(who));
                return;
            }
            Queue(gen, () =>
            {
                if (IsHost)
                {
                    if (who > 0) DropPlayer(who, reason);
                }
                else if (Current != Phase.Idle && Current != Phase.InGame)
                {
                    Leave("the host closed the connection");
                    Notify("방장과의 연결이 닫혔습니다.");
                }
            });
        }

        /// <summary>Main thread: a lobby message.</summary>
        private static void Handle(int from, Action<int> setPlayer, ILink link, string[] p)
        {
            switch (p[0])
            {
                // ---- host side ----
                case "S.HELLO":
                    if (IsHost) OnHello(link, p, setPlayer);
                    break;
                case "S.LOG": // host: S.LOG|base64 (new lines of a client's log; older clients)
                    if (IsHost && from > 1 && from <= MaxPlayers && p.Length > 1) LiveLog.ClientLog(from, Slots[from - 1].Name, p[1], false, -1, 0);
                    break;
                case "S.LOG2": // host: S.LOG2|clientTick|clientUnixMs|base64(gzip) (new lines of a client's log, every 5 s)
                    if (IsHost && from > 1 && from <= MaxPlayers && p.Length > 3)
                    {
                        long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long clientTick);
                        long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long clientMs);
                        LiveLog.ClientLog(from, Slots[from - 1].Name, p[3], true, clientTick, clientMs);
                    }
                    break;
                case "S.FILE": // host: S.FILE|name|index|count|base64 (a gzipped recording file of a client; checked in LiveLog)
                    if (IsHost && from > 1 && from <= MaxPlayers && p.Length > 4) LiveLog.FileChunk(from, Slots[from - 1].Name, p[1], p[2], p[3], p[4]);
                    break;
                case "S.READY":
                    if (IsHost && from > 1 && Current == Phase.Lobby) { Slots[from - 1].Ready = p.Length > 1 && p[1] == "1"; BroadcastLobby(); Notify(); }
                    break;
                case "S.SET":
                    if (IsHost && from > 1 && p.Length > 2) ApplySet(from, ParseInt(p[1], -1), ParseInt(p[2], 0));
                    break;
                case "S.MPING": // client -> host: S.MPING|x|y; host -> all: S.MPING|x|y|player
                {
                    if (p.Length < 3) break;
                    int x = ParseInt(p[1], -1), y = ParseInt(p[2], -1);
                    if (x < 0 || y < 0) break;
                    if (IsHost && from > 1) HostPing(from, x, y);
                    else if (!IsHost && p.Length > 3) RaisePing(ParseInt(p[3], 0), x, y);
                    break;
                }
                case "S.GHOST": // client -> host: S.GHOST|command|x|y|ax|ay|aw|ah; host -> teammates: S.GHOST|player|command|... (display only)
                    if (IsHost && from > 1 && p.Length > 3)
                    {
                        string[] fields = p.Skip(1).ToArray();
                        RelayGhost(from, string.Join("|", fields));
                        if (SeesGhostsOf(1, from)) RaiseGhost(from, fields);
                    }
                    else if (!IsHost && p.Length > 4)
                    {
                        int who = ParseInt(p[1], 0);
                        if (who >= 1 && who <= MaxPlayers && who != Lockstep.LocalPlayer) RaiseGhost(who, p.Skip(2).ToArray());
                    }
                    break;
                case "S.SEL": // client -> host: S.SEL|ids; host -> all: S.SEL|player|ids
                {
                    if (IsHost && from > 1)
                    {
                        string list = p.Length > 1 ? p[1] : "";
                        Broadcast("S.SEL|" + from + "|" + list);
                        RemoteSelection?.Invoke(from, ParseIds(list));
                    }
                    else if (!IsHost && p.Length > 1)
                    {
                        int who = ParseInt(p[1], 0);
                        if (who >= 1 && who <= MaxPlayers && who != Lockstep.LocalPlayer) RemoteSelection?.Invoke(who, ParseIds(p.Length > 2 ? p[2] : ""));
                    }
                    break;
                }
                case "S.CHAT":
                    if (IsHost && from > 1 && p.Length > 1) HostChat(from, Clean(p[1]));
                    else if (!IsHost && p.Length > 2) { int who = ParseInt(p[1], 0); AddChat(who == 0 ? p[2] : (who >= 1 && who <= MaxPlayers ? Slots[who - 1].Name : "?") + ": " + p[2]); Notify(); }
                    break;

                // ---- client side ----
                case "S.WELCOME":
                    LocalPlayer = ParseInt(p[1], 0);
                    Current = Phase.Lobby;
                    Notify("플레이어 " + LocalPlayer + "(으)로 방에 참가했습니다");
                    break;
                case "S.REJECT":
                    Leave("refused");
                    Notify("방장이 거부했습니다: " + (p.Length > 1 ? p[1] : "?"));
                    break;
                case "S.KICK":
                    Leave("kicked");
                    Notify(p.Length > 1 ? p[1] : "방장이 당신을 방에서 내보냈습니다.");
                    break;
                case "S.LOBBY": // S.LOBBY|mode;save|slot1..4
                {
                    string[] ms = p[1].Split(';');
                    Mode = ms[0];
                    SaveName = ms.Length > 1 ? ms[1] : "";
                    if (ms.Length > 2) MapSettings = NewMapGame.Settings.Parse(ms[2]);
                    Kind = ms.Length > 3 ? (GameMode)Math.Max(0, Math.Min(2, ParseInt(ms[3], 0))) : GameMode.One;
                    if (ms.Length > 5) ApplyOptionsText(string.Join(",", ms.Skip(4)));
                    for (int i = 0; i < MaxPlayers && i + 2 < p.Length; i++)
                    {
                        string[] f = p[i + 2].Split(',');
                        Slot s = Slots[i];
                        s.Taken = f[0] == "player";
                        s.Open = f[0] != "closed";
                        s.Name = f.Length > 1 ? f[1] : "";
                        s.Color = f.Length > 2 ? ParseInt(f[2], i) : i;
                        s.Team = f.Length > 3 ? ParseInt(f[3], i + 1) : i + 1;
                        s.Ready = f.Length > 4 && f[4] == "1";
                    }
                    Notify();
                    break;
                }
                // S.GAMEON (client -> host: after this, its game messages belong to the reloaded game) is handled in Received.
                case "S.START": // S.START|gameId|save|players
                {
                    if (!IsHost && !IsFreshStart(p[2]) && !IsSafeSaveName(p[2]))
                    {
                        Log.Error("Session: REFUSED the host's game start: the save name '" + Head(p[2]) + "' is not a plain file name");
                        Leave("the host sent an unsafe save name");
                        Notify("방장의 저장 이름이 일반 파일 이름이 아닙니다. 안전을 위해 게임을 거부했습니다.");
                        break;
                    }
                    var players = p[3].Split(',').Select(s => ParseInt(s, 0)).Where(n => n > 0).ToList();
                    if (!IsHost && p.Length > 5) ApplyOptionsText(p[5]); // the host's game options (resources, debug logs)
                    if (!IsHost && Determinism.DeterminismTest.LevelReady) Resyncing = true; // a game is on screen: it gets replaced
                    if (!IsHost && (Current == Phase.InGame || Lockstep.Active)) // a resync, or our reconnect (we played on alone)
                    {
                        // Resync: the host reloads the game for everyone. Leave this game's lockstep (keep the link), drop
                        // what it still had, and tell the host where the old game's messages end.
                        Log.Info("Session: RESYNC: the host reloads the game from '" + p[2] + "' at our tick " + Determinism.DeterministicClock.Ticks);
                        Resyncing = true;
                        lock (AttachGate)
                        {
                            _lockstepAttached = false;
                            Lockstep.Detach();
                            while (GameBuffer.TryDequeue(out _)) { }
                        }
                        _afterLoadNote = "방장의 게임에서 다시 불러왔습니다 (재동기화).";
                        _afterLoadLog = "Reloaded from the host's game (resync).";
                    }
                    if (!IsHost) Send(1, "S.GAMEON|" + p[1]); // the host takes our game messages from here on
                    BeginGame(ParseInt(p[1], 1), p[2], players, p.Length > 4 ? p[4] : "");
                    break;
                }
            }
        }

        private static string Head(string line) => line.Length <= 40 ? line : line.Substring(0, 40) + "...";

        private static int ParseInt(string s, int fallback) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        // ================= save transfer and start =================

        /// <summary>Folder for the host's save on a client (inside this instance's save folder).</summary>
        public static string SessionSaveFolder() => Path.Combine(Determinism.SaveRestorer.InstanceSavesFolder, SessionSaveFolderName);

        /// <summary>The file types a host may send (the save, its check file and the settlements sidecar).</summary>
        private static readonly string[] SaveFileExtensions = { ".zxsav", ".zxcheck", Settlements.Settlements.SidecarExtension };

        /// <summary>Most chunks one save file may have (256 KB each: 512 MB), so a host cannot make us allocate without bound.</summary>
        private const int MaxSaveChunks = 2048;

        private static readonly HashSet<string> ReservedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
              "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

        /// <summary>
        /// Security (2026-12-05): a save name from the host must be a plain file name, so a stranger's host cannot write or
        /// load files outside the session save folder (e.g. "..\..\Mods\x\x" with a .dll): no folder separators, no "..",
        /// no characters Windows refuses in file names, no device names, at most 120 characters.
        /// </summary>
        public static bool IsSafeSaveName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Trim() != name || name.Contains("..")
                || name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal)) return false;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '/', '\\', ':', '|' }) >= 0) return false;
            if (name.Any(char.IsControl)) return false;
            string stem = name.Split('.')[0].Trim();
            return !ReservedFileNames.Contains(stem) && Path.GetFileName(name) == name && !Path.IsPathRooted(name);
        }

        private static void ReceiveSaveChunk(string name, string ext, int index, int count, string b64)
        {
            if (!IsSafeSaveName(name) || !SaveFileExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
                || count < 1 || count > MaxSaveChunks || index < 0 || index >= count)
            {
                Log.Error("Session: REFUSED a save chunk from the host: name '" + Head(name ?? "") + "', type '" + Head(ext ?? "") + "', chunk " + index + " of " + count);
                return;
            }
            string key = name + ext;
            if (!IncomingSave.TryGetValue(key, out string[] chunks) || chunks.Length != count) IncomingSave[key] = chunks = new string[count];
            chunks[index] = b64;
            if (chunks.Any(c => c == null)) return;
            IncomingSave.Remove(key);
            var bytes = new MemoryStream();
            foreach (string chunk in chunks) { byte[] part = Convert.FromBase64String(chunk); bytes.Write(part, 0, part.Length); }
            string folder = SessionSaveFolder();
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name + ext), bytes.ToArray()); // same file name: the save's password derives from it
            Log.Info("Session: received " + name + ext + " (" + bytes.Length + " bytes) into " + folder);
        }

        private static int _blockedAtStart; // SaveFilter.Blocked when this game began: more means the host's save was refused

        private static void BeginGame(int gameId, string save, List<int> players, string settlements)
        {
            Settlements.Settlements.Configure(players, settlements);
            _gameSettlements = settlements ?? "";
            _gameStartArg = save;
            _blockedAtStart = SaveFilter.Blocked;
            _gameId = gameId;
            _gameStart = DateTime.Now;
            _gamePlayers = players;
            NewMapGame.Settings map = save.StartsWith("NEW:") ? NewMapGame.Settings.Parse(save.Substring(4)) : null;
            FixedMapGame.Settings fixedMap = save.StartsWith(FixedMapGame.Prefix, StringComparison.Ordinal) ? FixedMapGame.Settings.Parse(save.Substring(FixedMapGame.Prefix.Length)) : null;
            SaveName = map != null ? map.Name : fixedMap != null ? fixedMap.Name : save;
            GameZip.Begin(gameId, _gameStart, SaveName);
            if (IsHost && !Replay.Playing && !_replayStarting) LiveLog.Begin(gameId, _gameStart, Slots[0].Name); // Replay.Playing is set after BeginReplay
            LeftGame = false;
            Current = Phase.Starting;
            _pendingLevel = true;
            _unpausePending = true;
            SinceStart.Restart();
            if (IsHost) SteamNet.CloseForJoining();
            if (fixedMap != null)
            {
                Notify("게임 " + gameId + " 시작: 플레이어 " + string.Join(",", players) + ", " + FixedMapGame.Title + " 맵 ('" + fixedMap.Name + "')");
                DXGame.Current.InvokeOnStartFrame(() => FixedMapGame.Start(fixedMap));
                return;
            }
            if (map != null)
            {
                Notify("게임 " + gameId + " 시작: 플레이어 " + string.Join(",", players) + ", 새 맵: " + map.Describe() + " ('" + map.Name + "')");
                DXGame.Current.InvokeOnStartFrame(() => NewMapGame.Start(map));
                return;
            }
            Notify("게임 " + gameId + " 시작: 플레이어 " + string.Join(",", players) + ", '" + save + "' 불러오는 중");
            DXGame.Current.InvokeOnStartFrame(() => ZXGame.get_Current().LoadGameSaved(save));
        }

        /// <summary>Called on level load: true once for the level load that starts the session game.</summary>
        public static bool TakePendingGame()
        {
            if (!_pendingLevel) return false;
            _pendingLevel = false;
            return true;
        }

        /// <summary>Level load of the session game: start lockstep on the session's links and deliver what arrived early.</summary>
        public static void StartLockstep(int inputDelay)
        {
            Dictionary<int, ILink> links;
            lock (LinksGate) links = new Dictionary<int, ILink>(Links);
            if (Replay.Playing)
            {
                // Replay: this PC alone in lockstep; the recorded orders of every player come from the replay.
                Lockstep.StartSession(true, 1, new Dictionary<int, ILink>(), new[] { 1 }, inputDelay, SaveName);
                Replay.Inject();
            }
            else
            {
                Lockstep.StartSession(IsHost, LocalPlayer, links, _gamePlayers, inputDelay, SaveName);
                string saveFolder = IsHost ? MultiplayerFolder() : SessionSaveFolder();
                Replay.BeginRecording(_gameStartArg, SaveName, _gamePlayers, _gameSettlements, saveFolder);
                Determinism.ReplayFeed.Start();
            }
            int early = 0;
            lock (AttachGate)
            {
                _lockstepAttached = true;
                while (GameBuffer.TryDequeue(out var m)) { Lockstep.Deliver(m.Player, m.Line); early++; }
            }
            int stale;
            lock (StaleFrom) stale = StaleFrom.Count;
            Log.Info("Session: lockstep attached for game " + _gameId + " as " + (IsHost ? "host" : "client " + LocalPlayer) + ", links "
                     + string.Join(", ", links.Select(kv => kv.Key + "=" + kv.Value)) + ", " + early + " early message(s)"
                     + (stale > 0 ? ", still waiting for S.GAMEON of " + stale + " player(s)" : ""));
            LogShipper.Reset();
            Current = Phase.InGame;
            Notify();
        }

        // ================= main thread =================

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPrefix]
            private static void Prefix(DXGame __instance)
            {
                try { CountdownFrame(); RejoinFrame(); Frame(__instance); }
                catch (Exception ex) { Log.Error("Session: frame failed", ex); }
            }
        }

        /// <summary>
        /// Back on the main menu while the session thinks a game is starting or running: the save did not load (e.g. a save
        /// from an older game version: the game stays on the menu), or the game ended. Leave, so the lobby can be used again.
        /// </summary>
        private static void WatchMainMenu()
        {
            if (Current < Phase.Starting) { OnMenu.Reset(); return; }
            ZXGame zx = ZXGame.get_Current();
            bool menu = zx?.CurrentGameSystem is ZXSystem_StartScreen && !zx.ChangingScene && !zx.IsLoading;
            if (!menu) { OnMenu.Reset(); return; }
            if (!OnMenu.IsRunning) OnMenu.Start();
            if (Current == Phase.Starting && _pendingLevel && SinceStart.Elapsed.TotalSeconds > 4 && OnMenu.Elapsed.TotalSeconds > 3)
            {
                string save = SaveName;
                _pendingLevel = false;
                _unpausePending = false;
                bool blocked = SaveFilter.Blocked > _blockedAtStart;
                Leave(blocked ? "the host's save holds types that are not allowed" : "the save game did not load");
                Notify(blocked ? "방장의 저장 파일 '" + save + "'에 이 모드가 허용하지 않는 데이터가 있습니다 (안전하지 않을 수 있는 저장 파일). 불러오지 않았습니다."
                               : "저장된 게임 '" + save + "'을(를) 불러올 수 없습니다 (이전 게임 버전의 저장 파일일 수 있습니다). 다른 저장 파일을 고르세요.");
                return;
            }
            if (Current == Phase.InGame && OnMenu.Elapsed.TotalSeconds > 1)
            {
                // A client first sends its log and recording to the host, then leaves a moment later (delivery).
                if (!IsHost && !_finalUploadSent) { _finalUploadSent = true; LogShipper.FinalUpload(); return; }
                if (!IsHost && OnMenu.Elapsed.TotalSeconds < 3) return;
                _finalUploadSent = false;
                Lockstep.Stop();
                Leave("the game ended");
            }
        }

        private static void Frame(DXGame game)
        {
            while (MainThread.TryDequeue(out Action action))
            {
                try { action(); }
                catch (Exception ex) { Log.Error("Session: action failed", ex); }
            }
            AutoSession.Frame();
            Replay.Frame();
            WatchMainMenu();
            CampaignGuard.Frame();
            LogShipper.Frame();
            LiveLog.Frame();
            UI.PendingBuildGhosts.Frame();
            if (!_unpausePending && !_pendingLevel && Current == Phase.InGame && !Resyncing) { UI.LocalControlGroups.Frame(); Determinism.ReplayFeed.Frame(); }
            if (_unpausePending && !_pendingLevel) // after a resync the old level is still on screen until the new one loads
            {
                ZXGame zx = ZXGame.get_Current();
                bool levelShown = DXScene.Current?.RootObject is DXIsometricGridObject && zx != null && !zx.IsLoading && !zx.ChangingScene;
                if (!levelShown) LevelVisible.Reset();
                else if (!LevelVisible.IsRunning) LevelVisible.Start();
                if (levelShown && !IsHost && !Replay.Playing && SaveFilter.Blocked > _blockedAtStart) // as soon as the level shows, before it runs
                {
                    // Security: the game's save reader skips a property whose type SaveFilter refused (an empty catch per
                    // property), so the level loads anyway, without that data. Never play on with it: leave and go back.
                    _unpausePending = false;
                    Resyncing = false;
                    string save = SaveName;
                    Log.Error("Session: the host's save '" + save + "' held " + (SaveFilter.Blocked - _blockedAtStart) + " type(s) that are not allowed: leaving the game");
                    Lockstep.Stop();
                    Leave("the host's save holds types that are not allowed");
                    Notify("방장의 저장 파일 '" + save + "'에 이 모드가 허용하지 않는 데이터가 있습니다 (안전하지 않을 수 있는 저장 파일). 게임에서 나왔습니다.");
                    game.InvokeOnStartFrame(() => ZXGame.get_Current().ShowStartScreen(null, showLoadScreen: true));
                    return;
                }
                if (LevelVisible.Elapsed.TotalSeconds > 1)
                {
                    _unpausePending = false;
                    game.Paused = false;
                    Log.Info("Session: game loaded, unpaused");
                    UI.LocalControlGroups.AfterLoad(reload: _afterLoadNote != null);
                    if (_afterLoadNote != null) { InGameNote(_afterLoadNote, _afterLoadLog); _afterLoadNote = null; _afterLoadLog = null; }
                    Resyncing = false;
                }
            }
        }
    }
}
