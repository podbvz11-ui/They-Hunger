using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DXVision;
using HarmonyLib;
using Steamworks;
using ZX;

namespace TABMultiplayer.Net
{
    /// <summary>
    /// Steam as a second transport for Session (next to TCP): a Steam lobby for finding and inviting, and Steam P2P
    /// (relayed by Steam when needed, so no port forwarding) for the messages. Everything above it is the same as
    /// over TCP: Session's lobby, password, build check, save transfer, start and Lockstep.
    ///  - Host: Session.Host, then <see cref="HostLobby"/> (friends only or public). The lobby data describes the game
    ///    (name, players, save, build, password, phase). Every P2P sender that is a member of our lobby becomes an
    ///    incoming Session link (Session.AcceptIncoming), like an accepted TCP connection.
    ///  - Client: <see cref="JoinLobby"/> (from the list, an invite, "Join game" in the friends list, or
    ///    +connect_lobby on the command line). Once inside, a P2P link to the lobby owner carries S.HELLO.
    ///  - Search: public lobbies (RequestLobbyList, key tabmp=1) and the lobbies of friends playing TAB.
    /// Replaces the milestone 6 SteamSession.
    /// </summary>
    internal static class SteamNet
    {
        public enum LobbyKind { Off, FriendsOnly, Public }

        private const int Channel = 1;
        private const string Marker = "theyhunger";

        public static bool Ready { get; private set; }
        public static CSteamID Lobby { get; private set; } = CSteamID.Nil;
        public static bool LobbyIsOurs { get; private set; }
        public static LobbyKind HostedKind { get; private set; }
        public static bool InLobby => Lobby != CSteamID.Nil;

        private static CSteamID _me;
        private static readonly Stopwatch InitRetry = Stopwatch.StartNew();
        private static readonly object Gate = new object();
        private static readonly Dictionary<ulong, SteamLink> Links = new Dictionary<ulong, SteamLink>();

        // joining
        private static int _joinGen;
        private static string _joinName = "", _joinPasswordHash = "";
        private static CSteamID _pendingJoin = CSteamID.Nil; // from an invite / Join game / command line, handled on the menu

        // Kept in fields: Steamworks.NET unregisters a callback when its object is collected.
        private static Callback<LobbyEnter_t> _onLobbyEnter;
        private static Callback<GameLobbyJoinRequested_t> _onJoinRequested;
        private static Callback<GameRichPresenceJoinRequested_t> _onRichPresenceJoin;
        private static Callback<LobbyChatUpdate_t> _onLobbyChatUpdate;
        private static Callback<P2PSessionRequest_t> _onP2PRequest;
        private static Callback<P2PSessionConnectFail_t> _onP2PFail;
        private static Callback<LobbyDataUpdate_t> _onLobbyData;
        private static CallResult<LobbyCreated_t> _onLobbyCreated;
        private static CallResult<LobbyMatchList_t> _onLobbyList;

        // shutdown
        private static volatile bool _stopping;
        private static Thread _receiveThread;
        private static readonly HashSet<ulong> P2PPeers = new HashSet<ulong>(); // everyone we had a P2P session with

        public static string MyName
        {
            get
            {
                try { return Ready ? SteamFriends.GetPersonaName() : ""; }
                catch { return ""; }
            }
        }

        // ================= init and frame =================

        [HarmonyPatch(typeof(DXGame), "SetCamera")]
        private static class FramePatch
        {
            [HarmonyPrefix]
            private static void Prefix()
            {
                try { Frame(); }
                catch (Exception ex) { Log.Error("SteamNet: frame failed", ex); }
            }
        }

        private static void Frame()
        {
            if (!Ready)
            {
                if (InitRetry.ElapsedMilliseconds < 1000) return;
                InitRetry.Restart();
                TryInit();
                if (!Ready) return;
            }
            SteamAPI.RunCallbacks(); // harmless if the game runs them too
            FinishSearchIfDue();
            HandlePendingJoin();
        }

        private static void TryInit()
        {
            try { _me = SteamUser.GetSteamID(); }
            catch { return; } // Steam not initialised by the game yet
            if (_me == CSteamID.Nil) return;
            Ready = true;
            _onLobbyEnter = Callback<LobbyEnter_t>.Create(OnLobbyEnter);
            _onJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(c =>
            {
                Log.Info("SteamNet: invite accepted / Join game for lobby " + c.m_steamIDLobby);
                _pendingJoin = c.m_steamIDLobby;
            });
            _onRichPresenceJoin = Callback<GameRichPresenceJoinRequested_t>.Create(c => ParseConnect(c.m_rgchConnect));
            _onLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _onP2PRequest = Callback<P2PSessionRequest_t>.Create(OnP2PRequest);
            _onP2PFail = Callback<P2PSessionConnectFail_t>.Create(c =>
            {
                Log.Error("SteamNet: P2P connection to " + Name(c.m_steamIDRemote) + " failed (error " + c.m_eP2PSessionError + ")");
                LinkFor(c.m_steamIDRemote)?.Lost("Steam P2P connection failed (error " + c.m_eP2PSessionError + ")");
            });
            _onLobbyData = Callback<LobbyDataUpdate_t>.Create(OnLobbyData);
            _onLobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _onLobbyList = CallResult<LobbyMatchList_t>.Create(OnLobbyList);
            _receiveThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "TABMultiplayer Steam receive" };
            _receiveThread.Start();
            // Registered after the mod loader's own handler (which marks the exit as normal), so that one runs first.
            AppDomain.CurrentDomain.ProcessExit += (s, e) => ShutdownAtExit();
            Log.Info("SteamNet: ready as " + Name(_me) + " (" + _me + ")");

            // Started by Steam from an invite while the game was not running: +connect_lobby <id>
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "+connect_lobby") ParseConnect("+connect_lobby " + args[i + 1]);
        }

        /// <summary>
        /// The game ends (DXGame.Dispose calls Environment.Exit, which raises ProcessExit while .NET still runs).
        /// Found 2026-11-29: after a Steam P2P game, closing the window hung both players for good. A dump showed the
        /// last thread inside ExitProcess, parked by the CLR in an endless Sleep: during process teardown, Steam's
        /// native code (Steamworks.NET 10 registers every callback as a native object pointing at managed code) called
        /// back into .NET after .NET had shut down, which the CLR answers by blocking that thread forever. Closing
        /// on the menu, with only a lobby, or in a TCP game did not hang.
        /// So: stop our receive thread, close every P2P session, leave the lobby and unregister our callbacks while
        /// .NET still runs. Then end the process right here (TerminateProcess skips the DLL teardown that hung); since
        /// 2026-12-10 always, not only after a P2P session. The game has already saved its settings in Dispose, and the mod loader's own
        /// ProcessExit handler (registered before ours) has already marked the exit as normal.
        /// </summary>
        private static void ShutdownAtExit()
        {
            bool hadP2P;
            try
            {
                if (!Ready) return;
                ExitWatchdog.Step("closing Steam networking");
                _stopping = true;
                try { _receiveThread?.Join(1000); } catch { }
                ulong[] peers;
                lock (Gate)
                {
                    peers = P2PPeers.ToArray();
                    Links.Clear();
                }
                hadP2P = peers.Length > 0;
                foreach (ulong peer in peers)
                    try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(peer)); } catch { }
                try { if (Lobby != CSteamID.Nil) SteamMatchmaking.LeaveLobby(Lobby); } catch { }
                Lobby = CSteamID.Nil;
                foreach (IDisposable callback in new IDisposable[] { _onLobbyEnter, _onJoinRequested, _onRichPresenceJoin, _onLobbyChatUpdate,
                             _onP2PRequest, _onP2PFail, _onLobbyData, _onLobbyCreated, _onLobbyList })
                    try { callback?.Dispose(); } catch { }
                Log.Info("SteamNet: Steam networking closed (" + peers.Length + " P2P peer(s) this run)");
            }
            catch (Exception ex)
            {
                Log.Error("SteamNet: closing Steam networking at exit failed", ex);
                hadP2P = true;
            }
            // Always (2026-12-10): "Exit to desktop" on the main menu still hung after only a Steam lobby search, and
            // Steam's native teardown is the part that hangs. See ExitWatchdog.
            ExitWatchdog.EndProcess(hadP2P ? "Steam networking closed after a P2P session" : "Steam networking closed");
        }

        private static void ParseConnect(string connect)
        {
            string[] parts = (connect ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (parts[i] == "+connect_lobby" && ulong.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong id))
                {
                    Log.Info("SteamNet: join request for lobby " + id + " (" + connect + ")");
                    _pendingJoin = new CSteamID(id);
                    return;
                }
            }
        }

        /// <summary>An invite or Join game: once we are on the main menu, open the multiplayer screen and join.</summary>
        private static void HandlePendingJoin()
        {
            if (_pendingJoin == CSteamID.Nil) return;
            ZXGame zx = ZXGame.get_Current();
            bool menu = zx?.CurrentGameSystem is ZXSystem_StartScreen && !zx.ChangingScene && !zx.IsLoading;
            if (!menu) return;
            CSteamID lobby = _pendingJoin;
            _pendingJoin = CSteamID.Nil;
            if (Session.Current >= Session.Phase.Starting) return;
            UI.MultiplayerMenu.Show();
            JoinLobby(lobby, UI.MultiplayerMenu.PlayerName(), "");
        }

        private static string Name(CSteamID id)
        {
            try { return SteamFriends.GetFriendPersonaName(id); }
            catch { return id.ToString(); }
        }

        // ================= host =================

        /// <summary>Host: open a Steam lobby for the current Session lobby (after Session.Host).</summary>
        public static void HostLobby(LobbyKind kind)
        {
            if (!Ready || kind == LobbyKind.Off || !Session.IsHost) return;
            LeaveLobby();
            HostedKind = kind;
            Log.Info("SteamNet: creating a " + kind + " Steam lobby");
            _onLobbyCreated.Set(SteamMatchmaking.CreateLobby(kind == LobbyKind.Public ? ELobbyType.k_ELobbyTypePublic : ELobbyType.k_ELobbyTypeFriendsOnly, Session.MaxPlayers));
        }

        private static void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
        {
            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                Log.Error("SteamNet: could not create a lobby (" + result.m_eResult + (ioFailure ? ", IO failure" : "") + ")");
                Session.Post(() => Session.RaiseChanged("스팀 방을 만들 수 없습니다 (" + result.m_eResult + "). LAN/IP는 계속 쓸 수 있습니다."));
                return;
            }
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            if (!Session.IsHost || Session.Current != Session.Phase.Lobby)
            {
                SteamMatchmaking.LeaveLobby(lobby); // the Session lobby was closed meanwhile
                return;
            }
            Lobby = lobby;
            LobbyIsOurs = true;
            UpdateLobbyData();
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + lobby.m_SteamID.ToString(CultureInfo.InvariantCulture));
            _presence = ""; UpdatePresence();
            Log.Info("SteamNet: Steam lobby " + lobby + " created (" + HostedKind + ")");
            Session.Post(() => Session.RaiseChanged("스팀 방 준비 완료 (" + (HostedKind == LobbyKind.Public ? "공개" : "친구 전용") + "). 스팀 버튼으로 친구를 초대하세요."));
        }

        /// <summary>The game rules that differ from the game's own, short (lobby browser).</summary>
        public static string RulesText()
        {
            var rules = new List<string>();
            // Display text only (lobby browser on the other PCs; nothing parses it).
            if (Session.ExpertVeterancy) rules.Add("전문가 베테랑");
            if (Math.Abs(Session.ResourceFactor - 1f) > 0.001f) rules.Add("자원 x" + Session.ResourceFactor.ToString("0.#", CultureInfo.InvariantCulture));
            if (Session.FinalDay != Settlements.HungerRules.DefaultFinalDay) rules.Add(Session.FinalDay + "일");
            if (Session.ToughPerDay != Settlements.HungerRules.DefaultTough) rules.Add("체력 " + Settlements.HungerRules.ToughLabel(Session.ToughPerDay));
            if (Session.WavePercent != Settlements.HungerRules.DefaultWaves) rules.Add("웨이브 " + Settlements.HungerRules.WaveLabel(Session.WavePercent));
            return string.Join(", ", rules);
        }

        /// <summary>Host: describe the game in the lobby data (for the lists).</summary>
        public static void UpdateLobbyData()
        {
            if (!Ready || !LobbyIsOurs || Lobby == CSteamID.Nil) return;
            try
            {
                SteamMatchmaking.SetLobbyData(Lobby, Marker, "1");
                SteamMatchmaking.SetLobbyData(Lobby, "build", BuildInfo.Id);
                SteamMatchmaking.SetLobbyData(Lobby, "name", Session.Slots[0].Name);
                SteamMatchmaking.SetLobbyData(Lobby, "players", Session.Slots.Count(s => s.Taken).ToString(CultureInfo.InvariantCulture));
                SteamMatchmaking.SetLobbyData(Lobby, "max", Session.Slots.Count(s => s.Taken || s.Open).ToString(CultureInfo.InvariantCulture));
                SteamMatchmaking.SetLobbyData(Lobby, "save", Session.SaveName ?? "");
                SteamMatchmaking.SetLobbyData(Lobby, "locked", Session.HasPassword ? "1" : "0");
                SteamMatchmaking.SetLobbyData(Lobby, "phase", Session.Current.ToString());
                // For the lobby browser (user, 2026-12-04: strangers find and join each other's games): mode, what is played, rules.
                SteamMatchmaking.SetLobbyData(Lobby, "mode", Session.GameModeNames[(int)Session.Kind]);
                SteamMatchmaking.SetLobbyData(Lobby, "start", Session.StartDescription());
                SteamMatchmaking.SetLobbyData(Lobby, "rules", RulesText());
            }
            catch (Exception ex)
            {
                Log.Error("SteamNet: could not set the lobby data", ex);
            }
        }

        /// <summary>Host: the game starts. Joining is only possible in the lobby before the game.</summary>
        public static void CloseForJoining()
        {
            if (!Ready || !LobbyIsOurs || Lobby == CSteamID.Nil) return;
            UpdateLobbyData();
            SteamMatchmaking.SetLobbyJoinable(Lobby, false);
            SteamFriends.SetRichPresence("connect", null);
            _presence = ""; UpdatePresence();
            Log.Info("SteamNet: game started, Steam lobby closed to new players");
        }

        /// <summary>Host: a player lost the connection during the game; let them join the Steam lobby again (reconnect).</summary>
        public static void OpenForRejoin()
        {
            if (!Ready || !LobbyIsOurs || Lobby == CSteamID.Nil) return;
            UpdateLobbyData();
            SteamMatchmaking.SetLobbyJoinable(Lobby, true);
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + Lobby.m_SteamID.ToString(CultureInfo.InvariantCulture));
            Log.Info("SteamNet: a player left the game; the Steam lobby is open again for them to rejoin");
        }

        /// <summary>Open Steam's dialog to invite friends to the current Steam lobby.</summary>
        public static void Invite()
        {
            if (!Ready || Lobby == CSteamID.Nil) return;
            SteamFriends.ActivateGameOverlayInviteDialog(Lobby);
        }


        private static string _presence = "";

        /// <summary>
        /// Steam friends list: "In a co-op lobby (2/4)" or "Playing co-op (2 players)", and the Steam party grouping
        /// (steam_player_group). Called on every Session change; only sends what changed. Only while in a Steam lobby.
        /// </summary>
        public static void UpdatePresence()
        {
            if (!Ready || Lobby == CSteamID.Nil) return;
            try
            {
                int players = Session.Slots.Count(s => s.Taken);
                int max = Session.Slots.Count(s => s.Taken || s.Open);
                string status = Session.Current == Session.Phase.InGame
                    ? "협동 플레이 중 (" + players + "명)"
                    : "협동 방에서 대기 중 (" + players + "/" + max + ")";
                string key = status + "|" + players;
                if (key == _presence) return;
                _presence = key;
                SteamFriends.SetRichPresence("status", status);
                SteamFriends.SetRichPresence("steam_player_group", Lobby.m_SteamID.ToString(CultureInfo.InvariantCulture));
                SteamFriends.SetRichPresence("steam_player_group_size", players.ToString(CultureInfo.InvariantCulture));
                Log.Info("SteamNet: rich presence '" + status + "'");
            }
            catch (Exception ex) { Log.Error("SteamNet: rich presence failed", ex); }
        }
        /// <summary>Leave the Steam lobby and close every Steam link (Session.Leave calls this).</summary>
        public static void LeaveLobby()
        {
            List<SteamLink> links;
            lock (Gate) { links = Links.Values.ToList(); Links.Clear(); }
            foreach (SteamLink l in links) l.CloseQuietly();
            if (Lobby != CSteamID.Nil && Ready)
            {
                try
                {
                    SteamMatchmaking.LeaveLobby(Lobby);
                    SteamFriends.SetRichPresence("connect", null);
                    SteamFriends.ClearRichPresence(); // status, connect and the party grouping
                    _presence = "";
                }
                catch (Exception ex) { Log.Error("SteamNet: leaving the lobby failed", ex); }
                Log.Info("SteamNet: left Steam lobby " + Lobby);
            }
            Lobby = CSteamID.Nil;
            LobbyIsOurs = false;
        }

        // ================= client =================

        /// <summary>Join a Steam lobby (from the list, an invite or Join game).</summary>
        public static void JoinLobby(CSteamID lobby, string name, string password)
        {
            if (!Ready) return;
            _joinGen = Session.BeginJoin("스팀 방");
            LeaveLobby();
            _joinName = name;
            _joinPasswordHash = Session.HashPassword(password);
            Log.Info("SteamNet: joining Steam lobby " + lobby);
            SteamMatchmaking.JoinLobby(lobby);
        }

        private static void OnLobbyEnter(LobbyEnter_t c)
        {
            var lobby = new CSteamID(c.m_ulSteamIDLobby);
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobby);
            if (owner == _me) return; // our own lobby (host)
            if (c.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                Session.JoinFailed(_joinGen, "스팀 방에 들어갈 수 없습니다 (가득 찼거나 닫혔거나 없어졌을 수 있습니다).");
                return;
            }
            Lobby = lobby;
            LobbyIsOurs = false;
            string build = SteamMatchmaking.GetLobbyData(lobby, "build");
            Log.Info("SteamNet: entered the Steam lobby of " + Name(owner) + " (build " + build + ")");
            if (build != BuildInfo.Id)
            {
                LeaveLobby();
                Session.JoinFailed(_joinGen, "방장의 They Hunger 빌드가 다릅니다 (방장 " + build + ", 나 " + BuildInfo.Id + "). 방장과 같은 zip을 설치하세요.");
                return;
            }
            Session.JoinOverLink(_joinGen, _joinName, _joinPasswordHash, (onMessage, onClosed) => NewLink(owner, onMessage, onClosed));
        }

        // ================= links and P2P =================

        private static SteamLink NewLink(CSteamID to, Action<string> onMessage, Action<string> onClosed)
        {
            var link = new SteamLink(to, onMessage, onClosed);
            lock (Gate)
            {
                Links[to.m_SteamID] = link;
                P2PPeers.Add(to.m_SteamID);
            }
            return link;
        }

        private static SteamLink LinkFor(CSteamID user)
        {
            lock (Gate) return Links.TryGetValue(user.m_SteamID, out SteamLink l) ? l : null;
        }

        private static bool IsLobbyMember(CSteamID user)
        {
            if (Lobby == CSteamID.Nil) return false;
            int n = SteamMatchmaking.GetNumLobbyMembers(Lobby);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(Lobby, i) == user) return true;
            return false;
        }

        private static void OnP2PRequest(P2PSessionRequest_t c)
        {
            CSteamID user = c.m_steamIDRemote;
            if (LinkFor(user) != null || (LobbyIsOurs && IsLobbyMember(user)))
            {
                SteamNetworking.AcceptP2PSessionWithUser(user);
                Log.Info("SteamNet: accepted P2P connection from " + Name(user));
            }
            else
            {
                Log.Info("SteamNet: ignored P2P connection from " + Name(user) + " (not in our lobby)");
            }
        }

        private static void OnLobbyChatUpdate(LobbyChatUpdate_t c)
        {
            var user = new CSteamID(c.m_ulSteamIDUserChanged);
            const uint entered = 0x0001; // k_EChatMemberStateChangeEntered
            if ((c.m_rgfChatMemberStateChange & entered) != 0)
            {
                Log.Info("SteamNet: " + Name(user) + " entered the Steam lobby");
                return;
            }
            Log.Info("SteamNet: " + Name(user) + " left the Steam lobby");
            LinkFor(user)?.Lost("left the Steam lobby");
        }

        private static void ReceiveLoop()
        {
            byte[] buffer = new byte[64 * 1024];
            while (!_stopping)
            {
                try
                {
                    while (SteamNetworking.IsP2PPacketAvailable(out uint size, Channel))
                    {
                        if (buffer.Length < size) buffer = new byte[size];
                        if (!SteamNetworking.ReadP2PPacket(buffer, size, out uint read, out CSteamID from, Channel)) break;
                        string message = Encoding.UTF8.GetString(buffer, 0, (int)read);
                        SteamLink link = LinkFor(from);
                        if (link == null && LobbyIsOurs && IsLobbyMember(from))
                        {
                            // A lobby member talks to us for the first time: a new incoming Session connection.
                            CSteamID who = from;
                            ILink created = Session.AcceptIncoming((onMessage, onClosed) => NewLink(who, onMessage, onClosed), "Steam " + Name(who));
                            link = created as SteamLink;
                        }
                        link?.Deliver(message);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("SteamNet: receive failed", ex);
                    Thread.Sleep(1000);
                }
                Thread.Sleep(1);
            }
        }

        /// <summary>One reliable Steam P2P "connection" to a user: one packet per message.</summary>
        internal sealed class SteamLink : ILink
        {
            private readonly CSteamID _to;
            private readonly Action<string> _onMessage;
            private readonly Action<string> _onClosed;
            private int _closed;

            public SteamLink(CSteamID to, Action<string> onMessage, Action<string> onClosed)
            {
                _to = to;
                _onMessage = onMessage;
                _onClosed = onClosed;
            }

            public void Deliver(string message)
            {
                if (_closed == 0) _onMessage(message);
            }

            public void Send(string message)
            {
                if (_closed != 0) throw new IOException("Steam link to " + _to + " is closed");
                byte[] data = Encoding.UTF8.GetBytes(message);
                if (!SteamNetworking.SendP2PPacket(_to, data, (uint)data.Length, EP2PSend.k_EP2PSendReliable, Channel))
                    throw new IOException("Steam P2P send of " + data.Length + " bytes to " + _to + " failed");
            }

            /// <summary>The other side is gone: tell the owner of the link once.</summary>
            public void Lost(string reason)
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;
                if (Unregister()) try { SteamNetworking.CloseP2PSessionWithUser(_to); } catch { }
                _onClosed(reason);
            }

            /// <summary>We close it (leaving): no close callback.</summary>
            public void CloseQuietly()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;
                bool newer;
                lock (Gate) newer = Links.TryGetValue(_to.m_SteamID, out SteamLink current) && current != this;
                if (!newer) try { SteamNetworking.CloseP2PSessionWithUser(_to); } catch { }
            }

            public void Close()
            {
                Unregister();
                CloseQuietly();
            }

            /// <summary>
            /// Remove this link from SteamNet's table, only if it is still the one there: an old link (of an earlier game
            /// with the same player) must not take out the newer link to the same Steam user, nor close its P2P session.
            /// False when a newer link to that user exists.
            /// </summary>
            private bool Unregister()
            {
                lock (Gate)
                {
                    if (!Links.TryGetValue(_to.m_SteamID, out SteamLink current)) return true;
                    if (current != this) return false;
                    Links.Remove(_to.m_SteamID);
                    return true;
                }
            }

            public override string ToString() => "Steam P2P " + _to;
        }

        // ================= search =================

        public sealed class Found
        {
            public CSteamID Lobby;
            public string Name = "", Save = "", Build = "", Phase = "", Mode = "", Start = "", Rules = "";
            public int Players, MaxPlayers;
            public bool Locked, Friend;

            public bool SameBuild => Build == BuildInfo.Id;
            public bool Joinable => SameBuild && Phase == "Lobby" && Players < MaxPlayers;
        }

        private static Action<List<Found>> _searchDone;
        private static readonly Dictionary<ulong, Found> Results = new Dictionary<ulong, Found>();
        private static readonly HashSet<ulong> FriendLobbies = new HashSet<ulong>();
        private static readonly Stopwatch SearchTime = new Stopwatch();

        /// <summary>Public TAB Multiplayer lobbies and the lobbies of friends; <paramref name="done"/> runs on the main thread after ~2 s.</summary>
        public static void Search(Action<List<Found>> done)
        {
            if (!Ready) { done(new List<Found>()); return; }
            _searchDone = done;
            Results.Clear();
            FriendLobbies.Clear();
            SearchTime.Restart();
            try
            {
                SteamMatchmaking.AddRequestLobbyListStringFilter(Marker, "1", ELobbyComparison.k_ELobbyComparisonEqual);
                SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
                _onLobbyList.Set(SteamMatchmaking.RequestLobbyList());
                AppId_t app = SteamUtils.GetAppID();
                int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
                for (int i = 0; i < count; i++)
                {
                    CSteamID friend = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                    if (!SteamFriends.GetFriendGamePlayed(friend, out FriendGameInfo_t info)) continue;
                    if (info.m_gameID.AppID() != app || !info.m_steamIDLobby.IsValid()) continue;
                    FriendLobbies.Add(info.m_steamIDLobby.m_SteamID);
                    SteamMatchmaking.RequestLobbyData(info.m_steamIDLobby);
                }
            }
            catch (Exception ex)
            {
                Log.Error("SteamNet: search failed", ex);
            }
        }

        private static void OnLobbyList(LobbyMatchList_t result, bool ioFailure)
        {
            if (ioFailure) return;
            for (int i = 0; i < result.m_nLobbiesMatching; i++) AddResult(SteamMatchmaking.GetLobbyByIndex(i), friend: false);
        }

        private static void OnLobbyData(LobbyDataUpdate_t c)
        {
            if (c.m_ulSteamIDLobby != c.m_ulSteamIDMember) return; // member data, not lobby data
            if (FriendLobbies.Contains(c.m_ulSteamIDLobby)) AddResult(new CSteamID(c.m_ulSteamIDLobby), friend: true);
        }

        private static void AddResult(CSteamID lobby, bool friend)
        {
            if (SteamMatchmaking.GetLobbyData(lobby, Marker) != "1") return;
            int I(string key) => int.TryParse(SteamMatchmaking.GetLobbyData(lobby, key), out int v) ? v : 0;
            Results.TryGetValue(lobby.m_SteamID, out Found existing);
            Results[lobby.m_SteamID] = new Found
            {
                Lobby = lobby,
                Name = SteamMatchmaking.GetLobbyData(lobby, "name"),
                Players = I("players"),
                MaxPlayers = I("max"),
                Save = SteamMatchmaking.GetLobbyData(lobby, "save"),
                Build = SteamMatchmaking.GetLobbyData(lobby, "build"),
                Phase = SteamMatchmaking.GetLobbyData(lobby, "phase"),
                Mode = SteamMatchmaking.GetLobbyData(lobby, "mode"),
                Start = SteamMatchmaking.GetLobbyData(lobby, "start"),
                Rules = SteamMatchmaking.GetLobbyData(lobby, "rules"),
                Locked = SteamMatchmaking.GetLobbyData(lobby, "locked") == "1",
                Friend = friend || (existing?.Friend ?? false),
            };
        }

        private static void FinishSearchIfDue()
        {
            if (_searchDone == null || SearchTime.Elapsed.TotalSeconds < 2) return;
            Action<List<Found>> done = _searchDone;
            _searchDone = null;
            List<Found> list = Results.Values.Where(f => f.Lobby != Lobby).OrderByDescending(f => f.Friend).ThenBy(f => f.Name).ToList();
            Log.Info("SteamNet: found " + list.Count + " Steam lobby/lobbies");
            done(list);
        }
    }
}
